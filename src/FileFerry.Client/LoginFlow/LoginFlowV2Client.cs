using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using FileFerry.Client.Retry;
using FileFerry.Client.WebDav;
using FileFerry.Core.Domain;
using FileFerry.Core.Ports;

namespace FileFerry.Client.LoginFlow;

/// <summary>
/// Nextcloud <b>Login Flow v2</b> client (dev-manual "Login flow v2"):
/// POST <c>index.php/login/v2</c> returns a WebView URL and a poll-endpoint+token pair;
/// until the user approves in the browser, poll returns <b>404</b> ("still waiting"),
/// after consent — exactly one 200 with <c>loginName</c> + <c>appPassword</c>
/// ("server" in that response is a URL string). 400 is tolerated as pending on legacy builds.
/// The login/poll URLs the response carries must share the origin of the entered address or the
/// flow refuses to run. Secrets (poll token, app password) never reach <c>SyncError</c> messages.
/// </summary>
public sealed class LoginFlowV2Client : ILoginFlow
{
    private readonly HttpClient _httpClient;
    private readonly LoginFlowOptions _options;
    private readonly ITaskDelay _delay;
    private readonly IClock _clock;

    // the wire contract: web defaults (case-insensitive camelCase)
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Creates the client; <paramref name="delay"/> is the pause mechanics (deterministic in tests).
    /// </summary>
    /// <param name="httpClient">Client without baseline authorization headers (the flow runs pre-auth).</param>
    /// <param name="options">Protocol timings (poll interval, max wait); <c>null</c> — <see cref="LoginFlowOptions.Defaults"/>.</param>
    /// <param name="delay">Pause mechanics (a fake in tests); <c>null</c> — real <see cref="TaskDelay"/>.</param>
    /// <param name="clock">The wall clock the consent window is measured on; <c>null</c> — UTC now.</param>
    public LoginFlowV2Client(
        HttpClient httpClient,
        LoginFlowOptions? options = null,
        ITaskDelay? delay = null,
        IClock? clock = null)
    {
        _httpClient = httpClient;
        _options = options ?? LoginFlowOptions.Defaults;
        _delay = delay ?? new TaskDelay();
        _clock = clock ?? new UtcNowClock();
    }

    /// <summary>The production clock: plain UTC now.</summary>
    private sealed class UtcNowClock : IClock
    {
        /// <inheritdoc />
        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
    }

    /// <inheritdoc />
    public async Task<Result<LoginChallenge, SyncError>> StartAsync(Uri serverBaseUrl, CancellationToken ct)
    {
        var initUrl = new Uri(Normalize(serverBaseUrl), "index.php/login/v2");
        HttpResponseMessage response;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, initUrl);
            request.Headers.TryAddWithoutValidation("User-Agent", _options.UserAgent);
            response = await _httpClient.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        }
        catch (Exception exc) when (IsNetworkFailure(exc, ct))
        {
            return Result<LoginChallenge, SyncError>.Failure(Fail("Login init", exc));
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                return Result<LoginChallenge, SyncError>.Failure(
                    DavTransport.ToSyncError("POST login/v2", initUrl.Host, response));
            }

            var init = await ReadJsonAsync<InitResponse>(response, "login/v2", ct).ConfigureAwait(false);
            if (init is null || init.Login is null || init.Poll?.Token is null || init.Poll.Endpoint is null)
            {
                return Result<LoginChallenge, SyncError>.Failure(SyncError.Of(
                    ErrorKind.Unknown, $"{initUrl.Host}: the login/v2 response does not look like Nextcloud (poll/login missing)."));
            }

            if (!Uri.TryCreate(init.Login, UriKind.Absolute, out var loginUrl)
                || !Uri.TryCreate(init.Poll.Endpoint, UriKind.Absolute, out var pollEndpoint))
            {
                return Result<LoginChallenge, SyncError>.Failure(SyncError.Of(
                    ErrorKind.Unknown, $"{initUrl.Host}: the login/v2 response carries a malformed login or poll URL."));
            }

            // The sign-in must stay on the host the user typed: a response that points the WebView
            // or the poll somewhere else is either a malicious server or an attacker rewriting it
            // in flight — either way the flow stops before the password screen would open.
            if (!SameOrigin(loginUrl, initUrl) || !SameOrigin(pollEndpoint, initUrl))
            {
                return Result<LoginChallenge, SyncError>.Failure(SyncError.Of(
                    ErrorKind.Unknown,
                    $"{initUrl.Host}: the login/v2 response points the sign-in at a foreign address — connection refused."));
            }

            return Result<LoginChallenge, SyncError>.Success(new LoginChallenge(
                Normalize(serverBaseUrl),
                loginUrl,
                pollEndpoint,
                init.Poll.Token,
                init.Server?.Name ?? initUrl.Host,
                init.Server?.Version ?? string.Empty));
        }
    }

    /// <inheritdoc />
    public async Task<Result<LoginPollOutcome, SyncError>> PollAsync(LoginChallenge challenge, CancellationToken ct)
    {
        var (maybeResponse, failure) = await SendPollAsync(challenge, ct).ConfigureAwait(false);
        if (failure is not null || maybeResponse is null)
        {
            return Result<LoginPollOutcome, SyncError>.Failure(failure
                ?? SyncError.Of(ErrorKind.Unknown, "The login poll returned neither a response nor a failure."));
        }

        var response = maybeResponse;
        using (response)
        {
            // 404 is the standard "not yet approved" per dev-manual v2; 400 is tolerated for legacy.
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest)
            {
                return Result<LoginPollOutcome, SyncError>.Success(LoginPollOutcome.Pending);
            }

            if (!response.IsSuccessStatusCode)
            {
                return Result<LoginPollOutcome, SyncError>.Failure(
                    DavTransport.ToSyncError("POST login poll", challenge.PollEndpoint.Host, response));
            }

            var poll = await ReadJsonAsync<PollResponse>(response, "login poll", ct).ConfigureAwait(false);
            if (poll?.LoginName is null || poll.AppPassword is null)
            {
                return Result<LoginPollOutcome, SyncError>.Failure(SyncError.Of(
                    ErrorKind.Unknown, $"{challenge.PollEndpoint.Host}: the confirmation arrived without credentials."));
            }

            return Result<LoginPollOutcome, SyncError>.Success(LoginPollOutcome.Authorized(new LoginCredentials(
                challenge.ServerBaseUrl,
                poll.LoginName,
                poll.AppPassword,
                ServerNameOf(poll.Server) ?? challenge.ServerName,
                ServerVersionOf(poll.Server) ?? challenge.ServerVersion)));
        }
    }

    /// <inheritdoc />
    public async Task<Result<LoginCredentials, SyncError>> CompleteAsync(LoginChallenge challenge, CancellationToken ct)
    {
        var deadline = _clock.UtcNow + _options.MaxWait;
        while (true)
        {
            ct.ThrowIfCancellationRequested();

            var outcome = await PollAsync(challenge, ct).ConfigureAwait(false);
            if (outcome.IsSuccess && outcome.Value.Status == LoginPollStatus.Authorized)
            {
                return Result<LoginCredentials, SyncError>.Success(outcome.Value.Credentials!);
            }

            // A transient poll failure (429/5xx/network) is no reason to cancel the flow: keep waiting.
            var temporary = outcome.IsFailure && outcome.Error.IsTransient;
            if (outcome.IsFailure && !temporary)
            {
                return Result<LoginCredentials, SyncError>.Failure(outcome.Error);
            }

            if (_clock.UtcNow >= deadline)
            {
                return Result<LoginCredentials, SyncError>.Failure(temporary
                    ? outcome.Error
                    : SyncError.Of(ErrorKind.Network, "The user did not confirm the sign-in in time — the flow was closed."));
            }

            var pause = temporary ? _options.PollInterval * _options.RateLimitBackoffFactor : _options.PollInterval;
            await _delay.DelayAsync(pause, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// One poll request; 429-aware at the call site: the pause is stretched by the backoff
    /// factor, the remaining failure statuses surface as errors.
    /// </summary>
    private async Task<(HttpResponseMessage? Response, SyncError? Failure)> SendPollAsync(
        LoginChallenge challenge, CancellationToken ct)
    {
        HttpResponseMessage response;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, challenge.PollEndpoint)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = challenge.PollToken }),
            };
            request.Headers.TryAddWithoutValidation("User-Agent", _options.UserAgent);
            response = await _httpClient.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        }
        catch (Exception exc) when (IsNetworkFailure(exc, ct))
        {
            return (null, Fail("Login poll", exc));
        }

        return (response, null);
    }

    /// <summary>
    /// Same scheme + host + port. The account's server is only ever the address the user
    /// entered; the login/poll URLs from the response must live on it or the flow refuses to run.
    /// </summary>
    private static bool SameOrigin(Uri candidate, Uri expected) =>
        candidate.Scheme.Equals(expected.Scheme, StringComparison.OrdinalIgnoreCase)
        && candidate.Host.Equals(expected.Host, StringComparison.OrdinalIgnoreCase)
        && candidate.Port == expected.Port;

    private static Uri Normalize(Uri serverBaseUrl)
        => new(serverBaseUrl.GetLeftPart(UriPartial.Path).TrimEnd('/') + "/");

    private static async Task<T?> ReadJsonAsync<T>(HttpResponseMessage response, string what, CancellationToken ct)
    {
        var body = await DavTransport.ReadBodyCappedAsync(response, what, ct).ConfigureAwait(false);
        if (body.IsFailure)
        {
            // a body the ceiling refused or the pipe lost mid-way is simply "not the answer"
            return default;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(body.Value, Wire);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // the port speaks results, not exceptions: an HTML page instead of JSON - whatever
            // the parser calls it - is simply "not the answer", and the flow maps that as
            // "not Nextcloud".
            return default;
        }
    }

    private static bool IsNetworkFailure(Exception exc, CancellationToken ct) =>
        exc is HttpRequestException or System.Net.WebException
            || (exc is TaskCanceledException && !ct.IsCancellationRequested);

    /// <summary>
    /// A network error is reported without request details: neither a token-bearing host nor headers.
    /// </summary>
    private static SyncError Fail(string what, Exception cause) =>
        SyncError.Of(ErrorKind.Network, $"{what}: network failure ({cause.Message})", cause);

    /// <summary>
    /// Body of the v2 init response.
    /// </summary>
    private sealed record InitResponse(
        [property: System.Text.Json.Serialization.JsonPropertyName("server")] ServerInfo? Server,
        [property: System.Text.Json.Serialization.JsonPropertyName("login")] string? Login,
        [property: System.Text.Json.Serialization.JsonPropertyName("poll")] PollInfo? Poll);

    /// <summary>
    /// The "server" fields in flow responses.
    /// </summary>
    private sealed record ServerInfo(
        [property: System.Text.Json.Serialization.JsonPropertyName("name")] string? Name,
        [property: System.Text.Json.Serialization.JsonPropertyName("version")] string? Version);

    /// <summary>
    /// Token+endpoint pair for polling consent.
    /// </summary>
    private sealed record PollInfo(
        [property: System.Text.Json.Serialization.JsonPropertyName("token")] string? Token,
        [property: System.Text.Json.Serialization.JsonPropertyName("endpoint")] string? Endpoint);

    /// <summary>
    /// Successful poll body: login name + app password. Per dev-manual v2 "server" is <b>a URL string</b>
    /// (unlike init, where it is an object); legacy object-shaped responses are also valid, so the
    /// field is read as <see cref="JsonElement"/> and the shape is unwrapped in place.
    /// </summary>
    private sealed record PollResponse(
        [property: System.Text.Json.Serialization.JsonPropertyName("server")] JsonElement? Server,
        [property: System.Text.Json.Serialization.JsonPropertyName("loginName")] string? LoginName,
        [property: System.Text.Json.Serialization.JsonPropertyName("appPassword")] string? AppPassword);

    /// <summary>
    /// Server name from the "server" field: object → <c>name</c>; URL string → host.
    /// </summary>
    private static string? ServerNameOf(JsonElement? server)
    {
        if (server is not { } el)
        {
            return null;
        }

        if (el.ValueKind == JsonValueKind.String)
        {
            var raw = el.GetString();
            return Uri.TryCreate(raw, UriKind.Absolute, out var url) ? url.Host : raw;
        }

        return el.ValueKind == JsonValueKind.Object && el.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String
            ? name.GetString()
            : null;
    }

    /// <summary>
    /// The server version exists only in the object form of the "server" field (legacy).
    /// </summary>
    private static string? ServerVersionOf(JsonElement? server)
    {
        var el = server;
        return el is { ValueKind: JsonValueKind.Object } && el.Value.TryGetProperty("version", out var version)
            && version.ValueKind == JsonValueKind.String
            ? version.GetString()
            : null;
    }
}
