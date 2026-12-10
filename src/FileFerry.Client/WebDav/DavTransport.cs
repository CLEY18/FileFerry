using System.Net;
using System.Text;
using FileFerry.Core.Domain;
using FileFerry.Core.Domain.Paths;

namespace FileFerry.Client.WebDav;

/// <summary>
/// WebDAV HTTP transport: <see cref="HttpClient"/> + Basic auth with a "live" token provider +
/// expansion of <see cref="RemotePath"/> into URLs. Shared by <see cref="WebDavRemoteStore"/>
/// (the <c>files/</c> collection) and <see cref="ChunkedV2Uploader"/> (the <c>uploads/</c>
/// collection): authentication and failure classification live in one place.
/// Network failures become <see cref="ErrorKind.Network"/> right here (_1).
/// </summary>
internal sealed class DavTransport
{
    /// <summary>
    /// Cap of a metadata answer (PROPFIND bodies): every honest directory listing fits — the
    /// refusal protects against an inflated or hostile body, compressed included (the cap counts
    /// decoded bytes, not wire bytes). File content is not capped here: it streams past the parser.
    /// </summary>
    internal const int MetadataBodyCapBytes = 8 * 1024 * 1024;

    /// <summary>
    /// Silence between two metadata answer bytes that names a dead server: an answer that stops
    /// mid-body is released as a network failure instead of holding the run until its
    /// cancellation. Generous on purpose — it catches a gone server, not a busy one.
    /// </summary>
    private static readonly TimeSpan ReadStallBound = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The window for a server's answer to a request that carries no file: one that accepts the
    /// connection and then falls silent is released as a network failure instead of holding the
    /// run. Uploads are exempt on purpose — an honest upload on a weak link has no meaningful
    /// deadline, and only the run's cancellation knows when its work is no longer wanted. The same
    /// patience belongs to the request that tells the server to glue the arrived bytes together:
    /// the request carries nothing itself, yet the answer waits for work proportional to a whole
    /// file, and releasing it early would trade every chunk that already travelled for a retry
    /// that starts the upload again from the first byte.
    /// </summary>
    private static readonly TimeSpan DefaultAnswerWaitBound = TimeSpan.FromSeconds(30);

    /// <summary>
    /// What still counts as "carries no file": the PROPFIND document is a few hundred bytes;
    /// a body of unknown length is a streamed transfer and stays exemption's own.
    /// </summary>
    private const long AnswerWaitExemptBodyBytes = 64 * 1024;

    /// <summary>
    /// PROPFIND body: the set of properties the engine needs from each entry.
    /// </summary>
    internal const string PropfindBody =
        """<?xml version="1.0"?><d:propfind xmlns:d="DAV:"><d:prop>"""
        + """<d:resourcetype/><d:getetag/><d:getcontentlength/><d:getlastmodified/>"""
        + """</d:prop></d:propfind>""";

    /// <summary>
    /// Root of the user's DAV files (with the terminal "/"); paths are counted relative to it.
    /// </summary>
    public Uri BaseAddress { get; }

    /// <summary>
    /// Root of chunked-UPLOAD v2: the sibling collection <c>…/dav/uploads/{user}/</c>
    /// (two segments above the files root: backend-php + files).
    /// </summary>
    public Uri UploadsBaseAddress { get; }

    private readonly HttpClient _httpClient;
    private readonly string _userName;
    private readonly Func<CancellationToken, Task<string?>> _tokenProvider;
    private readonly TimeSpan _answerWaitBound;

    /// <summary>
    /// Transport for requests to <paramref name="baseAddress"/> on behalf of <paramref name="userName"/>;
    /// the token is asked for every request (_2 — no secret caching anywhere).
    /// <paramref name="answerWaitBound"/> shortens the patience of a test run; production never passes it.
    /// </summary>
    public DavTransport(
        HttpClient httpClient,
        Uri baseAddress,
        string userName,
        Func<CancellationToken, Task<string?>> tokenProvider,
        TimeSpan? answerWaitBound = null)
    {
        _httpClient = httpClient;
        BaseAddress = baseAddress;
        _userName = userName;
        _tokenProvider = tokenProvider;
        _answerWaitBound = answerWaitBound ?? DefaultAnswerWaitBound;
        UploadsBaseAddress = new Uri(baseAddress, $"../../uploads/{Uri.EscapeDataString(userName)}/");
    }

    /// <summary>
    /// URL of an object in the files collection (root = the base address itself).
    /// </summary>
    public Uri UrlFor(RemotePath path) =>
        path.IsRoot ? BaseAddress : new Uri(BaseAddress, path.ToEncodedPath());

    /// <summary>
    /// URL in the uploads collection from a transaction-relative path (no leading "/").
    /// </summary>
    public Uri UploadsUrlFor(string transferRelativePath) => new(UploadsBaseAddress, transferRelativePath);

    /// <summary>
    /// Executes an authenticated request; on <c>401</c> it refreshes the token and retries exactly once.
    /// <paramref name="beforeRetry"/> runs before the retry (e.g. rewind the body); returning
    /// <see langword="false"/> cancels the retry (a non-seekable body cannot be rewritten).
    /// <paramref name="assemblyMayOutrunTheWindow"/> marks the request whose answer waits on
    /// server-side work over bytes that already travelled — it keeps the upload's patience.
    /// Cancellation of <paramref name="ct"/> propagates upward; the remaining failures become
    /// <see cref="Result{TValue, TError}"/>.
    /// </summary>
    public async Task<Result<HttpResponseMessage, SyncError>> SendAsync(
        Func<HttpRequestMessage> requestFactory,
        HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead,
        CancellationToken ct = default,
        Func<bool>? beforeRetry = null,
        bool assemblyMayOutrunTheWindow = false)
    {
        // the verb for the failure sentence rides along with the first real request - building
        // a throwaway request just to ask its own name was a second StreamContent over the body
        HttpMethod? verb = null;
        HttpRequestMessage Build()
        {
            var built = requestFactory();
            verb ??= built.Method;
            return built;
        }

        try
        {
            var response = await SendOnceAsync(Build, completion, ct, assemblyMayOutrunTheWindow).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Unauthorized && (beforeRetry is null || beforeRetry()))
            {
                response.Dispose();
                response = await SendOnceAsync(Build, completion, ct, assemblyMayOutrunTheWindow).ConfigureAwait(false);
            }

            return Result<HttpResponseMessage, SyncError>.Success(response);
        }
        catch (AnswerStallException stall)
        {
            // the request reached the server - the answer did not reach us: a different sentence
            return Result<HttpResponseMessage, SyncError>.Failure(SyncError.Of(ErrorKind.Network, stall.Message, stall));
        }
        catch (MissingTokenException missing)
        {
            // nothing was sent: the pair needs a fresh consent, the same door a 401 closes behind
            return Result<HttpResponseMessage, SyncError>.Failure(SyncError.Of(ErrorKind.AuthExpired, missing.Message, missing));
        }
        catch (Exception exc) when (IsNetworkFailure(exc, ct))
        {
            return Result<HttpResponseMessage, SyncError>.Failure(
                SyncError.Of(ErrorKind.Network, $"{verb?.Method ?? "Request"} request never reached the server: {exc.Message}", exc));
        }
    }

    /// <summary>
    /// Maps the HTTP code of an expected failure onto a <see cref="SyncError"/>;
    /// <see cref="SyncError.IsTransient"/> follows from the category automatically).
    /// </summary>
    public static SyncError ToSyncError(string operation, string target, HttpResponseMessage response)
    {
        var code = response.StatusCode;
        var kind = code switch
        {
            HttpStatusCode.Unauthorized => ErrorKind.AuthExpired,
            HttpStatusCode.Forbidden => ErrorKind.PermissionLost,
            HttpStatusCode.NotFound => ErrorKind.NotFound,
            HttpStatusCode.Conflict => ErrorKind.Conflict,
            HttpStatusCode.PreconditionFailed => ErrorKind.Conflict,
            // 423: someone holds a lock on this resource (Nextcloud file_lock); 424: this action
            // died because the step it depended on was blocked. Both are "the sides disagree with
            // a third party right now" - a Conflict the run can surface, not an Unknown dead end.
            HttpStatusCode.Locked or HttpStatusCode.FailedDependency => ErrorKind.Conflict,
            HttpStatusCode.InsufficientStorage => ErrorKind.StorageFull,
            HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests => ErrorKind.Network,
            >= HttpStatusCode.InternalServerError => ErrorKind.Network,
            _ => ErrorKind.Unknown,
        };
        return SyncError.Of(kind, $"{operation} '{target}' → HTTP {(int)code} ({response.ReasonPhrase ?? code.ToString()})");
    }

    /// <summary>
    /// Reads a metadata answer as text up to <see cref="MetadataBodyCapBytes"/> — counting the
    /// bytes the caller actually receives (an inflated gzip body is caught decoded, not on the
    /// wire). Over the cap the answer is refused with <see cref="ErrorKind.Unknown"/>; nothing
    /// beyond the cap is ever materialised. A silence between two reads over the bound is a
    /// network failure, not a held run.
    /// </summary>
    public static async Task<Result<string, SyncError>> ReadBodyCappedAsync(
        HttpResponseMessage response, string what, CancellationToken ct)
    {
        // the body can die before the first read: a custom or buffered content surfaces the cut
        // at acquisition, and unmapped it would escape through the Result contract just like a
        // cut inside the loop - the network's verdict, retryable.
        Stream acquired;
        try
        {
            acquired = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        }
        catch (Exception severed) when (
            severed is IOException or HttpRequestException
            || (severed is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return Result<string, SyncError>.Failure(SyncError.Of(
                ErrorKind.Network,
                $"{what} broke mid-body: {severed.Message}", severed));
        }

        await using var body = acquired;
        using var collected = new MemoryStream();
        var block = new byte[81_920];
        long total = 0;
        int read;
        while (true)
        {
            try
            {
                read = await body.ReadAsync(block, ct).AsTask().WaitAsync(ReadStallBound, ct).ConfigureAwait(false);
            }
            catch (IOException broken)
            {
                // the read itself fell over: a socket break inside the body window never reaches
                // the send-side classifier, so unmapped it would escape through the Result
                // contract and the run's last-resort catch would file it Unknown - a class the
                // retry layer skips. A broken connection is the network's verdict: retryable.
                return Result<string, SyncError>.Failure(SyncError.Of(
                    ErrorKind.Network,
                    $"{what} broke mid-body: {broken.Message}", broken));
            }
            catch (Exception stall) when (
                stall is TimeoutException
                || (stall is OperationCanceledException && !ct.IsCancellationRequested))
            {
                // the wait, not the caller, expired — the server stopped answering mid-body
                return Result<string, SyncError>.Failure(SyncError.Of(
                    ErrorKind.Network,
                    $"{what} stalled: no answer bytes for {(int)ReadStallBound.TotalSeconds} s.", stall));
            }

            if (read <= 0)
            {
                break;
            }

            total += read;
            if (total > MetadataBodyCapBytes)
            {
                return Result<string, SyncError>.Failure(SyncError.Of(
                    ErrorKind.Unknown,
                    $"{what} answered with a body over the {MetadataBodyCapBytes / (1024 * 1024)} MiB cap — the answer was refused."));
            }

            collected.Write(block, 0, read);
        }

        return Result<string, SyncError>.Success(Encoding.UTF8.GetString(collected.ToArray()));
    }

    /// <summary>
    /// A network failure or cancellation by someone else's token (not our <paramref name="ct"/>).
    /// <see cref="System.Net.WebException"/> is an Android native-handler quirk (verbs outside
    /// its list): such a failure stays in Results instead of escaping upward.
    /// </summary>
    private static bool IsNetworkFailure(Exception exc, CancellationToken ct) =>
        exc is HttpRequestException or System.Net.WebException
            || (exc is OperationCanceledException && !ct.IsCancellationRequested);

    private async Task<HttpResponseMessage> SendOnceAsync(
        Func<HttpRequestMessage> requestFactory,
        HttpCompletionOption completion,
        CancellationToken ct,
        bool assemblyMayOutrunTheWindow)
    {
        using var request = requestFactory();
        var token = await _tokenProvider(ct).ConfigureAwait(false);
        if (token is null)
        {
            // the vault answered empty: the credentials have rotted and the transport knows it
            // before the wire does - an empty password is not something to advertise to servers
            throw new MissingTokenException(
                $"No app token in the vault for '{_userName}'; the request was not sent.");
        }

        request.Headers.TryAddWithoutValidation(
            "Authorization",
            "Basic " + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{_userName}:{token}")));

        var sent = _httpClient.SendAsync(request, completion, ct);
        var carriesNoFile = !assemblyMayOutrunTheWindow
            && (request.Content is null
                || request.Content.Headers.ContentLength is { } bodyBytes && bodyBytes <= AnswerWaitExemptBodyBytes);
        if (!carriesNoFile)
        {
            return await sent.ConfigureAwait(false);
        }

        try
        {
            return await sent.WaitAsync(_answerWaitBound, ct).ConfigureAwait(false);
        }
        catch (Exception stall) when (
            stall is TimeoutException
            || (stall is OperationCanceledException && !ct.IsCancellationRequested))
        {
            // the abandoned send may still answer after the window closed - a late response goes
            // back to the pool instead of stranding its connection
            _ = sent.ContinueWith(
                static completed => completed.Result.Dispose(),
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnRanToCompletion,
                TaskScheduler.Default);
            throw new AnswerStallException(
                $"{request.Method} '{request.RequestUri?.AbsolutePath}' was accepted and then answered with "
                + $"{(int)Math.Ceiling(_answerWaitBound.TotalSeconds)} s of silence.");
        }
    }

    /// <summary>
    /// A bounded call outlived its answer window. Carries its own sentence: a server that fell
    /// silent is not "a request that never reached the server".
    /// </summary>
    private sealed class AnswerStallException(string message) : Exception(message);

    /// <summary>
    /// The token provider answered <see langword="null"/>: the credentials are gone, and a
    /// request built on an empty password would only ask the server to confirm it.
    /// </summary>
    private sealed class MissingTokenException(string message) : Exception(message);
}
