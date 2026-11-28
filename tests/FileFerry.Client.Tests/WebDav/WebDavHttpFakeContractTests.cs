using FileFerry.ContractTests;
using FileFerry.Core.Domain.Paths;
using FileFerry.Core.Ports;

namespace FileFerry.Client.Tests.WebDav;

/// <summary>
/// Full <see cref="RemoteStoreContract"/> against <see cref="FakeDavServer"/> — i.e. against the
/// real HTTP stack (headers, bodies, status codes), not just memory. This is the "fake-WebDAV"
/// stage of the verification pipeline: it catches adapter protocol-layer defects before a real server.
/// </summary>
[Trait("Category", "Contract")]
public sealed class WebDavHttpFakeContractTests : RemoteStoreContract, IDisposable
{
    private readonly FakeDavServer _server = new();

    /// <inheritdoc cref="RemoteStoreContract.Create"/>
    protected override IWritableRemoteStore Create() => _server.CreateStore();

    /// <summary>
    /// Tear down the HTTP server.
    /// </summary>
    public void Dispose() => _server.Dispose();

    /// <summary>
    /// A DELETE answered with 207 Multi-Status is the RFC's partial verdict - part of the
    /// subtree survived. Certifying it moves the baseline over live server leftovers, which
    /// return as phantom adds on the next run.
    /// </summary>
    [Fact]
    public async Task Delete_AnsweredMultiStatus_FailsInsteadOfCertifying()
    {
        var store = Create();
        Assert.True((await store.WriteAsync(
            RemotePath.Parse("keep.txt"), new MemoryStream([1]), CancellationToken.None)).IsSuccess);
        _server.AnswerFileDeleteWith207 = true;

        var deleted = await store.DeleteAsync(RemotePath.Parse("keep.txt"), CancellationToken.None);

        Assert.True(deleted.IsFailure);
        // the target is still on the server - a partly refused deletion may not read as done work
        Assert.True((await store.ReadAsync(RemotePath.Parse("keep.txt"), CancellationToken.None)).IsSuccess);
    }
}
