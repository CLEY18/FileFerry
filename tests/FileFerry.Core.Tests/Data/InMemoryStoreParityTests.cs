using FileFerry.Core.Domain;
using FileFerry.Core.Domain.Paths;
using FileFerry.Core.Fakes;
using FileFerry.Core.Ports;

namespace FileFerry.Core.Tests.Data;

/// <summary>
/// The in-memory stores exist to predict the SQLite ones; every promise here is the real
/// adapter's observable behavior restated over the fake. A fake that answers these differently
/// is the reason a scenario could go green in Core.Tests and red in the contract suite.
/// </summary>
[Trait("Category", "Unit")]
public sealed class InMemoryStoreParityTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 29, 10, 0, 0, TimeSpan.Zero);

    private readonly InMemorySyncStateRepository _state = new();
    private readonly InMemoryStashRepository _index = new();
    private readonly Guid _pair = Guid.NewGuid();

    [Fact]
    public async Task Baseline_ReadsInPathOrder()
    {
        // ORDER BY path: the real storage returns the projection sorted, never in insert order
        var deep = Snapshot("zeta/z.txt");
        var first = Snapshot("alpha/a.txt");
        await _state.ReplaceBaselineAsync(_pair, [deep, first], CancellationToken.None);

        var loaded = await _state.LoadBaselineAsync(_pair, CancellationToken.None);

        Assert.Equal(["alpha/a.txt", "zeta/z.txt"], loaded.Select(static s => s.Path.ToString()));
    }

    [Fact]
    public async Task RunLog_ReSaveKeepsTheOriginalStart()
    {
        // the upsert updates finish/outcome where the row already exists - the start stamp of a
        // run already begun is not rewritten by the report that closes it
        var run = Guid.NewGuid();
        var started = T0;
        await _state.SaveRunLogAsync(
            new SyncRunLog(run, _pair, started, null, SyncRunOutcome.Running, [new SyncEvent(started, EventKind.RunStarted)]),
            CancellationToken.None);

        await _state.SaveRunLogAsync(
            new SyncRunLog(run, _pair, started.AddHours(9), started.AddHours(9), SyncRunOutcome.Success, []),
            CancellationToken.None);

        var stored = Assert.Single(await _state.RecentRunsAsync(_pair, 10, CancellationToken.None));
        Assert.Equal(started, stored.StartedAt);
        Assert.Equal(SyncRunOutcome.Success, stored.Outcome);
    }

    [Fact]
    public async Task StashTreeKey_IsTheStoragesOwnSentence_NotTheWriters()
    {
        // the real insert derives the tree from the pair's grant and ignores whatever the writer
        // handed; a test that smuggled a tree in through the entry would be green only here
        _index.GrantOf = _ => "grant://tree";
        var retires = Guid.NewGuid();
        _index.RetirePair(retires);

        await _index.AddAsync(
            new StashEntry(retires, RelativePath.Parse("FileFerry Trash/s/a.txt"), RelativePath.Parse("a.txt"), T0, "written://lie"),
            CancellationToken.None);

        var orphan = Assert.Single(await _index.ListOrphansAsync(CancellationToken.None));
        Assert.Equal("grant://tree", orphan.TreeKey);
        var row = Assert.Single(await _index.ListAsync(retires, CancellationToken.None));
        Assert.Equal(string.Empty, row.TreeKey); // the list projection does not carry a tree (same columns as the real SELECT)
    }

    [Fact]
    public async Task StashListOrder_TiesBreakOnPath()
    {
        // ORDER BY created_at DESC, stash_path: two copies born in the same instant order by name
        await _index.AddAsync(CopyAtT0("FileFerry Trash/a.txt"), CancellationToken.None);
        await _index.AddAsync(CopyAtT0("FileFerry Trash/b.txt"), CancellationToken.None);

        var rows = await _index.ListAsync(_pair, CancellationToken.None);

        Assert.Equal(
            ["FileFerry Trash/a.txt", "FileFerry Trash/b.txt"],
            rows.Select(static r => r.StashPath.ToString()));
    }

    private StashEntry CopyAtT0(string path) =>
        new(_pair, RelativePath.Parse(path), RelativePath.Parse("orig.txt"), T0);

    private static FileSnapshot Snapshot(string path) =>
        new(RelativePath.Parse(path), EntryKind.File, 1, T0, "\"e\"", "hash");
}
