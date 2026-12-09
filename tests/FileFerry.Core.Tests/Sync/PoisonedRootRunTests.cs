using FileFerry.Core.Domain;
using FileFerry.Core.Fakes;
using FileFerry.Core.Ports;
using FileFerry.Core.Sync;

namespace FileFerry.Core.Tests.Sync;

/// <summary>
/// A pair row whose remote root is not a usable path is a configuration failure: an honest
/// Config error with its stage in the journal - never a FormatException escaping through the
/// run's last-resort catch as Unknown.
/// </summary>
[Trait("Category", "SyncScenario")]
public sealed class PoisonedRootRunTests
{
    private readonly MutableClock _clock = new();
    private readonly StashPolicy _stash = new(new StashPolicyOptions());
    private readonly InMemorySyncStateRepository _state = new();
    private readonly FakeSyncScopeFactory _scopes = new();
    private readonly FixedProbe _probe = new();

    [Fact]
    public async Task Run_RemoteRootIsGarbage_FailsAsConfig_AndNamesTheStage()
    {
        var poison = new FolderPair(Guid.NewGuid(), Guid.NewGuid(), "bad\u0001root", "tree", "Poisoned");
        _scopes.Add(new SyncRunScope(poison, new InMemoryFileSystem(_clock), new InMemoryRemoteStore(_clock), _probe));

        var result = await Engine().RunAsync(poison.Id, CancellationToken.None);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorKind.Config, result.Error.Kind);
        var log = (await _state.RecentRunsAsync(poison.Id, 5, CancellationToken.None)).Single();
        Assert.Contains(log.Events, static e =>
            e.Kind == EventKind.RunFailed && e.Args is not null && e.Args["label"] == EventPhrases.FailConfig);
    }

    private SyncRun Engine() =>
        new(
            _scopes,
            new SyncPlanner(new MergePlanner(new KeepBothStrategy(), _stash), _stash),
            _state,
            _stash,
            _clock);
}
