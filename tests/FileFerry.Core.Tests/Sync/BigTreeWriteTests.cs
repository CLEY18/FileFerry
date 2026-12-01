using FileFerry.Core.Domain;
using FileFerry.Core.Domain.Paths;
using FileFerry.Core.Fakes;
using FileFerry.Core.Ports;
using FileFerry.Core.Sync;
using FileFerry.Core.Sync.Execution;

namespace FileFerry.Core.Tests.Sync;

/// <summary>
/// Write amplification at tree size: stamping the plan of a run must cost the storage one
/// append call - a thousand-entry plan must not mean a thousand write transactions before
/// the first byte moves - and a run that projected nothing new must not rewrite the whole
/// baseline every quarter of an hour.
/// </summary>
[Trait("Category", "Unit")]
public sealed class BigTreeWriteTests
{
    private readonly FolderPair _pair = new(Guid.NewGuid(), Guid.NewGuid(), "sync", "tree", "Sync");
    private readonly MutableClock _clock = new();
    private readonly InMemoryRemoteStore _remote = new();
    private readonly InMemoryFileSystem _local = new();
    private readonly StashPolicy _stash = new(new StashPolicyOptions());

    /// <summary>
    /// The whole plan lands in one journal append; the per-step stamps keep their own calls.
    /// </summary>
    [Fact]
    public async Task Execute_StampsTheWholePlanInOneAppend()
    {
        var counting = new CountingState(new InMemorySyncStateRepository());
        var executor = new OperationExecutor(_local, _remote, counting, _stash, OperationExecutor.DefaultHandlers());
        var seeded = await _remote.SeedAsync(RemotePath.Parse("sync/seed.txt"), new MemoryStream([0]), CancellationToken.None);
        Assert.True(seeded.IsSuccess); // the pair root exists: MKCOL stays one level like the plan promises
        var plan = new List<SyncOperation>
        {
            new(OperationKind.CreateRemoteFolder, RelativePath.Parse("a")),
            new(OperationKind.CreateRemoteFolder, RelativePath.Parse("b")),
            new(OperationKind.CreateRemoteFolder, RelativePath.Parse("c")),
        };

        var report = await executor.ExecuteAsync(Ctx(), plan, CancellationToken.None);

        Assert.True(report.Completed, report.Error?.Message ?? "no error named");
        Assert.Equal(1, counting.BatchCalls);
        Assert.Equal(3, counting.SingleAppends); // the Applied stamps only - the plan itself rode the batch
    }

    /// <summary>
    /// The quiet run: nothing applied, nothing healed - the baseline already says everything
    /// the projection would write, so the storage owes it nothing.
    /// </summary>
    [Fact]
    public async Task Apply_NothingChanged_SkipsTheWholeBaselineRewrite()
    {
        var counting = new CountingState(new InMemorySyncStateRepository());
        var shared = new FileSnapshot(RelativePath.Parse("a.txt"), EntryKind.File, 1, _clock.UtcNow, "\"E1\"", "h1");
        await counting.ReplaceBaselineAsync(_pair.Id, [shared], CancellationToken.None);
        counting.ReplaceCalls = 0; // only the Apply pass counts

        await new BaselineUpdater(counting, _stash)
            .ApplyAsync(_pair.Id, [], ct: CancellationToken.None);

        Assert.Equal(0, counting.ReplaceCalls);
    }

    /// <summary>
    /// The mirror case: applied work must still replace - the skip is for no-ops, never for state.
    /// </summary>
    [Fact]
    public async Task Apply_ChangedProjection_StillReplacesBaseline()
    {
        var counting = new CountingState(new InMemorySyncStateRepository());
        var updater = new BaselineUpdater(counting, _stash);
        var after = new FileSnapshot(RelativePath.Parse("new.txt"), EntryKind.File, 2, _clock.UtcNow, "\"E2\"", null);

        await updater.ApplyAsync(
            _pair.Id,
            [new SyncOperation(OperationKind.UploadToRemote, RelativePath.Parse("new.txt"), After: after)],
            ct: CancellationToken.None);

        Assert.Equal(1, counting.ReplaceCalls);
        Assert.Equal(["new.txt"], (await counting.LoadBaselineAsync(_pair.Id, CancellationToken.None)).Select(static s => s.Path.ToString()));
    }

    private SyncRunContext Ctx() =>
        new(_pair, _clock.UtcNow,
            new Dictionary<RelativePath, FileSnapshot>(),
            new Dictionary<RelativePath, FileSnapshot>(),
            new Dictionary<RelativePath, FileSnapshot>());

    /// <summary>
    /// Records who calls the expensive ports; every other call rides the wrapped fake.
    /// </summary>
    private sealed class CountingState(ISyncStateRepository inner) : ISyncStateRepository
    {
        public int BatchCalls { get; set; }

        public int SingleAppends { get; set; }

        public int ReplaceCalls { get; set; }

        public Task<IReadOnlyList<FileSnapshot>> LoadBaselineAsync(Guid pairId, CancellationToken ct) =>
            inner.LoadBaselineAsync(pairId, ct);

        public Task ReplaceBaselineAsync(Guid pairId, IReadOnlyList<FileSnapshot> baseline, CancellationToken ct)
        {
            ReplaceCalls++;
            return inner.ReplaceBaselineAsync(pairId, baseline, ct);
        }

        public Task AppendJournalAsync(Guid pairId, JournalEntry entry, CancellationToken ct)
        {
            SingleAppends++;
            return inner.AppendJournalAsync(pairId, entry, ct);
        }

        public Task AppendJournalBatchAsync(Guid pairId, IReadOnlyList<JournalEntry> entries, CancellationToken ct)
        {
            BatchCalls++;
            return inner.AppendJournalBatchAsync(pairId, entries, ct);
        }

        public Task<IReadOnlyList<JournalEntry>> LoadJournalAsync(Guid pairId, CancellationToken ct) =>
            inner.LoadJournalAsync(pairId, ct);

        public Task ClearJournalAsync(Guid pairId, CancellationToken ct) => inner.ClearJournalAsync(pairId, ct);

        public Task SaveRunLogAsync(SyncRunLog runLog, CancellationToken ct) => inner.SaveRunLogAsync(runLog, ct);

        public Task<IReadOnlyList<SyncRunLog>> RecentRunsAsync(Guid pairId, int limit, CancellationToken ct) =>
            inner.RecentRunsAsync(pairId, limit, ct);
    }
}
