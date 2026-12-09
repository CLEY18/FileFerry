using System.Text;
using FileFerry.Core.Domain;
using FileFerry.Core.Domain.Paths;
using FileFerry.Core.Fakes;
using FileFerry.Core.Ports;
using FileFerry.Core.Sync;

namespace FileFerry.Core.Tests.Sync;

/// <summary>
/// Resume tolerates a failed remote scan - the scan only feeds the baseline's ETag backfill -
/// but tolerance is not silence: the journal must carry the witness that this resume ran
/// without fresh server evidence.
/// </summary>
[Trait("Category", "SyncScenario")]
public sealed class ResumeScanSkipRunTests
{
    private readonly MutableClock _clock = new();
    private readonly StashPolicy _stash = new(new StashPolicyOptions());
    private readonly InMemorySyncStateRepository _state = new();
    private readonly FakeSyncScopeFactory _scopes = new();
    private readonly FixedProbe _probe = new();
    private readonly FolderPair _pair = new(Guid.NewGuid(), Guid.NewGuid(), "sync", "tree", "Sync");
    private readonly InMemoryFileSystem _local = new(new MutableClock());
    private readonly InMemoryRemoteStore _remote = new(new MutableClock());


    [Fact]
    public async Task Resume_RemoteScanFails_RunCompletes_AndJournalCarriesTheSkipWitness()
    {
        await SeedLocalAsync("a.txt", "A");
        var op = new SyncOperation(
            OperationKind.UploadToRemote, RelativePath.Parse("a.txt"), null,
            new FileSnapshot(RelativePath.Parse("a.txt"), EntryKind.File, 1));
        await _state.AppendJournalAsync(
            _pair.Id, new JournalEntry(1, op, JournalState.Planned, _clock.UtcNow), CancellationToken.None);

        _scopes.Add(new SyncRunScope(_pair, _local, new ScanFailingRemote(_remote), _probe));

        var result = await Engine().RunAsync(_pair.Id, CancellationToken.None);

        Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Message : "completed");
        var log = (await _state.RecentRunsAsync(_pair.Id, 5, CancellationToken.None)).Single();
        Assert.Contains(log.Events, static e => e.Kind == EventKind.RemoteScanSkipped);
        Assert.DoesNotContain(log.Events, static e => e.Kind == EventKind.RunFailed);
    }

    private SyncRun Engine() =>
        new(
            _scopes,
            new SyncPlanner(new MergePlanner(new KeepBothStrategy(), _stash), _stash),
            _state,
            _stash,
            _clock);

    private async Task SeedLocalAsync(string name, string content)
    {
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(content));
        Assert.True((await _local.WriteAsync(RelativePath.Parse(name), stream, CancellationToken.None)).IsSuccess);
    }

    /// <summary>
    /// Store whose PROPFIND-style listings fail: every scan attempt dies, ordinary mutations pass.
    /// </summary>
    private sealed class ScanFailingRemote(InMemoryRemoteStore inner) : IWritableRemoteStore
    {
        public Task<Result<IReadOnlyList<RemoteEntry>, SyncError>> ListAsync(RemotePath folder, CancellationToken ct) =>
            Task.FromResult(Result<IReadOnlyList<RemoteEntry>, SyncError>.Failure(
                SyncError.Of(ErrorKind.Network, "the listing broke for the test")));

        public Task<Result<Stream, SyncError>> ReadAsync(RemotePath file, CancellationToken ct) => inner.ReadAsync(file, ct);

        public Task<Result<RemoteEntry, SyncError>> WriteAsync(RemotePath file, Stream content, CancellationToken ct) =>
            inner.WriteAsync(file, content, ct);

        public Task<Result<RemoteEntry, SyncError>> CreateFolderAsync(RemotePath folder, CancellationToken ct) =>
            inner.CreateFolderAsync(folder, ct);

        public Task<Result<Ok, SyncError>> MoveAsync(RemotePath from, RemotePath to, CancellationToken ct) =>
            inner.MoveAsync(from, to, ct);

        public Task<Result<Ok, SyncError>> DeleteAsync(RemotePath path, CancellationToken ct) => inner.DeleteAsync(path, ct);
    }
}
