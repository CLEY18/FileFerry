using FileFerry.Core.Domain;

namespace FileFerry.Core.Sync;

/// <summary>
/// Journal event → phrase key + arguments for rendering in the App (AppStrings).
/// Core knows no current-language text — only intent; the App resolves the resx string by key,
/// so the journal repaints together with the interface. <see cref="EventKind.FreeText"/>
/// renders its <c>detail</c> as-is; an unknown (future) kind renders as the visible key name
/// instead of panicking. The <c>Event*</c> keys here must exist in every locale of AppStrings —
/// covered by a test.
/// </summary>
public static class EventPhrases
{
    /// <summary>
    /// Failure-stage keys for the <c>label</c> argument (part of the "EventFail{label}" phrase key).
    /// </summary>
    public const string FailScope = "Scope",
                       FailProbe = "Probe",
                       FailMaintenance = "Maintenance",
                       FailLocalScan = "LocalScan",
                       FailRemoteScan = "RemoteScan",
                       FailPlanner = "Planner",
                       FailPipeline = "Pipeline",
                       FailConfig = "Config";

    /// <summary>
    /// Known failure stages (for key generation and resx-coverage checks).
    /// </summary>
    public static IReadOnlyList<string> FailLabels { get; } =
        [FailScope, FailProbe, FailMaintenance, FailLocalScan, FailRemoteScan, FailPlanner, FailPipeline, FailConfig];

    /// <summary>
    /// A stage collapsed: phrase key from the <c>label</c> (unknown → generic EventRunFailed).
    /// </summary>
    public static string FailPhrase(string label) =>
        FailLabels.Contains(label) ? "EventFail" + label : "EventRunFailed";

    /// <summary>
    /// Conflict kinds carried by the <c>conflict</c> argument (part of the
    /// "EventConflict{kind}" phrase key; for key generation and resx-coverage checks).
    /// </summary>
    public static IReadOnlyList<string> ConflictKinds { get; } =
        [nameof(ConflictKind.BothModified), nameof(ConflictKind.DeleteVersusModify), nameof(ConflictKind.CaseCollision)];

    /// <summary>
    /// The conflict's phrase key from the <c>conflict</c> argument: a kind says its own
    /// sentence (one claim about "both versions" would lie for the others); an unknown or
    /// absent kind answers neutral — visible, never false.
    /// </summary>
    public static string ConflictPhrase(string kind) =>
        kind.Length > 0 && ConflictKinds.Contains(kind) ? "EventConflict" + kind : "EventConflictDetected";

    /// <summary>
    /// The phrase resource key and <c>string.Format</c> arguments for an event.
    /// </summary>
    public static (string Key, object?[] Args) Phrase(this SyncEvent e) => e.Kind switch
    {
        EventKind.RunStarted => ("EventRunStarted", []),
        EventKind.RunCancelled => ("EventRunCancelled", []),
        EventKind.ResumeStopped => ("EventResumeStopped", [Count(e)]),
        EventKind.ConflictDetected => (ConflictPhrase(Arg(e, SyncEventArgs.Conflict)), []),
        EventKind.NameFormCollision => ("EventNameFormCollision", []),
        EventKind.PlanSummary => ("EventPlanSummary", [Count(e)]),
        EventKind.AppliedBaseline => ("EventAppliedBaseline", [Count(e)]),
        EventKind.RunStopped => ("EventRunStopped", [Arg(e, SyncEventArgs.Detail)]),
        EventKind.RunFailed => (FailPhrase(Arg(e, SyncEventArgs.Label)), [Arg(e, SyncEventArgs.Detail)]),
        EventKind.StashPurged => ("EventStashPurged", [Count(e)]),
        EventKind.RemoteScanSkipped => ("EventRemoteScanSkipped", []),
        EventKind.ConflictResolved => (ResolvePhrase(Arg(e, SyncEventArgs.Side), Arg(e, SyncEventArgs.Action)), []),
        // free text — its detail is the phrase; an unknown (future) kind — the visible key name
        EventKind.FreeText => ("EventRaw", [Arg(e, SyncEventArgs.Detail)]),
        _ => ("Event" + e.Kind, [Arg(e, SyncEventArgs.Detail)]),
    };

    /// <summary>
    /// Resolution phrases: the folder-action phrases first, then the kept side of a file
    /// resolution (an unknown side → the neutral "resolved" phrase).
    /// </summary>
    public static string ResolvePhrase(string side, string action = "") => action switch
    {
        SyncEventArgs.Rename => side == SyncEventArgs.Local ? "EventResolvedFolderRenamedLocal" : "EventResolvedFolderRenamedServer",
        SyncEventArgs.Delete => side == SyncEventArgs.Local ? "EventResolvedFolderDeletedLocal" : "EventResolvedFolderDeletedServer",
        _ => side switch
        {
            SyncEventArgs.Local => "EventResolvedLocal",
            SyncEventArgs.Server => "EventResolvedServer",
            _ => "EventConflictResolved",
        },
    };

    private static string Arg(SyncEvent e, string name) =>
        e.Args is not null && e.Args.TryGetValue(name, out var raw) ? raw : string.Empty;

    private static object Count(SyncEvent e) =>
        int.TryParse(Arg(e, SyncEventArgs.Count), out var n) ? n : 0;
}
