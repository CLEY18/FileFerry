using FileFerry.Client.WebDav;
using FileFerry.ContractTests;
using FileFerry.Core.Domain.Paths;
using FileFerry.Core.Ports;

namespace FileFerry.Client.Tests.WebDav;

/// <summary>
/// Integration of <see cref="WebDavRemoteStore"/> against a live Nextcloud:
/// <c>NC_URL=… NC_USER=… NC_TOKEN=… dotnet test --filter Category=Integration</c>.
/// Each test runs in its own sandbox <c>FileFerryContract/&lt;guid&gt;/</c> — created before the
/// first request and deleted afterwards: WebDAV rejects writes into a missing parent (409),
/// so the sandbox cannot be assumed to exist. Without the environment variables every
/// <see cref="IntegrationFactAttribute"/> test is honestly SKIPPED.
/// </summary>
[Trait("Category", "Integration")]
public sealed class WebDavRemoteStoreIntegration : IAsyncLifetime
{
    private Uri _baseAddress = new("http://127.0.0.1/");
    private Uri _sandbox = new("http://127.0.0.1/");
    private Uri _filesRoot = new("http://127.0.0.1/");
    private string _user = string.Empty;
    private string _token = string.Empty;

    /// <summary>
    /// Live-server configuration from the environment (the attributes guarantee the gates are
    /// set) and the sandbox itself, built with a bare HTTP client — the fixture must not
    /// depend on the store under test.
    /// </summary>
    public async Task InitializeAsync()
    {
        var url = Environment.GetEnvironmentVariable("NC_URL") ?? "http://127.0.0.1";
        _token = Environment.GetEnvironmentVariable("NC_TOKEN") ?? string.Empty;
        _user = Environment.GetEnvironmentVariable("NC_USER") ?? "guest";

        // Unique sandbox per test instance: parallel Facts don't interfere (the token lives only here).
        var root = new Uri(new Uri(url.TrimEnd('/') + "/"), $"remote.php/dav/files/{_user}/");
        _filesRoot = root;
        _sandbox = new Uri(root, $"FileFerryContract/{Guid.NewGuid():N}/");
        _baseAddress = _sandbox;

        using var http = Probe();
        await CreateCollectionAsync(http, new Uri(root, "FileFerryContract/"), CancellationToken.None);
        await CreateCollectionAsync(http, _sandbox, CancellationToken.None);
    }

    /// <summary>
    /// Sandbox teardown: one DELETE takes the whole subtree. Failures stay quiet — a leftover
    /// <c>FileFerryContract/&lt;guid&gt;/</c> is disposable by design, not a test result.
    /// </summary>
    public async Task DisposeAsync()
    {
        using var http = Probe();
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Delete, _sandbox);
            await http.SendAsync(request, CancellationToken.None);
        }
        catch (HttpRequestException)
        {
            // best-effort cleanup
        }
    }

    private HttpClient Probe()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromMinutes(1) };
        http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{_user}:{_token}")));
        return http;
    }

    private static async Task CreateCollectionAsync(HttpClient http, Uri collection, CancellationToken ct)
    {
        using var response = await http.SendAsync(
            new HttpRequestMessage(new HttpMethod("MKCOL"), collection), ct);
        // 201 = created; 405 = the container already existed — both usable states.
        if (response.StatusCode != System.Net.HttpStatusCode.Created &&
            response.StatusCode != System.Net.HttpStatusCode.MethodNotAllowed)
        {
            throw new InvalidOperationException(
                $"Cannot prepare the sandbox {collection.AbsolutePath}: MKCOL answered {(int)response.StatusCode}.");
        }
    }

    /// <summary>
    /// Depth:1 PROPFIND with the bare client: a look at what lives in a collection the test
    /// does not own, answering with its body as text.
    /// </summary>
    private static async Task<HttpResponseMessage> SendPropfindAsync(HttpClient http, Uri collection)
    {
        var request = new HttpRequestMessage(new HttpMethod("PROPFIND"), collection);
        request.Headers.TryAddWithoutValidation("Depth", "1");
        return await http.SendAsync(request, CancellationToken.None);
    }

    /// <summary>
    /// Store bound to this test's sandbox.
    /// </summary>
    private IWritableRemoteStore Create() =>
        new WebDavRemoteStore(
            new HttpClient { BaseAddress = _baseAddress, Timeout = TimeSpan.FromMinutes(2) },
            _user,
            _ => Task.FromResult<string?>(_token));

    /// <summary>
    /// Round-trip + ETag on the real server.
    /// </summary>
    [IntegrationFact]
    public Task Write_ThenRead_RoundTrips() => RemoteStoreContractSuite.WriteThenReadRoundTrips(Create);

    /// <summary>
    /// Overwriting changes the ETag.
    /// </summary>
    [IntegrationFact]
    public Task Write_Again_ChangesEtag() => RemoteStoreContractSuite.WriteAgainChangesEtag(Create);

    /// <summary>
    /// PROPFIND Depth-1 returns only direct children.
    /// </summary>
    [IntegrationFact]
    public Task List_Root_ReturnsDirectChildrenOnly() => RemoteStoreContractSuite.ListRootChildrenOnly(Create);

    /// <summary>
    /// Missing folder — NotFound.
    /// </summary>
    [IntegrationFact]
    public Task List_MissingFolder_NotFound() => RemoteStoreContractSuite.ListMissingFolderNotFound(Create);

    /// <summary>
    /// MKCOL is idempotent (405 ≡ success).
    /// </summary>
    [IntegrationFact]
    public Task CreateFolder_Twice_IsIdempotent() => RemoteStoreContractSuite.CreateFolderTwiceIdempotent(Create);

    /// <summary>
    /// A write into a missing collection is refused without creating a file (the live server answers 404).
    /// </summary>
    [IntegrationFact]
    public Task Write_MissingParent_Refused() => RemoteStoreContractSuite.WriteMissingParentRefused(Create);

    /// <summary>
    /// MOVE relocates a subtree + Conflict on an occupied target (412).
    /// </summary>
    [IntegrationFact]
    public Task Move_RelocatesSubtree_AndRejectsOccupiedTarget() => RemoteStoreContractSuite.MoveRelocatesSubtree(Create);

    /// <summary>
    /// MOVE into a missing collection: the real server refuses it and invents nothing — the
    /// honesty bar the fakes are measured against.
    /// </summary>
    [IntegrationFact]
    public Task Move_MissingDestinationParent_RefusedNothingCreated() =>
        RemoteStoreContractSuite.MoveIntoMissingCollectionRefused(Create);

    /// <summary>
    /// The chunked path over the wire a real server speaks: a file over the threshold travels in
    /// chunks and the transaction's ".file" is assembled at the destination byte-exact, with no
    /// transaction left behind. The store's base here is the user's files root, not the sandbox:
    /// the uploads collection is the files tree's sibling, and only the root sits at the height
    /// the transport derives it from. The name is unique, the cleanup deletes the one file.
    /// </summary>
    [IntegrationFact]
    public async Task Write_AboveChunkThreshold_AssemblesByteExactOnTheServer()
    {
        var name = $"ferry-chunk-{Guid.NewGuid():N}.bin";
        var store = new WebDavRemoteStore(
            new HttpClient { BaseAddress = _filesRoot, Timeout = TimeSpan.FromMinutes(5) },
            _user,
            _ => Task.FromResult<string?>(_token),
            ChunkUploadOptions.Defaults);
        var payload = new byte[11 * 1024 * 1024]; // over the 10 MiB threshold; the last chunk — partial
        new Random(11).NextBytes(payload);

        try
        {
            var written = await store.WriteAsync(
                RemotePath.Parse(name), new MemoryStream(payload), CancellationToken.None);
            Assert.True(written.IsSuccess, written.IsFailure ? written.Error.Message : string.Empty);
            Assert.Equal(payload.Length, written.Value.Size); // the real size, from the Depth:0 read after assembly

            var read = await store.ReadAsync(RemotePath.Parse(name), CancellationToken.None);
            Assert.True(read.IsSuccess, read.IsFailure ? read.Error.Message : string.Empty);
            await using (read.Value)
            {
                using var received = new MemoryStream();
                await read.Value.CopyToAsync(received);
                Assert.Equal(payload, received.ToArray()); // a glued aggregate is byte-exact or it is nothing
            }

            // the uploads root itself refuses to be listed - the honest check is the transaction's
            // own site: the server removes it when the assembly lands the target
            using var probe = Probe();
            var site = new Uri(
                _filesRoot,
                $"../../uploads/{Uri.EscapeDataString(_user)}/{ChunkedV2Uploader.TransferIdFor(RemotePath.Parse(name), payload.Length)}/");
            using var siteCheck = await SendPropfindAsync(probe, site);
            Assert.Equal(System.Net.HttpStatusCode.NotFound, siteCheck.StatusCode); // no transaction survived its assembly
        }
        finally
        {
            using var cleanup = Probe();
            await cleanup.SendAsync(
                new HttpRequestMessage(HttpMethod.Delete, new Uri(_filesRoot, Uri.EscapeDataString(name))),
                CancellationToken.None);
        }
    }

    /// <summary>
    /// The MOVE header carries the escaped URI: a spaced, non-Latin name lands exactly on the server.
    /// </summary>
    [IntegrationFact]
    public Task Move_EscapedNames_LandsExactly() => RemoteStoreContractSuite.MoveEscapedNamesLandsExactly(Create);

    /// <summary>
    /// DELETE removes a subtree, siblings stay intact.
    /// </summary>
    [IntegrationFact]
    public Task Delete_RemovesSubtree_KeepsSiblings() => RemoteStoreContractSuite.DeleteRemovesSubtree(Create);

    /// <summary>
    /// An empty subfolder moves the parent's ETag on the real server — the property pruning rests on.
    /// </summary>
    [IntegrationFact]
    public Task EmptyChildCollection_MovesParentEtag() =>
        RemoteStoreContractSuite.EmptyChildCollectionMovesParentEtag(Create);

    /// <summary>
    /// A cancelled token throws on the live stack the way HttpClient throws.
    /// </summary>
    [IntegrationFact]
    public Task CancelledToken_IsThrown_NotReturnedAsResult() =>
        RemoteStoreContractSuite.CancelledTokenThrowsLikeTheWireDoes(Create);
}
