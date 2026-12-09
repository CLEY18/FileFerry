using System.Net;
using System.Text;
using FileFerry.Client.WebDav;
using FileFerry.Core.Domain;

namespace FileFerry.Client.Tests.WebDav;

/// <summary>
/// The body surface of the transport: a pass-through view must not downgrade the async I/O it
/// wraps, and a connection broken mid-body is the network's verdict - not an exception escaping
/// through the Result contract into the run's last-resort catch (which files Unknown, and the
/// retry layer skips that class).
/// </summary>
[Trait("Category", "Unit")]
public sealed class BodyStreamTests
{
    [Fact]
    public async Task NonClosingStream_ReadAsync_DelegatesToInner()
    {
        await using var inner = new AsyncOnlyStream(new MemoryStream(Encoding.UTF8.GetBytes("payload")));
        await using var view = new NonClosingStream(inner);

        var buffer = new byte[16];
        var read = await view.ReadAsync(buffer, 0, buffer.Length, CancellationToken.None);

        Assert.Equal("payload", System.Text.Encoding.UTF8.GetString(buffer, 0, read));
    }

    [Fact]
    public async Task NonClosingStream_CopyToAsync_KeepsTheAsyncSurface()
    {
        await using var inner = new AsyncOnlyStream(new MemoryStream(Encoding.UTF8.GetBytes("payload")));
        await using var view = new NonClosingStream(inner);
        using var destination = new MemoryStream();

        await view.CopyToAsync(destination, 81920, CancellationToken.None);

        Assert.Equal("payload", System.Text.Encoding.UTF8.GetString(destination.ToArray()));
    }

    [Fact]
    public async Task NonClosingStream_WriteAndFlushAsync_DelegateToInner()
    {
        await using var inner = new AsyncOnlyStream(new MemoryStream());
        await using var view = new NonClosingStream(inner);

        await view.WriteAsync(new byte[] { 7, 7 }, 0, 2, CancellationToken.None);
        await view.FlushAsync(CancellationToken.None);

        Assert.Equal(new byte[] { 7, 7 }, inner.Inner.ToArray());
    }

    [Fact]
    public async Task Collecting_BodyBrokenMidRead_AnswersNetworkFailure_NotAnException()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.MultiStatus)
        {
            Content = new StreamContent(new BreakAfterFirstChunkStream()),
        };

        var result = await DavTransport.ReadBodyCappedAsync(response, "PROPFIND", CancellationToken.None);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorKind.Network, result.Error.Kind);
    }

    /// <summary>
    /// A stream whose sync members always throw: any async call that silently degrades to them
    /// fails the test through the exception, which is exactly the bug being pinned.
    /// </summary>
    private sealed class AsyncOnlyStream : Stream
    {
        public AsyncOnlyStream(MemoryStream inner) => Inner = inner;

        public MemoryStream Inner { get; }

        public override bool CanRead => Inner.CanRead;

        public override bool CanSeek => Inner.CanSeek;

        public override bool CanWrite => Inner.CanWrite;

        public override long Length => Inner.Length;

        public override long Position { get => Inner.Position; set => Inner.Position = value; }

        public override void Flush() => throw new NotSupportedException("sync path must not be taken");

        public override ValueTask DisposeAsync() => Inner.DisposeAsync();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException("sync path must not be taken");

        public override long Seek(long offset, SeekOrigin origin) => Inner.Seek(offset, origin);

        public override void SetLength(long value) => Inner.SetLength(value);

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException("sync path must not be taken");

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => Inner.ReadAsync(buffer, cancellationToken);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => Inner.ReadAsync(buffer, offset, count, cancellationToken);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => Inner.WriteAsync(buffer, cancellationToken);

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => Inner.WriteAsync(buffer, offset, count, cancellationToken);

        public override Task FlushAsync(CancellationToken cancellationToken) => Inner.FlushAsync(cancellationToken);

        public override Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken) => Inner.CopyToAsync(destination, bufferSize, cancellationToken);
    }

    /// <summary>
    /// Hands out one chunk, then the connection "breaks" the way sockets break: IOException.
    /// </summary>
    private sealed class BreakAfterFirstChunkStream : MemoryStream
    {
        private int _reads;

        public BreakAfterFirstChunkStream()
            : base(System.Text.Encoding.UTF8.GetBytes("<?xml version=\"1.0\"?><d:multistatus"))
        {
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (++_reads > 1)
            {
                throw new IOException("The response ended prematurely (connection reset mid-body)");
            }

            return base.ReadAsync(buffer, cancellationToken);
        }
    }
}
