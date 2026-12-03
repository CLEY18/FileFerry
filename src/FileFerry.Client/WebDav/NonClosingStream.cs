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
