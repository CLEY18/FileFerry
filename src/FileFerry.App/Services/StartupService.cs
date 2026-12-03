using FileFerry.App.Navigation;
using FileFerry.Core.Ports;

namespace FileFerry.App.Services;

/// <summary>
/// The boot pass, once per process: DB schema, buffer-debt sweep, folder-grant reconciliation,
/// and the welcome screen when there is no account at all. An unexpected DB failure is not
/// swallowed: a silently "broken" start is worse than a visible one. The pass is shared with
/// the pair-list gate - both race on launch, the screen opens once.
/// </summary>
public sealed class StartupService(
    DatabaseInitializer database,
    IOrphanedCopySweeper sweeper,
    IFolderPairRepository pairs,
    IStashRepository stash,
    IFolderGrants grants,
    IAccountRepository accounts,
    WelcomeGate welcomeGate,
    INavigationService navigation)
{
    /// <summary>
    /// Run the boot pass. Shell.Loaded can fire again on activity recreation, so the caller
    /// guarantees one call per process (App keeps the one-shot flag) - the sweep and the grant
    /// reconciliation are not idempotent against a wizard mid-pick.
    /// </summary>
    public async Task RunAsync()
    {
        await database.EnsureReadyAsync();
        // deleted pairs keep their buffer copies only until the TTL ends - the run purge cannot
        // see them (their pair is gone), so the moment the schema is ready is their collection day
        await sweeper.SweepAsync(CancellationToken.None);
        // a persisted folder grant outlives both the pair and the process: access that neither
        // a live pair nor a still-owed buffer copy vouches for is a folder nobody picked,
        // and this boot is its collection day (the sweep first: a just-fulfilled copy frees
        // its tree here, an unripe one keeps it claimed until its TTL ends). A second pass would
        // also revoke a grant the wizard has just picked but not yet saved into a pair.
        var claimed = (await pairs.ListAsync(CancellationToken.None))
            .Select(static p => p.LocalTreeKey)
            .Concat((await stash.ListOrphansAsync(CancellationToken.None)).Select(static e => e.TreeKey))
            .ToHashSet(StringComparer.Ordinal);
        grants.ReleaseUnclaimed(claimed);
        var knownAccounts = await accounts.ListAsync(CancellationToken.None);
        if (knownAccounts.Count == 0 && welcomeGate.TryOpen())
        {
            await navigation.GoAsync(AppShell.WelcomeRoute, CancellationToken.None);
        }
    }
}
