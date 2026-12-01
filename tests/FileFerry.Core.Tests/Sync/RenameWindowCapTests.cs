using System.Text;
using FileFerry.Core.Domain;
using FileFerry.Core.Domain.Paths;
using FileFerry.Core.Fakes;
using FileFerry.Core.Ports;
using FileFerry.Core.Sync;

namespace FileFerry.Core.Tests.Sync;

/// <summary>
/// The rename-hatch passes pay server downloads to prove a rename happened - and a degenerate
/// tree of same-size files can make that bill the whole window: hundreds of full reads just to
/// discover nobody renamed anything. A missed rename costs later bandwidth; a storm costs the
/// run - so the rename pass carries a per-window ceiling and a per-run budget of remote hashes,
/// degrading to the honest add-plus-delete over the caps.
/// </summary>
[Trait("Category", "SyncScenario")]
public sealed class RenameWindowCapTests
{
    // the bounds the production pass must honor - named in the row's contract
    private const int MaxWindowRows = 50;
    private const int MaxRemoteHashesPerRun = 100;

    private readonly MutableClock _clock = new();
    private readonly StashPolicy _stash = new(new StashPolicyOptions());
    private readonly InMemorySyncStateRepository _state = new();
    private readonly FakeSyncScopeFactory _scopes = new();
    private readonly FixedProbe _probe = new();
    private readonly FolderPair _pair = new(Guid.NewGuid(), Guid.NewGuid(), "sync", "tree", "Sync");
    private readonly InMemoryFileSystem _local;
    private readonly InMemoryRemoteStore _remote;
    private readonly CountingRemoteStore _counting;

    public RenameWindowCapTests()
    {
        _local = new InMemoryFileSystem(_clock);
        _remote = new InMemoryRemoteStore(_clock);
        _counting = new CountingRemoteStore(_remote);
        _scopes.Add(new SyncRunScope(_pair, _local, _counting, _probe));
    }

    /// <summary>
    /// A window wider than the ceiling is a size coincidence, not a rename shape: the pass
    /// reads nothing from the server for it, and the fresh file travels as an ordinary add.
    /// </summary>
    [Fact]
    public async Task WindowWiderThanTheCeiling_IsNotHashedAndTheFilePlansAsAdd()
    {
        var baselineRows = new List<FileSnapshot>();
        for (var i = 0; i < MaxWindowRows + 20; i++)
        {
            var name = $"stale{i:D3}.bin";
            await SeedRemoteAsync(name, "XXXXXXXXXX");
            baselineRows.Add(new FileSnapshot(
                RelativePath.Parse(name), EntryKind.File, 10, ETag: await RemoteEtagAsync(name)));
        }

        await _state.ReplaceBaselineAsync(_pair.Id, baselineRows, CancellationToken.None);
        await SeedLocalAsync("fresh.bin", "YYYYYYYYYY"); // the only unproven device row of this size

        var result = await Engine().RunAsync(_pair.Id, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal(0, _counting.PlanningReads); // seventy downloads to prove nobody renamed anything: refused
        Assert.Contains("fresh.bin", await RemoteNamesAsync()); // the shape degraded to the honest add
    }

    /// <summary>
    /// Across several in-ceiling windows, one run still cannot download more files for rename
    /// detection than its budget allows.
    /// </summary>
    [Fact]
    public async Task SeveralWindows_NeverExceedTheRunsRemoteBudget()
    {
        var baselineRows = new List<FileSnapshot>();
        for (var sizeClass = 0; sizeClass < 3; sizeClass++)
        {
            var body = new string((char)('a' + sizeClass), 10 + sizeClass);
            for (var i = 0; i < 40; i++) // three windows of 40: each inside the ceiling, the sum over the budget
            {
                var name = $"c{sizeClass}-{i:D3}.bin";
                await SeedRemoteAsync(name, body);
                baselineRows.Add(new FileSnapshot(
                    RelativePath.Parse(name), EntryKind.File, body.Length, ETag: await RemoteEtagAsync(name)));
            }

            await SeedLocalAsync($"new{sizeClass}.bin", body.ToUpperInvariant());
        }

        await _state.ReplaceBaselineAsync(_pair.Id, baselineRows, CancellationToken.None);

        var result = await Engine().RunAsync(_pair.Id, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.True(
            _counting.PlanningReads <= MaxRemoteHashesPerRun,
            $"rename detection pulled {_counting.PlanningReads} files before the plan - the run budget is {MaxRemoteHashesPerRun}");
    }

    // ── mechanics ────────────────────────────────────────────────────────────────

    private SyncRun Engine() =>
        new(
            _scopes,
            new SyncPlanner(new MergePlanner(new KeepBothStrategy(), _stash), _stash),
            _state,
            _stash,
            _clock,
            handlers: null,
            observer: null,
            hasher: new Sha256HashProvider());

    private async Task SeedRemoteAsync(string name, string content) =>
        await _remote.SeedAsync(
            RemotePath.Parse("sync").Combine(name), new MemoryStream(Encoding.UTF8.GetBytes(content)), CancellationToken.None);

    private async Task SeedLocalAsync(string path, string content) =>
        await _local.WriteAsync(
            RelativePath.Parse(path), new MemoryStream(Encoding.UTF8.GetBytes(content)), CancellationToken.None);

    private async Task<string?> RemoteEtagAsync(string name) =>
        (await _remote.ListAsync(RemotePath.Parse("sync"), CancellationToken.None)).Value
            .FirstOrDefault(e => e.Path.Name == name)?.ETag;

    private async Task<IReadOnlyList<string>> RemoteNamesAsync() =>
        (await _remote.ListAsync(RemotePath.Parse("sync"), CancellationToken.None)).Value
            .Where(static e => e.Kind != EntryKind.Directory)
            .Select(static e => e.Path.Name).ToArray();

    /// <summary>
    /// Counts the downloads a run asks for before its first side effect - exactly the evidence
    /// hatch's bill. The application's own reads (stash buffering deletes) ride after the first
    /// write/delete and stay uncounted: they are the designed cost of keeping bytes, not the
    /// speculative cost of proving a rename.
    /// </summary>
    private sealed class CountingRemoteStore(IWritableRemoteStore inner) : IWritableRemoteStore
    {
        private int _planningReads;
        private int _sideEffects;

        /// <summary>
        /// Remote file reads issued before the first applied operation - the hatch's invoice.
        /// </summary>
        public int PlanningReads => Volatile.Read(ref _planningReads);

        public Task<Result<Stream, SyncError>> ReadAsync(RemotePath file, CancellationToken ct)
        {
            if (Volatile.Read(ref _sideEffects) == 0)
            {
                Interlocked.Increment(ref _planningReads);
            }

            return inner.ReadAsync(file, ct);
        }

        public Task<Result<RemoteEntry, SyncError>> WriteAsync(RemotePath file, Stream content, CancellationToken ct)
        {
            Volatile.Write(ref _sideEffects, 1);
            return inner.WriteAsync(file, content, ct);
        }

        public Task<Result<IReadOnlyList<RemoteEntry>, SyncError>> ListAsync(RemotePath folder, CancellationToken ct) =>
            inner.ListAsync(folder, ct);

        public Task<Result<RemoteEntry, SyncError>> CreateFolderAsync(RemotePath folder, CancellationToken ct)
        {
            Volatile.Write(ref _sideEffects, 1);
            return inner.CreateFolderAsync(folder, ct);
        }

        public Task<Result<Ok, SyncError>> MoveAsync(RemotePath from, RemotePath to, CancellationToken ct)
        {
            Volatile.Write(ref _sideEffects, 1);
            return inner.MoveAsync(from, to, ct);
        }

        public Task<Result<Ok, SyncError>> DeleteAsync(RemotePath path, CancellationToken ct)
        {
            Volatile.Write(ref _sideEffects, 1);
            return inner.DeleteAsync(path, ct);
        }
    }
}
