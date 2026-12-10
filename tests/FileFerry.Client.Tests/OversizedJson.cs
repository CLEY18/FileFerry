using System.Text;
using FileFerry.Client.WebDav;

namespace FileFerry.Client.Tests;

/// <summary>
/// A well-formed JSON handshake grown past the transport's cap: the payload a real server
/// sends plus padding to the balloon. Reads are counted, so a test can demand that the ceiling
/// stops the reader - a refusal after swallowing everything would not be a ceiling.
/// </summary>
internal static class OversizedJson
{
    internal static (StreamContent Content, Func<long> BytesRead) Handshake(string payload)
    {
        var pad = new string('x', DavTransport.MetadataBodyCapBytes + 256 * 1024);
        var text = payload[..^1] + ",\"pad\":\"" + pad + "\"}";
        var counter = new CountingStream(new MemoryStream(Encoding.UTF8.GetBytes(text)));
        return (new StreamContent(counter), () => counter.BytesRead);
    }

    private sealed class CountingStream(Stream inner) : Stream
    {
        public long BytesRead { get; private set; }

        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }

        public override void Flush() => inner.Flush();

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = inner.Read(buffer, offset, count);
            BytesRead += read;
            return read;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            var read = await inner.ReadAsync(buffer, offset, count, ct).ConfigureAwait(false);
            BytesRead += read;
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var read = await inner.ReadAsync(buffer, ct).ConfigureAwait(false);
            BytesRead += read;
            return read;
        }

        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => inner.SetLength(value);
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
