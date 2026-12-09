using System.Text;
using FileFerry.Core.Domain;
using FileFerry.Core.Domain.Paths;
using FileFerry.Core.Fakes;
using FileFerry.Core.Ports;
using FileFerry.Core.Sync;

namespace FileFerry.Core.Tests.Sync;

/// <summary>
/// A cancellation arriving in the tail stages (stash purge, temp sweep) — after every operation
/// was applied and the baseline projected — must stop only the housekeeping, not the report.
/// The tail is best-effort by its own comment; the journal must still tell the truth: the run
/// completed, with its real counters and the AppliedBaseline event.
/// </summary>
[Trait("Category", "SyncScenario")]
public sealed class TailCancellationRunTests
{
    private static readonly RelativePath Trash = RelativePath.Parse("FileFerry Trash");

    private readonly MutableClock _clock = new();
    private readonly StashPolicy _stash = new(new StashPolicyOptions());
    private readonly InMemorySyncStateRepository _state = new();
    private readonly FakeSyncScopeFactory _scopes = new();
    private readonly FixedProbe _probe = new();
    private readonly FolderPair _pair = new(Guid.NewGuid(), Guid.NewGuid(), "sync", "tree", "Sync");
    private readonly InMemoryFileSystem _local;
    private readonly InMemoryRemoteStore _remote;
    private readonly InMemoryStashRepository _stashIndex = new();

    public TailCancellationRunTests()
    {
        _local = new InMemoryFileSystem(_clock);
        _remote = new InMemoryRemoteStore(_clock);
        _scopes.Add(new SyncRunScope(_pair, _local, _remote, _probe));
    }

    [Fact]
    public async Task Cancellation_AtPurgeStart_CompletedRun_ReportsSuccessWithCounters()
    {
        // one file to upload: the run has real work applied before the tail begins
        await using (var stream = new MemoryStream(Encoding.UTF8.GetBytes("V")))
        {
            Assert.True((await _local.WriteAsync(RelativePath.Parse("keep.txt"), stream, CancellationToken.None)).IsSuccess);
        }

        // one expired buffer copy: the purge loop has something to walk, so its cancellation check fires
        var path = Trash.Combine(RelativePath.Parse("old/a.txt"));
        await using (var stream = new MemoryStream(Encoding.UTF8.GetBytes("copy")))
        {
            Assert.True((await _local.WriteAsync(path, stream, CancellationToken.None)).IsSuccess);
        }

        await _stashIndex.AddAsync(new StashEntry(_pair.Id, path, RelativePath.Parse("old/a.txt"), _clock.UtcNow - TimeSpan.FromDays(40)),
            CancellationToken.None);

        using var cts = new CancellationTokenSource();
        var result = await Engine(new CancelOnListStash(_stashIndex, cts)).RunAsync(_pair.Id, cts.Token);

        // the truth: everything was applied and projected; only the housekeeping was cut
        Assert.True(result.IsSuccess);
        Assert.Equal(SyncRunOutcome.Success, result.Value.Outcome);
        Assert.Equal(1, result.Value.Planned);
        Assert.Equal(1, result.Value.Applied);
        Assert.Null(result.Value.Error);

        var log = (await _state.RecentRunsAsync(_pair.Id, 5, CancellationToken.None)).Single();
        Assert.Contains(log.Events, static e => e.Kind == EventKind.AppliedBaseline);
        Assert.DoesNotContain(log.Events, static e => e.Kind == EventKind.RunCancelled);
    }

    [Fact]
    public async Task Cancellation_DuringTempSweep_ScanRun_ReportsWithoutCancelEvent()
    {
        // two write fragments: the sweep cancels mid-walk — its next check meets the stop
        await SeedTmpAsync();
        await SeedTmpAsync();

        using var cts = new CancellationTokenSource();
        _scopes.Add(new SyncRunScope(_pair, new CancelOnSecondTmpDeleteFileSystem(_local, cts), _remote, _probe));

        var result = await Engine(_stashIndex).RunAsync(_pair.Id, cts.Token);

        Assert.True(result.IsSuccess);
        Assert.Equal(SyncRunOutcome.Success, result.Value.Outcome);

        var log = (await _state.RecentRunsAsync(_pair.Id, 5, CancellationToken.None)).Single();
        Assert.DoesNotContain(log.Events, static e => e.Kind == EventKind.RunCancelled);
    }

    private SyncRun Engine(IStashRepository stashIndex) =>
        new(
            _scopes,
            new SyncPlanner(new MergePlanner(new KeepBothStrategy(), _stash), _stash),
            _state,
            _stash,
            _clock,
            stashIndex: stashIndex);

    private async Task SeedTmpAsync()
    {
        // the exact litter shape of our own write path (SAF form): .tmp- plus 32 hex
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes("frag"));
        Assert.True((await _local.WriteAsync(RelativePath.Parse(LocalTempNames.ForSafDocument()), stream, CancellationToken.None)).IsSuccess);
    }

    /// <summary>
    /// Index wrapper: the system stops the run right as the purge lists its rows.
    /// </summary>
    private sealed class CancelOnListStash(InMemoryStashRepository inner, CancellationTokenSource cts) : IStashRepository
    {
        public Task<IReadOnlyList<StashEntry>> ListAsync(Guid pairId, CancellationToken ct)
        {
            var entries = inner.ListAsync(pairId, ct);
            cts.Cancel(); // a worker stop arriving exactly here
            return entries;
        }

        public Task AddAsync(StashEntry entry, CancellationToken ct) => inner.AddAsync(entry, ct);

        public Task RemoveAsync(Guid pairId, RelativePath stashPath, CancellationToken ct) => inner.RemoveAsync(pairId, stashPath, ct);

        public Task RemoveUnderAsync(Guid pairId, RelativePath stashPrefix, CancellationToken ct) => inner.RemoveUnderAsync(pairId, stashPrefix, ct);

        public Task<IReadOnlyList<OrphanedStashEntry>> ListOrphansAsync(CancellationToken ct) => inner.ListOrphansAsync(ct);
    }

    /// <summary>
    /// FS wrapper: the second fragment deletion begins already cancelled (the stop arrived between fragments).
    /// </summary>
    private sealed class CancelOnSecondTmpDeleteFileSystem(InMemoryFileSystem inner, CancellationTokenSource cts) : ILocalFileSystem
    {
        private int _tmpDeletes;

        public Task<Result<IReadOnlyList<FileSnapshot>, SyncError>> SnapshotAsync(CancellationToken ct) => inner.SnapshotAsync(ct);

        public Task<Result<Stream, SyncError>> ReadAsync(RelativePath path, CancellationToken ct) => inner.ReadAsync(path, ct);

        public Task<Result<bool, SyncError>> ExistsAsync(RelativePath path, CancellationToken ct) => inner.ExistsAsync(path, ct);

        public Task<Result<FileSnapshot, SyncError>> WriteAsync(RelativePath path, Stream content, CancellationToken ct) =>
            inner.WriteAsync(path, content, ct);

        public Task<Result<Ok, SyncError>> CreateFolderAsync(RelativePath path, CancellationToken ct) => inner.CreateFolderAsync(path, ct);

        public Task<Result<FileSnapshot, SyncError>> CopyAsync(RelativePath from, RelativePath to, CancellationToken ct) =>
            inner.CopyAsync(from, to, ct);

        public Task<Result<Ok, SyncError>> MoveAsync(RelativePath from, RelativePath to, CancellationToken ct) => inner.MoveAsync(from, to, ct);

        public Task<Result<Ok, SyncError>> DeleteAsync(RelativePath path, CancellationToken ct)
        {
            if (path.ToString().StartsWith(".tmp-", StringComparison.Ordinal) && Interlocked.Increment(ref _tmpDeletes) == 1)
            {
                cts.Cancel(); // the stop lands between fragments; the sweep's next check throws
            }

            return inner.DeleteAsync(path, ct);
        }
    }
}
