namespace FileFerry.Client.WebDav;

/// <summary>
/// A pass-through view that survives its holder's disposal. The transport disposes its request
/// at every send boundary, the request disposes its Content, and StreamContent disposes the
/// stream it wraps - yet the port promises the caller's stream outlives the call, because every
/// retry rewinds it for the next attempt. Disposing this view closes nothing.
/// </summary>
internal sealed class NonClosingStream(Stream inner) : Stream
{
    public override bool CanRead => inner.CanRead;

    public override bool CanSeek => inner.CanSeek;

    public override bool CanWrite => inner.CanWrite;

    public override long Length => inner.Length;

    public override long Position
    {
        get => inner.Position;
        set => inner.Position = value;
    }

    public override void Flush() => inner.Flush();

    // The async surface delegates too: the wrapped file is opened FileOptions.Asynchronous and
    // the content serialization is async end to end - the base Stream fallback would read a
    // multi-megabyte body through blocking calls on pool threads and waste the async handle.
    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => inner.ReadAsync(buffer, cancellationToken);

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        inner.ReadAsync(buffer, offset, count, cancellationToken);

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => inner.WriteAsync(buffer, cancellationToken);

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        inner.WriteAsync(buffer, offset, count, cancellationToken);

    public override void CopyTo(Stream destination, int bufferSize) => inner.CopyTo(destination, bufferSize);

    public override Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken) =>
        inner.CopyToAsync(destination, bufferSize, cancellationToken);

    public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

    public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);

    public override void SetLength(long value) => inner.SetLength(value);

    public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);

    /// <summary>The whole point: the inner stream was never owned here, so closing the view closes nothing.</summary>
    protected override void Dispose(bool disposing)
    {
    }

    /// <summary>The async close is as much a stranger to the inner stream as the sync one.</summary>
    public override ValueTask DisposeAsync() => default;
}
