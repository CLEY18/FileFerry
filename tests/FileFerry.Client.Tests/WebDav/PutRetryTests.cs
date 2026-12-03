using System.Net;
using FileFerry.Client.Retry;
using FileFerry.Client.WebDav;
using FileFerry.Core.Domain.Paths;

namespace FileFerry.Client.Tests.WebDav;

/// <summary>
/// Plain PUT against one-shot rejections. The transport disposes its request at every send
/// boundary, the request disposes its Content, and StreamContent disposes the stream it wraps -
/// so both retry mechanisms (the 401 with a rotated token, the transient 5xx of the retrying
/// store) rewind a stream that is alive, and the port keeps its promise that the adapter does
/// not close the caller's input stream.
/// </summary>
[Trait("Category", "Unit")]
public sealed class PutRetryTests : IDisposable
{
    private readonly FakeDavServer _server = new();

    /// <summary>
    /// Tear down the HTTP server.
    /// </summary>
    public void Dispose() => _server.Dispose();

    /// <summary>
    /// The most mundane failure there is: the app password was revoked between two requests.
    /// The transport answers 401 with a refreshed token and rewrites the very same body -
    /// which requires the stream of the first attempt to have survived that attempt.
    /// </summary>
    [Fact]
    public async Task Write_PutAnswered401OnceWithTheTokenRotated_RetryWins()
    {
        var issued = 0;
        var store = new WebDavRemoteStore(
            new HttpClient { BaseAddress = _server.BaseAddress },
            FakeDavServer.User,
            _ => Task.FromResult<string?>(Interlocked.Increment(ref issued) == 1 ? "rotated-away" : FakeDavServer.Token),
            chunkedOptions: null);

        var written = await store.WriteAsync(
            RemotePath.Parse("a.txt"), new MemoryStream([1, 2, 3]), CancellationToken.None);

        Assert.True(written.IsSuccess, written.IsFailure ? written.Error.Message : "written");
        Assert.Equal(2, Interlocked.CompareExchange(ref issued, 0, 0)); // exactly one rotation, no storm
        await using var body = (await store.ReadAsync(RemotePath.Parse("a.txt"), CancellationToken.None)).Value;
        var bytes = new byte[3];
        await body.ReadExactlyAsync(bytes, CancellationToken.None);
        Assert.Equal([1, 2, 3], bytes);
    }

    /// <summary>
    /// The transient path: a 503 on the first PUT, answered again by the retrying store's own
    /// rewinding loop - the same live-stream demand, one layer above the transport.
    /// </summary>
    [Fact]
    public async Task Write_PutAnsweredTransientOnce_RetryingStoreRewindsAndWins()
    {
        var store = new RetryingRemoteStore(
            _server.CreateStore(),
            new RetryPolicyOptions
            {
                BaseDelay = TimeSpan.FromMilliseconds(10),
                MaxDelay = TimeSpan.FromMilliseconds(20),
                MaxTotalDelay = TimeSpan.FromMilliseconds(1000),
            },
            new TaskDelay());
        _server.FailNextPut = HttpStatusCode.ServiceUnavailable;

        var written = await store.WriteAsync(
            RemotePath.Parse("b.txt"), new MemoryStream([4, 5]), CancellationToken.None);

        Assert.True(written.IsSuccess, written.IsFailure ? written.Error.Message : "written");
    }

    /// <summary>
    /// The port's contract line "the adapter does not close the input stream" (IRemoteWriter):
    /// even a perfectly successful write leaves the caller owning - and able to use - its stream.
    /// </summary>
    [Fact]
    public async Task Write_LeavesTheCallersStreamOpen()
    {
        var body = new MemoryStream([9]);

        var written = await _server.CreateStore().WriteAsync(
            RemotePath.Parse("c.txt"), body, CancellationToken.None);

        Assert.True(written.IsSuccess, written.IsFailure ? written.Error.Message : "written");
        body.Position = 0; // an ObjectDisposedException here is exactly what the port forbids
        Assert.Equal(9, body.ReadByte());
    }
}
