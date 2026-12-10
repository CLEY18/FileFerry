using FileFerry.Core.Domain;
using FileFerry.Core.Domain.Paths;
using FileFerry.Core.Ports;

namespace FileFerry.ContractTests;

/// <summary>
/// Contract suite for ALL <see cref="ILocalFileSystem"/> implementations: inherit the
/// class, provide a factory — and the same semantics is verified on the fake, plain-FS and SAF (L).
/// </summary>
[Trait("Category", "Contract")]
public abstract class LocalFileSystemContract
{
    /// <summary>
    /// A clean (empty) FS for each test — no state carried between cases.
    /// </summary>
    protected abstract ILocalFileSystem Create();

    /// <summary>
    /// Write and read — the same content round-trips.
    /// </summary>
    [Fact]
    public async Task Write_ThenRead_RoundTrips()
    {
        var fs = Create();
        var path = RelativePath.Parse("Docs/a b.txt");
        var payload = new byte[] { 1, 2, 3, 4 };

        var written = await fs.WriteAsync(path, new MemoryStream(payload), CancellationToken.None);
        written.AssertOk();
        Assert.Equal(payload.Length, written.Value.Size);

        var read = await fs.ReadAsync(path, CancellationToken.None);
        Assert.True(read.IsSuccess);
        using var stream = read.Value;
        Assert.Equal(payload, ToArray(stream));
    }

    /// <summary>
    /// The snapshot sees both the file and the (auto)created ancestor directories.
    /// </summary>
    [Fact]
    public async Task Snapshot_ListsFilesAndAncestorFolders()
    {
        var fs = Create();
        await fs.WriteAsync(RelativePath.Parse("a/b/c.txt"), new MemoryStream([9]), CancellationToken.None);

        var snapshot = await fs.SnapshotAsync(CancellationToken.None);
        Assert.True(snapshot.IsSuccess);

        var byPath = snapshot.Value.ToDictionary(static s => s.Path.ToString());
        Assert.Equal(EntryKind.File, byPath["a/b/c.txt"].Kind);
        Assert.Equal(EntryKind.Directory, byPath["a/b"].Kind);
    }

    /// <summary>
    /// Regression: the write snapshot must agree with <c>SnapshotAsync</c>
    /// in the evidence (size + mtime at second granularity) — otherwise the baseline gets an
    /// mtime the scan will never see and the file re-downloads every morning (endless churn).
    /// </summary>
    [Fact]
    public async Task Write_SnapshotAgreesWithScan_Evidence()
    {
        var fs = Create();
        var path = RelativePath.Parse("churn.txt");

        var written = await fs.WriteAsync(path, new MemoryStream([1, 2, 3, 4, 5]), CancellationToken.None);
        written.AssertOk();

        var scan = await fs.SnapshotAsync(CancellationToken.None);
        scan.AssertOk();
        var seen = Assert.Single(scan.Value, s => s.Path.Equals(path));

        Assert.Equal(written.Value.Size, seen.Size);
        AssertEvidenceAgreesWithScan(written.Value.ModifiedAt, seen.ModifiedAt);
    }

    /// <summary>
    /// The copy's evidence obeys the same law as the write's: the file system stamped the
    /// copy's own mtime and the scan shows exactly it, in UTC — a proof read as local time
    /// shifts the baseline by hours and the copy re-uploads forever.
    /// </summary>
    [Fact]
    public async Task Copy_SnapshotAgreesWithScan_Evidence()
    {
        var fs = Create();
        var source = RelativePath.Parse("origin.txt");
        var target = RelativePath.Parse("copies/copy.txt");
        await fs.WriteAsync(source, new MemoryStream([1, 2, 3]), CancellationToken.None);

        var copied = await fs.CopyAsync(source, target, CancellationToken.None);
        copied.AssertOk();

        var scan = await fs.SnapshotAsync(CancellationToken.None);
        scan.AssertOk();
        var seen = Assert.Single(scan.Value, s => s.Path.Equals(target));

        Assert.Equal(copied.Value.Size, seen.Size);
        AssertEvidenceAgreesWithScan(copied.Value.ModifiedAt, seen.ModifiedAt);
    }

    /// <summary>
    /// Evidence law: a produced mtime carries the zero (UTC) offset and agrees with the scan
    /// within a second. Any other offset was read as local time somewhere, and a baseline
    /// built on it sees a phantom change on every next scan.
    /// </summary>
    private static void AssertEvidenceAgreesWithScan(DateTimeOffset? produced, DateTimeOffset? scanned)
    {
        Assert.NotNull(produced);
        Assert.Equal(TimeSpan.Zero, produced.Value.Offset);
        Assert.NotNull(scanned);
        Assert.Equal(TimeSpan.Zero, scanned.Value.Offset);

        var drift = produced.Value - scanned.Value;
        Assert.True(drift <= TimeSpan.FromSeconds(1) && drift >= TimeSpan.FromSeconds(-1),
            $"evidence ({produced}) and scan ({scanned}) differ by more than a second");
    }

    /// <summary>
    /// Moving a local file — the source disappears, the target appears (identity, not a copy).
    /// </summary>
    [Fact]
    public async Task Move_RenamesFile()
    {
        var fs = Create();
        var from = RelativePath.Parse("old.txt");
        var to = RelativePath.Parse("nested/new.txt");
        await fs.WriteAsync(from, new MemoryStream([1]), CancellationToken.None);

        var moved = await fs.MoveAsync(from, to, CancellationToken.None);
        moved.AssertOk();
        Assert.True((await fs.ReadAsync(to, CancellationToken.None)).IsSuccess);
        var gone = await fs.ReadAsync(from, CancellationToken.None);
        Assert.True(gone.IsFailure);
        Assert.Equal(ErrorKind.NotFound, gone.Error.Kind);
    }

    /// <summary>
    /// The existence probe answers for a file, for a folder, and for a missing path — one resolve,
    /// never a tree walk (the replayed-move idempotence check costs this call).
    /// </summary>
    [Fact]
    public async Task Exists_ProbesFileFolderAndNothing()
    {
        var fs = Create();
        await fs.WriteAsync(RelativePath.Parse("sub/a.txt"), new MemoryStream([1]), CancellationToken.None);

        Assert.True((await fs.ExistsAsync(RelativePath.Parse("sub/a.txt"), CancellationToken.None)).Value);
        Assert.True((await fs.ExistsAsync(RelativePath.Parse("sub"), CancellationToken.None)).Value);
        Assert.False((await fs.ExistsAsync(RelativePath.Parse("nowhere.bin"), CancellationToken.None)).Value);
    }

    /// <summary>
    /// Moving a folder relocates the whole subtree.
    /// </summary>
    [Fact]
    public async Task Move_OfFolder_RelocatesSubtree()
    {
        var fs = Create();
        await fs.WriteAsync(RelativePath.Parse("src/a.txt"), new MemoryStream([1]), CancellationToken.None);
        await fs.WriteAsync(RelativePath.Parse("src/deep/b.txt"), new MemoryStream([2]), CancellationToken.None);

        Assert.True((await fs.MoveAsync(RelativePath.Parse("src"), RelativePath.Parse("dst"), CancellationToken.None)).IsSuccess);

        var snapshot = (await fs.SnapshotAsync(CancellationToken.None)).Value;
        Assert.DoesNotContain("src/a.txt", snapshot.Select(static s => s.Path.ToString()));
        Assert.Contains("dst/deep/b.txt", snapshot.Select(static s => s.Path.ToString()));

        // the folder itself relocates: a real FS leaves no empty shell at the old path,
        // and the ghost would make the next plan create it remotely for real
        Assert.DoesNotContain("src", snapshot.Select(static s => s.Path.ToString()));
        Assert.Contains("dst", snapshot.Select(static s => s.Path.ToString()));
    }

    /// <summary>
    /// Delete removes the entry; a second read yields <see cref="ErrorKind.NotFound"/>.
    /// </summary>
    [Fact]
    public async Task Delete_RemovesFile()
    {
        var fs = Create();
        var path = RelativePath.Parse("todelete.bin");
        await fs.WriteAsync(path, new MemoryStream([0]), CancellationToken.None);

        Assert.True((await fs.DeleteAsync(path, CancellationToken.None)).IsSuccess);
        var missing = await fs.ReadAsync(path, CancellationToken.None);
        Assert.True(missing.IsFailure);
        Assert.Equal(ErrorKind.NotFound, missing.Error.Kind);
    }

    /// <summary>
    /// Copy keeps the source (stash semantics: the original stays untouched until deletion).
    /// </summary>
    [Fact]
    public async Task Copy_KeepsSource()
    {
        var fs = Create();
        var from = RelativePath.Parse("file.txt");
        await fs.WriteAsync(from, new MemoryStream([7, 7]), CancellationToken.None);

        Assert.True((await fs.CopyAsync(from, RelativePath.Parse("FileFerry Trash/file.txt"), CancellationToken.None)).IsSuccess);
        Assert.True((await fs.ReadAsync(from, CancellationToken.None)).IsSuccess);
    }

    /// <summary>
    /// Moving onto an occupied target — <see cref="ErrorKind.Conflict"/> (no silent overwrite).
    /// </summary>
    [Fact]
    public async Task Move_OccupiedTarget_Conflicts()
    {
        var fs = Create();
        await fs.WriteAsync(RelativePath.Parse("a.txt"), new MemoryStream([1]), CancellationToken.None);
        await fs.WriteAsync(RelativePath.Parse("b.txt"), new MemoryStream([2]), CancellationToken.None);

        var moved = await fs.MoveAsync(RelativePath.Parse("a.txt"), RelativePath.Parse("b.txt"), CancellationToken.None);
        Assert.True(moved.IsFailure);
        Assert.Equal(ErrorKind.Conflict, moved.Error.Kind);
    }

    /// <summary>
    /// Cancellation is a working situation, not an I/O failure: an observed cancellation travels on
    /// as <see cref="OperationCanceledException"/>. An adapter that dresses it as a
    /// <see cref="SyncError"/> teaches the retry channel to restart the run the user has just stopped.
    /// </summary>
    [Fact]
    public async Task Cancellation_IsThrown_NotReturnedAsFailure()
    {
        var fs = Create();
        await fs.WriteAsync(RelativePath.Parse("seed.txt"), new MemoryStream([1, 2, 3]), CancellationToken.None);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fs.SnapshotAsync(cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => fs.WriteAsync(RelativePath.Parse("next.txt"), new MemoryStream([4]), cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => fs.CopyAsync(RelativePath.Parse("seed.txt"), RelativePath.Parse("copy.txt"), cancelled.Token));
    }

    /// <summary>
    /// The copy follows the write's shape: only tmp plus rename may touch the canonical name.
    /// A copy stopped halfway leaves no half file under the final name — an unindexed,
    /// un-TTL'd half copy there is a file the journal never promised and no purge will find.
    /// </summary>
    [Fact]
    public async Task Copy_CancelledLeavesNoCanonicalTarget()
    {
        var fs = Create();
        await fs.WriteAsync(RelativePath.Parse("seed.bin"), new MemoryStream([1, 2, 3, 4]), CancellationToken.None);
        var target = RelativePath.Parse("FileFerry Trash/2026/seed.bin");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => fs.CopyAsync(RelativePath.Parse("seed.bin"), target, cancelled.Token));
        Assert.False((await fs.ExistsAsync(target, CancellationToken.None)).Value);
    }

    private static byte[] ToArray(Stream stream)
    {
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }
}
