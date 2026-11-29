using System.Globalization;
using FileFerry.Client;
using FileFerry.Client.Retry;
using FileFerry.Client.WebDav;
using FileFerry.Core.Domain;
using FileFerry.Core.Ports;

namespace FileFerry.App.Services;

/// <summary>
/// Factory of remote stores from a saved <see cref="Account"/>: builds the user's DAV root and
/// fetches the "live" token from <see cref="ISecretStore"/> on every request —
/// the secret is not cached in the UI layer. The wizard only needs an <see cref="IRemoteBrowser"/>.
/// </summary>
public sealed class RemoteStoreFactory
{
    private readonly ISecretStore _secrets;
    private readonly Dictionary<string, HttpClient> _clients = new();
    private readonly object _gate = new();

    /// <summary>
    /// Creates the factory over the secret store.
    /// </summary>
    public RemoteStoreFactory(ISecretStore secrets) => _secrets = secrets;

    /// <summary>
    /// The account's DAV files root: <c>{BaseUrl}/remote.php/dav/files/{user}/</c>.
    /// </summary>
    public static Uri DavFilesRoot(Account account) =>
        new(new Uri(account.BaseUrl), $"/remote.php/dav/files/{Uri.EscapeDataString(account.UserName)}/");

    /// <summary>
    /// One client per server address (and timeout shape), shared by every store and probe aimed at
    /// it: the pooled handler is what makes connection reuse possible, and a client built per run
    /// takes its pool to the grave when the run ends. A replaced or retired client is never
    /// disposed - cancellation of a running job reaches the worker asynchronously, so a run may
    /// still hold the client while the account goes away, and pulling it out from under a live
    /// request trades an orderly cancellation for an ObjectDisposedException. Process-lifetime
    /// clients per distinct server are the pattern the type is built for.
    /// </summary>
    private HttpClient ClientFor(Uri baseAddress, TimeSpan? timeout = null)
    {
        var timeoutKey = timeout is { } ms
            ? ms.TotalMilliseconds.ToString(CultureInfo.InvariantCulture)
            : "default";
        var key = $"{baseAddress.AbsoluteUri}|{timeoutKey}";
        lock (_gate)
        {
            if (!_clients.TryGetValue(key, out var client))
            {
                client = DavHttpClient.Create(baseAddress, timeout);
                _clients[key] = client;
            }

            return client;
        }
    }

    /// <summary>
    /// Build a browser for the account over the shared client of its server.
    /// </summary>
    public IRemoteBrowser CreateBrowser(Account account)
    {
        var http = ClientFor(DavFilesRoot(account));
        return new WebDavRemoteStore(http, account.UserName, ct => _secrets.GetAsync(account.TokenRef, ct));
    }

    /// <summary>
    /// The account's full write side for SyncRun: WebDAV + retry decorator (retry policy
    /// <see cref="RetryPolicyOptions"/> from Client); the token stays "live" from <see cref="ISecretStore"/>.
    /// The HTTP stack is the server's shared client, so runs reuse its pooled connections.
    /// Files over the chunked threshold travel in pieces (chunked upload with MOVE assembly):
    /// one giant PUT over a weak link cannot finish where many honest chunks can.
    /// </summary>
    public IWritableRemoteStore CreateStore(Account account)
    {
        var http = ClientFor(DavFilesRoot(account));
        var store = new WebDavRemoteStore(
            http, account.UserName, ct => _secrets.GetAsync(account.TokenRef, ct), ChunkUploadOptions.Defaults);
        return new RetryingRemoteStore(store, new RetryPolicyOptions(), new TaskDelay());
    }

    /// <summary>
    /// The "server is alive" probe: <c>status.php</c> lives at the server root, so the base is not
    /// the DAV path; its short timeout is its own entry in the shared cache.
    /// </summary>
    public IAvailabilityProbe CreateProbe(Account account) =>
        new WebDavAvailabilityProbe(ClientFor(
            new Uri(new Uri(account.BaseUrl), "/"), TimeSpan.FromSeconds(10)));
}
