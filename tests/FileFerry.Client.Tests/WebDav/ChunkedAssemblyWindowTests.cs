using FileFerry.Client.WebDav;
using FileFerry.ContractTests;
using FileFerry.Core.Domain;
using FileFerry.Core.Domain.Paths;

namespace FileFerry.Client.Tests.WebDav;

/// <summary>
/// The answer window bounds requests whose work is cheap. Assembly is the exception written into
/// the transport: the request itself carries nothing, yet the server answers only after gluing
/// every chunk — work proportional to a whole file. Releasing it early would throw away every
/// byte that already travelled and make the retry start the upload from its first chunk, so the
/// assembly request keeps the patience of the upload it finishes. The chunks around it stay
/// ordinary requests: a server silent on cheap work must still lose the run, not hold it.
/// The window is injected (300 ms), so these tests speak to the same transport code that waits
/// half a minute in production.
/// </summary>
[Trait("Category", "Unit")]
public sealed class ChunkedAssemblyWindowTests : IDisposable
{
    private static readonly TimeSpan TestWindow = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan Stall = TimeSpan.FromMilliseconds(1200); // four windows
    private static readonly ChunkUploadOptions TinyChunks = new()
    {
        ChunkedThresholdBytes = 160,
        ChunkSizeBytes = 64,
    };

    private readonly FakeDavServer _server = new();

    /// <summary>
    /// Tear down the HTTP server.
    /// </summary>
    public void Dispose() => _server.Dispose();

    /// <summary>
    /// The server dawdles on assembly over four answer windows: the upload still completes,
    /// byte-exact — the patience of the file covers the request that closes it.
    /// </summary>
    [Fact]
    public async Task AssemblyThatOutrunsTheWindow_StillCompletesByteExact()
    {
        _server.AssemblyDelay = Stall;
        var payload = Payload(500);

        var uploaded = await CreateUploader().UploadAsync(
            RemotePath.Parse("dawdling.bin"), new MemoryStream(payload), payload.Length, CancellationToken.None);

        uploaded.AssertOk();
        Assert.Equal(500, uploaded.Value);
        var read = await _server.CreateStore().ReadAsync(RemotePath.Parse("dawdling.bin"), CancellationToken.None);
        read.AssertOk();
        await using (read.Value)
        {
            using var received = new MemoryStream();
            await read.Value.CopyToAsync(received);
            Assert.Equal(payload, received.ToArray());
        }
    }

    /// <summary>
    /// The exemption belongs to assembly alone: a server that falls silent while a single chunk
    /// is cheap work loses the run as the ordinary network failure — the transaction is not
    /// blanket-exempt, or no stalled upload would ever end.
    /// </summary>
    [Fact]
    public async Task AChunkStallingPastTheWindow_FailsAsSilence()
    {
        _server.ChunkDelay = Stall;

        var payload = Payload(500);
        var uploaded = await CreateUploader().UploadAsync(
            RemotePath.Parse("silent.bin"), new MemoryStream(payload), payload.Length, CancellationToken.None);

        Assert.True(uploaded.IsFailure);
        Assert.Equal(ErrorKind.Network, uploaded.Error.Kind);
        Assert.Contains("silence", uploaded.Error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, _server.LiveTransferCount); // the transaction stays as a leftover - the next attempt wipes and restages it
    }

    private ChunkedV2Uploader CreateUploader() =>
        new(
            new DavTransport(
                DavHttpClient.Create(_server.BaseAddress),
                _server.BaseAddress,
                FakeDavServer.User,
                static _ => Task.FromResult<string?>(FakeDavServer.Token),
                TestWindow),
            TinyChunks);

    private static byte[] Payload(int count)
    {
        var buffer = new byte[count];
        new Random(7).NextBytes(buffer);
        return buffer;
    }
}
