using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using FileFerry.Core.Domain;
using FileFerry.Core.Domain.Paths;

namespace FileFerry.Client.WebDav;

/// <summary>
/// Chunked upload as Nextcloud speaks it: the file travels in chunks to the temporary directory
/// <c>uploads/{user}/{transferId}/</c> — a chunk named "&lt;offset:D16&gt;" + the
/// <c>OC-Chunk-Offset</c> header — and the server keeps their aggregate in the transaction's
/// ".file" node; <c>MOVE</c> of that node to the destination is what lands the target file, so
/// the assembly names its target exactly as a rename does: through the escaped Destination.
/// The deterministic <see cref="TransferIdFor"/> (hash of destination+size) ties a dead
/// transaction to its (destination, size) pair: the next attempt finds the leftover site by name
/// and wipes it — an upload never resumes from half-written chunks of a stranger, it starts clean.
/// The wipe presumes serialized movement: "one pair, one run" in the engine keeps a pair from
/// writing the same site twice at once, and nothing here serializes across pairs — two pairs
/// pointed at one path would wipe each other's transactions.
/// </summary>
internal sealed class ChunkedV2Uploader
{
    private readonly DavTransport _transport;
    private readonly ChunkUploadOptions _options;

    /// <summary>
    /// Uploader over the same transport as the main <see cref="WebDavRemoteStore"/>.
    /// </summary>
    public ChunkedV2Uploader(DavTransport transport, ChunkUploadOptions options)
    {
        _transport = transport;
        _options = options;
    }

    /// <summary>
    /// The chunked-path threshold in bytes — the store needs it to buffer non-seekable streams.
    /// </summary>
    public long ThresholdBytes => _options.ChunkedThresholdBytes;

    /// <summary>
    /// Whether a file of this size should take the chunked path (unknown length — no).
    /// </summary>
    public bool ShouldUseChunked(long? size) => ThresholdBytes > 0 && size > ThresholdBytes;

    /// <summary>
    /// Uploads <paramref name="content"/> to <paramref name="destination"/>; on success, the actual
    /// number of bytes uploaded. The transaction always starts from an empty site: chunks a dead
    /// process left behind may belong to another file of the same name and size, and content is
    /// only ever trusted from this stream.
    /// </summary>
    public async Task<Result<long, SyncError>> UploadAsync(
        RemotePath destination,
        Stream content,
        long? contentLength,
        CancellationToken ct)
    {
        var transferId = TransferIdFor(destination, contentLength);

        var stagingError = await ResetTransferSiteAsync(transferId, ct).ConfigureAwait(false);
        if (stagingError is not null)
        {
            return Result<long, SyncError>.Failure(stagingError);
        }

        var buffer = new byte[_options.ChunkSizeBytes];
        long offset = 0;
        while (contentLength is null || offset < contentLength.Value)
        {
            var filled = await ReadFullAsync(content, buffer, ct).ConfigureAwait(false);
            if (filled == 0)
            {
                break; // EOF earlier than expected — the consistency check is below
            }

            var putError = await PutChunkAsync(transferId, offset, buffer.AsMemory(0, filled), ct)
                .ConfigureAwait(false);
            if (putError is not null)
            {
                return Result<long, SyncError>.Failure(putError);
            }

            offset += filled;
        }

        if (contentLength is long declared && offset != declared)
        {
            // The file changed/was cut short during reading — the server-side state is untrustworthy, leave the target alone.
            return Result<long, SyncError>.Failure(SyncError.Of(
                ErrorKind.Conflict,
                $"Stream '{destination}' yielded {offset} bytes instead of the declared {declared}."));
        }

        var finalizeError = await FinalizeAsync(transferId, destination, ct).ConfigureAwait(false);
        if (finalizeError is not null)
        {
            await AbortQuietlyAsync(transferId).ConfigureAwait(false);
            return Result<long, SyncError>.Failure(finalizeError);
        }

        return Result<long, SyncError>.Success(offset);
    }

    /// <summary>
    /// Transaction id: the same (destination, size) maps to the same site, so leftovers of an
    /// interrupted transaction are findable — and they only ever get deleted, never reused;
    /// unknown length — random (a stream with no declared size is never retryable anyway).
    /// </summary>
    public static string TransferIdFor(RemotePath destination, long? contentLength)
    {
        if (contentLength is null)
        {
            return Guid.NewGuid().ToString("N");
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{destination}|{contentLength.Value.ToString(CultureInfo.InvariantCulture)}"));
        return Convert.ToHexString(hash).ToLowerInvariant()[..16];
    }

    /// <summary>
    /// Clean-stages the transaction site: any leftover under this transfer name — a dead
    /// transaction's chunks, possibly of another file (same name and size is not the same
    /// content) — is deleted, then an empty directory is <c>MKCOL</c>-ed. Uploads never resume
    /// from half-written chunks; they start fresh against this stream. "Deleted" is earned, not
    /// assumed: only an accepted deletion (gone, or never there) certifies the site — a refused
    /// wipe would leave the remnants under chunks staged on top of them.
    /// </summary>
    private async Task<SyncError?> ResetTransferSiteAsync(string transferId, CancellationToken ct)
    {
        var url = _transport.UploadsUrlFor(transferId + "/");
        var wiped = await _transport.SendAsync(
            () => new HttpRequestMessage(HttpMethod.Delete, url), ct: ct).ConfigureAwait(false);
        if (wiped.IsFailure)
        {
            return wiped.Error; // no answer at all is the least clean of them
        }

        using (var wipe = wiped.Value)
        {
            var code = (int)wipe.StatusCode;
            // 207 is 2xx by class and a partial verdict by the RFC - chunks that survived the
            // refusal would sit under the new upload's offsets
            if (code is 207 or not (404 or (>= 200 and <= 299)))
            {
                return DavTransport.ToSyncError("DELETE uploads", transferId, wipe);
            }
        }

        var sent = await _transport.SendAsync(
            () => new HttpRequestMessage(new HttpMethod("MKCOL"), url), ct: ct).ConfigureAwait(false);
        if (sent.IsFailure)
        {
            return sent.Error;
        }

        using var response = sent.Value;
        return response.StatusCode is HttpStatusCode.Created or HttpStatusCode.MethodNotAllowed
            ? null
            : DavTransport.ToSyncError("MKCOL uploads", transferId, response);
    }

    /// <summary>
    /// Uploads one chunk at <paramref name="offset"/> (name = the offset in D16 format).
    /// </summary>
    private async Task<SyncError?> PutChunkAsync(string transferId, long offset, ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        var url = _transport.UploadsUrlFor(
            $"{transferId}/{offset.ToString("D16", CultureInfo.InvariantCulture)}");
        var payload = data.ToArray();
        var sent = await _transport.SendAsync(
            () =>
            {
                var request = new HttpRequestMessage(HttpMethod.Put, url) { Content = new ByteArrayContent(payload) };
                request.Content.Headers.TryAddWithoutValidation(
                    "OC-Chunk-Offset",
                    offset.ToString(CultureInfo.InvariantCulture));
                return request;
            },
            ct: ct).ConfigureAwait(false);
        if (sent.IsFailure)
        {
            return sent.Error;
        }

        using var response = sent.Value;
        return response.IsSuccessStatusCode
            ? null
            : DavTransport.ToSyncError("PUT chunk", url.ToString(), response);
    }

    /// <summary>
    /// Finalize: <c>MOVE</c> of the transaction's ".file" node makes the server land its aggregate
    /// at the destination. No Overwrite header: a repeated upload of the same file replaces the
    /// target exactly as a plain PUT would — this is the tail of a write, not a rename that must
    /// refuse an occupied name. The request carries no body, yet its answer waits for work over
    /// the whole file, so it travels exempt from the metadata answer window.
    /// </summary>
    private async Task<SyncError?> FinalizeAsync(string transferId, RemotePath destination, CancellationToken ct)
    {
        var url = _transport.UploadsUrlFor(transferId + "/.file");
        // the escaped wire form (see the MOVE header): the assembly lands under the exact name,
        // not under the bytes a header survives a display-form URI with
        var destinationUrl = _transport.UrlFor(destination).AbsoluteUri;
        var sent = await _transport.SendAsync(
            () =>
            {
                var request = new HttpRequestMessage(new HttpMethod("MOVE"), url);
                request.Headers.TryAddWithoutValidation("Destination", destinationUrl);
                return request;
            },
            ct: ct,
            assemblyMayOutrunTheWindow: true).ConfigureAwait(false);
        if (sent.IsFailure)
        {
            return sent.Error;
        }

        using var response = sent.Value;
        return response.IsSuccessStatusCode
            ? null
            : DavTransport.ToSyncError("MOVE assembly", destination.ToString(), response);
    }

    /// <summary>
    /// Removes the transaction directory after a failed finalize (error swallowed — best-effort).
    /// </summary>
    private async Task AbortQuietlyAsync(string transferId)
    {
        try
        {
            var sent = await _transport.SendAsync(
                () => new HttpRequestMessage(HttpMethod.Delete, _transport.UploadsUrlFor(transferId + "/")),
                ct: CancellationToken.None).ConfigureAwait(false);
            if (sent.IsSuccess)
            {
                sent.Value.Dispose();
            }
        }
        catch (Exception)
        {
            // The next attempt with the same transferId will recreate/re-stage the site.
        }
    }

    /// <summary>
    /// Reads the stream into the buffer until full or EOF; returns the number of bytes actually read.
    /// </summary>
    private static async Task<int> ReadFullAsync(Stream stream, Memory<byte> buffer, CancellationToken ct)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer[total..], ct).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }
}
