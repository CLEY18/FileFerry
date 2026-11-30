using System.Net;
using System.Net.Http.Headers;
using System.Text;
using FileFerry.Client.WebDav;
using FileFerry.ContractTests;
using FileFerry.Core.Domain;
using FileFerry.Core.Domain.Paths;
using FileFerry.Core.Ports;

namespace FileFerry.Client.Tests.WebDav;

/// <summary>
/// The tight landing probe for the vanished-upload sighting: a PUT that answered 2xx must be
/// visible - to a direct GET, to the parent listing, and through the collection ETag the next
/// run's scan prunes by - the moment the response is in hand. A server-side visibility window
/// would live exactly here, and the run journal would certify an "applied" upload the next scan
/// then misses.
/// <c>NC_URL=… NC_USER=… NC_TOKEN=… dotnet test --filter Category=Integration</c>.
/// </summary>
[Trait("Category", "Integration")]
public sealed class UploadVisibilityIntegration : IAsyncLifetime
{
    private const int Rounds = 12;

    private readonly List<(HttpClient Http, Uri Sandbox)> _sandboxes = [];
    private Uri _filesRoot = new("http://127.0.0.1/");
    private string _user = string.Empty;
    private string _token = string.Empty;

    /// <summary>
    /// One sandbox per probe round lives under FileFerryContract; the fixture speaks bare HTTP
    /// so the store under test never certifies its own sandbox.
    /// </summary>
    public Task InitializeAsync()
    {
        var url = Environment.GetEnvironmentVariable("NC_URL") ?? "http://127.0.0.1";
        _token = Environment.GetEnvironmentVariable("NC_TOKEN") ?? string.Empty;
        _user = Environment.GetEnvironmentVariable("NC_USER") ?? "guest";
        _filesRoot = new Uri(new Uri(url.TrimEnd('/') + "/"), $"remote.php/dav/files/{_user}/");
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        foreach (var (http, sandbox) in _sandboxes)
        {
            try
            {
                using var response = await http.SendAsync(new HttpRequestMessage(HttpMethod.Delete, sandbox), CancellationToken.None);
            }
            catch (HttpRequestException)
            {
                // best-effort cleanup
            }

            http.Dispose();
        }
    }

    private async Task<(HttpClient Http, Uri Sandbox)> CreateSandboxAsync()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_user}:{_token}")));
        var sandbox = new Uri(_filesRoot, $"FileFerryContract/{Guid.NewGuid():N}/");
        _sandboxes.Add((http, sandbox));

        foreach (var collection in new[] { new Uri(_filesRoot, "FileFerryContract/"), sandbox })
        {
            using var response = await http.SendAsync(
                new HttpRequestMessage(new HttpMethod("MKCOL"), collection), CancellationToken.None);
            // 201 = created; 405 = already there (the shared parent) - both usable.
            if (response.StatusCode is not (HttpStatusCode.Created or HttpStatusCode.MethodNotAllowed))
            {
                throw new InvalidOperationException($"MKCOL {collection.AbsolutePath} answered {(int)response.StatusCode}.");
            }
        }

        return (http, sandbox);
    }

    private IWritableRemoteStore Store(HttpClient http, Uri sandbox) =>
        new WebDavRemoteStore(
            new HttpClient { BaseAddress = sandbox, Timeout = TimeSpan.FromMinutes(2) },
            _user,
            _ => Task.FromResult<string?>(_token));

    /// <summary>
    /// The engine's own door, round after round: PUT answers, then the same stack must see the
    /// bytes (GET) and the name (parent listing) with no settling time in between. A lag here is
    /// the sighting's "applied 1, nothing moved" - the server certified the write to the run and
    /// denied it to everyone looking right after.
    /// </summary>
    [IntegrationFact]
    public async Task Put_ThenImmediateReadAndList_SeesTheLanding()
    {
        var (http, sandbox) = await CreateSandboxAsync();
        var store = Store(http, sandbox);

        for (var round = 0; round < Rounds; round++)
        {
            var name = $"probe-{round}.bin";
            var payload = Encoding.UTF8.GetBytes($"round {round} bytes {Guid.NewGuid():N}");

            var written = await store.WriteAsync(RemotePath.Parse(name), new MemoryStream(payload), CancellationToken.None);
            Assert.True(written.IsSuccess, $"round {round} PUT: {Describe(written)}");

            // no sleep, no settle: the first look happens in the breath after the response
            var read = await store.ReadAsync(RemotePath.Parse(name), CancellationToken.None);
            Assert.True(read.IsSuccess, $"round {round} GET after PUT: {Describe(read)}");
            await using (read.Value)
            {
                using var received = new MemoryStream();
                await read.Value.CopyToAsync(received);
                Assert.Equal(payload, received.ToArray()); // visible, and visible as exactly what was sent
            }

            var listed = await store.ListAsync(RemotePath.Root, CancellationToken.None);
            Assert.True(listed.IsSuccess, $"round {round} listing: {Describe(listed)}");
            Assert.Contains(listed.Value, entry => entry.Path.ToString() == name);
        }
    }

    /// <summary>
    /// The subtler door the next run actually walks through: the scanner prunes a subtree whose
    /// collection ETag equals the baseline's. If a landing leaves the parent's ETag unchanged (or
    /// leaves the file entry answering an ETag that differs from the PUT response's), a healthy
    /// upload stays invisible to the NEXT run while a direct GET would already return it -
    /// "nothing moved" without a single failed request.
    /// </summary>
    [IntegrationFact]
    public async Task Put_MovesTheParentEtag_AndTheFileEtagAgreesWithTheResponse()
    {
        var (http, sandbox) = await CreateSandboxAsync();
        var store = Store(http, sandbox);

        var seed = await store.WriteAsync(RemotePath.Parse("seed.txt"), new MemoryStream([1]), CancellationToken.None);
        seed.AssertOk();

        for (var round = 0; round < Rounds; round++)
        {
            var before = await ProbeCollectionEtagAsync(http, sandbox);

            var written = await store.WriteAsync(
                RemotePath.Parse($"etag-{round}.bin"),
                new MemoryStream(Encoding.UTF8.GetBytes($"etag probe {round}")),
                CancellationToken.None);
            Assert.True(written.IsSuccess, $"round {round} PUT: {Describe(written)}");

            var after = await ProbeCollectionEtagAsync(http, sandbox);
            Assert.NotEqual(before, after); // the pruning key moved - the next scan cannot prune past this landing

            var listed = await store.ListAsync(RemotePath.Root, CancellationToken.None);
            Assert.True(listed.IsSuccess, $"round {round} listing: {Describe(listed)}");
            var entry = Assert.Single(listed.Value, e => e.Path.ToString() == $"etag-{round}.bin");
            if (written.Value.ETag is { Length: > 0 } putEtag && entry.ETag is { Length: > 0 } listedEtag)
            {
                // two spellings of the same fact: the answer that certified the write and the
                // answer the next scan will base its diff on must not disagree
                Assert.Equal(Normalize(putEtag), Normalize(listedEtag));
            }
        }

        static string Normalize(string etag) => etag.Trim('"');
    }

    /// <summary>
    /// The overwrite face of the same window: PUT a second body over a live name and the very
    /// next GET must answer the new bytes - a cached/stale read here serves the run an "applied"
    /// overwrite whose bytes the next diff will plan again.
    /// </summary>
    [IntegrationFact]
    public async Task Overwrite_ThenImmediateRead_NeverServesTheOldBody()
    {
        var (http, sandbox) = await CreateSandboxAsync();
        var store = Store(http, sandbox);
        var name = RemotePath.Parse("twice.txt");

        for (var round = 0; round < Rounds; round++)
        {
            var payload = Encoding.UTF8.GetBytes($"body v{round} {Guid.NewGuid():N}");
            var written = await store.WriteAsync(name, new MemoryStream(payload), CancellationToken.None);
            Assert.True(written.IsSuccess, $"round {round} PUT: {Describe(written)}");

            var read = await store.ReadAsync(name, CancellationToken.None);
            Assert.True(read.IsSuccess, $"round {round} GET: {Describe(read)}");
            await using (read.Value)
            {
                using var received = new MemoryStream();
                await read.Value.CopyToAsync(received);
                Assert.Equal(payload, received.ToArray()); // the second body, never the first
            }
        }
    }

    /// <summary>
    /// The collection's own ETag by Depth:0 PROPFIND - exactly the datum RemoteScanner prunes on.
    /// </summary>
    private static async Task<string> ProbeCollectionEtagAsync(HttpClient http, Uri collection)
    {
        using var request = new HttpRequestMessage(new HttpMethod("PROPFIND"), collection);
        request.Headers.TryAddWithoutValidation("Depth", "0");
        request.Content = new StringContent(
            """<?xml version="1.0"?><d:propfind xmlns:d="DAV:"><d:prop><d:getetag/></d:prop></d:propfind>""",
            Encoding.UTF8,
            "application/xml");
        using var response = await http.SendAsync(request, CancellationToken.None);
        Assert.Equal(HttpStatusCode.MultiStatus, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        var start = body.IndexOf("<d:getetag>", StringComparison.Ordinal);
        Assert.True(start >= 0, "Depth:0 PROPFIND carried no getetag for the collection");
        var end = body.IndexOf("</d:getetag>", start, StringComparison.Ordinal);
        return body[(start + "<d:getetag>".Length)..end].Trim('"');
    }

    private static string Describe<T>(Result<T, SyncError> result) =>
        result.IsFailure ? result.Error.Message : string.Empty;
}
