using FileFerry.Core.Domain;
using FileFerry.Core.Fakes;
using FileFerry.Core.Ports;
using FileFerry.Core.Sync;

namespace FileFerry.Core.Tests.Sync;

/// <summary>
/// The last-resort catch writes what it caught into the journal - and exception texts carry
/// URLs, some of which are credentials (the login poll puts its token in the query). The mask
/// the store already demands belongs on this road too: the detail is read on the log screen.
/// </summary>
[Trait("Category", "SyncScenario")]
public sealed class RedactedDiagnosticRunTests
{
    private readonly MutableClock _clock = new();
    private readonly StashPolicy _stash = new(new StashPolicyOptions());
    private readonly InMemorySyncStateRepository _state = new();
    private readonly FakeSyncScopeFactory _scopes = new();
    private readonly FolderPair _pair = new(Guid.NewGuid(), Guid.NewGuid(), "sync", "tree", "Masked");
    private readonly InMemoryFileSystem _local = new(new MutableClock());
    private readonly InMemoryRemoteStore _remote = new(new MutableClock());

    [Fact]
    public async Task LastResortCatch_MasksCredentialsInTheJournalDetail()
    {
        _scopes.Add(new SyncRunScope(
            _pair, _local, _remote,
            new ThrowingProbe(new InvalidOperationException(
                "GET https://example.com/index.php/login/v2/poll?token=SUPERSECRET with bearer AbC123def failed"))));

        var result = await Engine().RunAsync(_pair.Id, CancellationToken.None);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorKind.Unknown, result.Error.Kind);

        var log = (await _state.RecentRunsAsync(_pair.Id, 5, CancellationToken.None)).Single();
        var failed = log.Events.Single(static e => e.Kind == EventKind.RunFailed);
        var detail = failed.Args![SyncEventArgs.Detail];
        Assert.Contains("InvalidOperationException", detail); // the witness keeps its shape
        Assert.Contains("token=***", detail);
        Assert.DoesNotContain("SUPERSECRET", detail);
        Assert.DoesNotContain("AbC123def", detail);
    }

    private SyncRun Engine() =>
        new(
            _scopes,
            new SyncPlanner(new MergePlanner(new KeepBothStrategy(), _stash), _stash),
            _state,
            _stash,
            _clock);

    /// <summary>Probe that throws a raw exception: the last-resort catch is the seam under test.</summary>
    private sealed class ThrowingProbe(Exception exception) : IAvailabilityProbe
    {
        public Task<Result<ServerStatus, SyncError>> ProbeAsync(CancellationToken ct) =>
            throw exception;
    }
}
