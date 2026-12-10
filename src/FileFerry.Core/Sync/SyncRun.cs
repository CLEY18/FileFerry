using FileFerry.Core.Domain;
using FileFerry.Core.Domain.Paths;
using FileFerry.Core.Ports;
using FileFerry.Core.Sync.Execution;

namespace FileFerry.Core.Sync;

/// <summary>
/// Summary of one run for the caller (Worker/UI): what happened, how many operations, why it stopped.
/// </summary>
/// <param name="RunId">Run identifier (log-table key).</param>
/// <param name="Outcome">How the run ended: Success, Partial, Failed or Cancelled.</param>
/// <param name="Planned">How many operations were in the plan/journal.</param>
/// <param name="Applied">How many were carried to Applied.</param>
/// <param name="Conflicts">How many conflict annotations the planner produced.</param>
/// <param name="Error">The expected failure that stopped the run; <see langword="null"/> on success.</param>
public sealed record SyncRunReport(
    Guid RunId,
    SyncRunOutcome Outcome,
    int Planned,
    int Applied,
    int Conflicts,
    SyncError? Error);

/// <summary>
/// Orchestrator of pipeline for one pair: probe → scan → plan → execute → baseline projection → run-log.
/// Invariants: keyed lock (one pair — one active run; a second trigger is refused without a
/// queue); the baseline moves only by actually applied operations, as one replacement (even when the
/// run is stopped by a step failure); a cancelled/crashed journal takes priority over planning
/// (resume), and a journal with a step failure goes to quarantine — the next run plans from state.
/// Cancellation stops the run between steps; the journal stays.
/// </summary>
public sealed class SyncRun
{
    private readonly ISyncScopeFactory _scopes;
    private readonly SyncPlanner _planner;
    private readonly ISyncStateRepository _state;
    private readonly BaselineUpdater _baseline;
    private readonly IClock _clock;
    private readonly IStashPolicy _stash;
    private readonly IEnumerable<IOperationHandler>? _handlers;
    private readonly ISyncRunObserver? _observer;
    private readonly IHashProvider? _hasher;
    private readonly IStashRepository? _stashIndex;
    private readonly PairLockRegistry _locks;

    /// <summary>
    /// Assemble the orchestrator from pipeline dependencies (a DI singleton for the app).
    /// </summary>
    /// <param name="scopes">Pair-scope factory (adapters live outside — Core stays pure).</param>
    /// <param name="planner">Pure facade: scan results → plan.</param>
    /// <param name="state">State repository: journal, baseline, run logs.</param>
    /// <param name="stash">Stash policy — the executor's guard and scan filtering.</param>
    /// <param name="clock">Time source (determinism, invariant).</param>
    /// <param name="handlers">Executor handler registry; <see langword="null"/> — the built-in set.</param>
    /// <param name="observer">Run progress for Worker→UI; <see langword="null"/> — no events.</param>
    /// <param name="hasher">Hash evidence for the weak-collision hatch; <see langword="null"/> — the planner
    /// conservatively conflicts everything not proven by ETag.</param>
    /// <param name="stashIndex">Copy-buffer index for the TTL-purge; <see langword="null"/> disables the
    /// purge (tests only; production DI must pass it — otherwise the trash-buffer promise isn't kept).</param>
    /// <param name="locks">The keyed one-run gate; <see langword="null"/> — a private registry (tests).
    /// Production shares one instance: the buffer restore holds the same gate while it writes,
    /// so "one pair, one active run" guards that write against a run exactly like a second trigger.</param>
    public SyncRun(
        ISyncScopeFactory scopes,
        SyncPlanner planner,
        ISyncStateRepository state,
        IStashPolicy stash,
        IClock clock,
        IEnumerable<IOperationHandler>? handlers = null,
        ISyncRunObserver? observer = null,
        IHashProvider? hasher = null,
        IStashRepository? stashIndex = null,
        PairLockRegistry? locks = null)
    {
        _scopes = scopes;
        _planner = planner;
        _state = state;
        _stash = stash;
        _clock = clock;
        _handlers = handlers;
        _observer = observer;
        _hasher = hasher;
        _stashIndex = stashIndex;
        _locks = locks ?? new PairLockRegistry();
        _baseline = new BaselineUpdater(state, stash);
    }

    /// <summary>
    /// One full pair run. No free lock → immediate <see cref="ErrorKind.Conflict"/> refusal:
    /// a repeat trigger during an active run is redundant (WorkManager unique-REPLACE does the same).
    /// </summary>
    /// <param name="pairId">The pair to run — also the key of the one-active-run lock.</param>
    /// <param name="ct">Run cancellation (the journal stays for resume).</param>
    /// <param name="ignorePaused">"Run now" from the UI: ignores the pair's paused flag.</param>
    public async Task<Result<SyncRunReport, SyncError>> RunAsync(
        Guid pairId, CancellationToken ct, bool ignorePaused = false)
    {
        var gate = _locks.TryAcquire(pairId, ct);
        if (gate is null)
        {
            return Result<SyncRunReport, SyncError>.Failure(SyncError.Of(
                ErrorKind.Busy,
                "The pair already has an active run — one pair, one run — so the trigger was ignored."));
        }

        using (gate)
        {
            return await RunGuardedAsync(pairId, ct, ignorePaused).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Run body under the lock: timing, events, cancellation, final run-log.
    /// </summary>
    private async Task<Result<SyncRunReport, SyncError>> RunGuardedAsync(
        Guid pairId, CancellationToken ct, bool ignorePaused)
    {
        var runId = Guid.NewGuid();
        var startedAt = _clock.UtcNow;
        var events = new List<SyncEvent> { MakeEvent(EventKind.RunStarted) };

        try
        {
            return await RunPipelineAsync(runId, pairId, startedAt, events, ct, ignorePaused)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Cancellation is a working situation (the Worker stopped the run): unfinished steps are already in the journal.
            events.Add(MakeEvent(EventKind.RunCancelled, SyncEventOutcome.Warning));
            await SaveRunAsync(runId, pairId, startedAt, SyncRunOutcome.Cancelled, events).ConfigureAwait(false);
            return Result<SyncRunReport, SyncError>.Success(
                new SyncRunReport(runId, SyncRunOutcome.Cancelled, 0, 0, 0, null));
        }
        catch (Exception ex)
        {
            // Last resort: the pipeline contract is Result + cancellation, so an exception here is a
            // bug (a rotten stored row, a provider error nobody mapped). The process must survive it
            // and the journal must say what happened — a silent death would leave the user without a
            // trace and WorkManager without a verdict.
            return await FailAsync(runId, pairId, startedAt,
                SyncError.Of(ErrorKind.Unknown, DiagnosticRedactor.Redact($"{ex.GetType().Name}: {ex.Message}"), ex),
                EventPhrases.FailPipeline, events).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The pipeline sequentially: every stage failure is an expected Result + a run-log with the event.
    /// </summary>
    private async Task<Result<SyncRunReport, SyncError>> RunPipelineAsync(
        Guid runId, Guid pairId, DateTimeOffset startedAt, List<SyncEvent> events,
        CancellationToken ct, bool ignorePaused)
    {
        var scopeResult = await _scopes.OpenAsync(pairId, ct).ConfigureAwait(false);
        if (scopeResult.IsFailure)
        {
            return await FailAsync(runId, pairId, startedAt, scopeResult.Error,
                EventPhrases.FailScope, events).ConfigureAwait(false);
        }

        var scope = scopeResult.Value;
        if (scope.Pair.Paused && !ignorePaused)
        {
            return Result<SyncRunReport, SyncError>.Failure(SyncError.Of(
                ErrorKind.Conflict, $"The pair '{scope.Pair.DisplayName}' is paused — the run was not started."));
        }

        if (!RemotePath.TryParse(scope.Pair.RemoteRootPath, out var root) || root is null)
        {
            return await FailAsync(runId, pairId, startedAt,
                SyncError.Of(ErrorKind.Config, $"The pair '{scope.Pair.DisplayName}' carries a remote root that is not a path."),
                EventPhrases.FailConfig, events).ConfigureAwait(false);
        }

        // Gatekeeper status.php — a cheaper signal than a scan storm of requests to a dead server.
        var status = await scope.Probe.ProbeAsync(ct).ConfigureAwait(false);
        if (status.IsFailure)
        {
            return await FailAsync(runId, pairId, startedAt, status.Error,
                EventPhrases.FailProbe, events).ConfigureAwait(false);
        }

        if (status.Value.MaintenanceMode)
        {
            // diagnostic only — the EventFailMaintenance phrase carries the localized label
            var maintenance = SyncError.Of(ErrorKind.ServerGone, "status.php reported maintenance=true.");
            return await FailAsync(runId, pairId, startedAt, maintenance,
                EventPhrases.FailMaintenance, events).ConfigureAwait(false);
        }

        var context = new SyncRunContext(
            scope.Pair, _clock.UtcNow,
            new Dictionary<RelativePath, FileSnapshot>(),
            new Dictionary<RelativePath, FileSnapshot>(),
            new Dictionary<RelativePath, FileSnapshot>());
        var executor = new OperationExecutor(
            scope.Local, scope.Remote, _state, _stash, _handlers,
            _observer is null ? null : pid => _observer.OnStepApplied(pid));

        var journal = await _state.LoadJournalAsync(pairId, ct).ConfigureAwait(false);
        int planned;
        int conflicts;
        IReadOnlyList<FileSnapshot>? remoteScanned = null;
        IReadOnlyList<FileSnapshot>? localScanned = null;
        ExecutionReport report;

        if (journal.Count > 0)
        {
            // an interrupted run has priority — finish the journal first, plan afterwards.
            planned = journal.Count;
            conflicts = 0;
            _observer?.OnPlanned(pairId, planned); // resume: the full count is known before the first tick
            events.Add(MakeEvent(
                EventKind.ResumeStopped, SyncEventOutcome.Warning, count: journal.Count));

            // Resume also scans remote (without a local scan or planning) — for the ETag backfill
            // the baseline: JournalEntry.After + the fresh scan seed the complete baseline.
            var resumeScan = await RemoteScanner
                .ScanAsync(scope.Remote, root,
                    await _state.LoadBaselineAsync(pairId, ct).ConfigureAwait(false), ct)
                .ConfigureAwait(false);
            remoteScanned = resumeScan.IsSuccess ? resumeScan.Value : null; // a scan failure doesn't block the resume
            if (resumeScan.IsFailure)
            {
                events.Add(MakeEvent(EventKind.RemoteScanSkipped, SyncEventOutcome.Warning));
            }

            report = await executor.ResumeAsync(context, ct).ConfigureAwait(false);
        }
        else
        {
            var baseline = await _state.LoadBaselineAsync(pairId, ct).ConfigureAwait(false);
            var localScan = await scope.Local.SnapshotAsync(ct).ConfigureAwait(false);
            if (localScan.IsFailure)
            {
                return await FailAsync(runId, pairId, startedAt, localScan.Error,
                    EventPhrases.FailLocalScan, events).ConfigureAwait(false);
            }

            // The baseline loaded earlier: its collection ETags feed subtree pruning.
            var remoteScan = await RemoteScanner
                .ScanAsync(scope.Remote, root, baseline, ct)
                .ConfigureAwait(false);
            if (remoteScan.IsFailure)
            {
                return await FailAsync(runId, pairId, startedAt, remoteScan.Error,
                    EventPhrases.FailRemoteScan, events).ConfigureAwait(false);
            }

            var localEvidence = localScan.Value;
            var remoteEvidence = remoteScan.Value;
            if (_hasher is { } hasher)
            {
                // Before planning, backfill hash evidence wherever "the same?" hangs on bare size
                // or a rename shape waits to be proven — the patched baseline feeds the planner too.
                (localEvidence, remoteEvidence, baseline) = await EvidenceHatch.HatchAsync(
                    scope.Local, scope.Remote, hasher, localEvidence, remoteEvidence, baseline,
                    root, ct).ConfigureAwait(false);
            }

            remoteScanned = remoteEvidence;
            localScanned = localEvidence;

            var plan = _planner.Plan(
                scope.Pair,
                Result<IReadOnlyList<FileSnapshot>, SyncError>.Success(localEvidence),
                Result<IReadOnlyList<FileSnapshot>, SyncError>.Success(remoteEvidence),
                baseline,
                _clock.UtcNow);
            if (plan.IsFailure)
            {
                return await FailAsync(runId, pairId, startedAt, plan.Error,
                    EventPhrases.FailPlanner, events).ConfigureAwait(false);
            }

            planned = plan.Value.Operations.Count;
            conflicts = plan.Value.Conflicts.Count;

            _observer?.OnPlanned(pairId, planned); // "N of M": the total is known before the first applied step
            foreach (var conflict in plan.Value.Conflicts)
            {
                events.Add(MakeEvent(
                    EventKind.ConflictDetected, SyncEventOutcome.Warning, conflict.Path,
                    conflict: conflict.Kind.ToString(),
                    folder: conflict.Folder ? SyncEventArgs.FolderMarker : null));
            }

            // a name the scan carried in several Unicode spellings: one keeps the slot (deterministic
            // fold), the journal names it — the user cleans the duplicate on the server, the app cannot
            foreach (var collision in plan.Value.NameCollisions)
            {
                events.Add(MakeEvent(EventKind.NameFormCollision, SyncEventOutcome.Warning, collision));
            }

            events.Add(MakeEvent(EventKind.PlanSummary, count: planned));
            report = await executor.ExecuteAsync(context, plan.Value.Operations, ct).ConfigureAwait(false);
        }

        // The whole set of applied operations is projected into the baseline by one
        // replacement; fresh scan evidence heals rows the operations didn't touch.
        // This also happens on a step failure (journal quarantined): "applied" ≠ "run
        // completed", and without this the applied state would become a "ghost" and churn the next plan.
        // The projection runs on its own token like the run-log: a cancellation arriving right here
        // (the quarantine has already wiped the resume evidence) must not leave applied operations
        // unprojected — the storage write is short and must complete for the next plan to be honest.
        await _baseline
            .ApplyAsync(pairId, report.Applied, remoteScanned, localScanned, CancellationToken.None)
            .ConfigureAwait(false);

        // TTL-purge of the buffer — after the applied set and the baseline, at the end of the run; best-effort:
        // a provider failure leaves the row for the next pass, cancellation stops only the purge itself.
        // "Only" is the contract, not a wish: an OCE arriving in the tail must not reach the run's outer
        // catch and zero the report — the sync work here is already applied and projected; skipped
        // housekeeping is not a cancelled run.
        try
        {
            if (_stashIndex is { } stashIndex)
            {
                var purged = await StashPurger
                    .PurgeExpiredAsync(pairId, scope.Local, stashIndex, _stash, _clock, ct)
                    .ConfigureAwait(false);
                if (purged > 0)
                {
                    events.Add(MakeEvent(EventKind.StashPurged, count: purged));
                }
            }

            // Fragments of interrupted writes — ".tmp-<id>" litter our own write path left when a
            // process died mid-download. The planner already refuses to see them (nothing uploads
            // upward); this pass clears them off the disk so the litter cannot pile up in silence.
            // A run resumed from the journal scanned nothing — it sweeps nothing; the fragments wait
            // for a run with a fresh scan.
            if (localScanned is { } sweepEvidence)
            {
                await LocalTempSweeper.SweepAsync(scope.Local, _stash, sweepEvidence, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // the tail was cut between fragments or entries; the computed report stands as it is
        }
        catch (Exception ex)
        {
            // the other half of the promise above: an OCE is not the only thing the tail can do
            // to itself, and a fallen sweep or purge is no reason to zero an applied-and-projected
            // run — the report stands, the journal names what fell by its type
            events.Add(MakeEvent(EventKind.HousekeepingSkipped, SyncEventOutcome.Warning, detail: ex.GetType().Name));
        }

        var outcome = report.Completed
            ? SyncRunOutcome.Success
            : report.Applied.Count > 0 ? SyncRunOutcome.Partial : SyncRunOutcome.Failed;

        events.Add(report.Completed
            ? MakeEvent(EventKind.AppliedBaseline, SyncEventOutcome.Success, count: report.Applied.Count)
            : MakeEvent(EventKind.RunStopped, SyncEventOutcome.Error, detail: report.Error?.Message));

        await SaveRunAsync(runId, pairId, startedAt, outcome, events).ConfigureAwait(false);
        return Result<SyncRunReport, SyncError>.Success(
            new SyncRunReport(runId, outcome, planned, report.Applied.Count, conflicts, report.Error));
    }

    /// <summary>
    /// A keep-side resolution as a short run under the same pair lock: scan → resolution plan →
    /// journaled execution → baseline projection. Explicit user intent, so the paused flag does not
    /// block it; a busy pair is refused like a second trigger, and a cut resolution leaves its
    /// journal for the next run's resume — same recovery contract as a plain run.
    /// </summary>
    /// <param name="pairId">The pair whose conflict is being resolved.</param>
    /// <param name="path">The conflicted file (pair coordinates).</param>
    /// <param name="side">Which version the user chose to keep.</param>
    /// <param name="ct">Cancellation; the journal stays for resume.</param>
    public Task<Result<SyncRunReport, SyncError>> ResolveConflictAsync(
        Guid pairId, RelativePath path, KeepSide side, CancellationToken ct) =>
        RunWithGateAsync(pairId, path, side, null, ct);

    /// <summary>
    /// One folder-conflict action from the conflicts screen (rename or delete, either side) —
    /// the same gates as the keep-side resolution: the pair lock, the probe, fresh scans.
    /// </summary>
    /// <param name="pairId">The pair carrying the conflict.</param>
    /// <param name="path">The conflicting path as the note carries it.</param>
    /// <param name="action">Rename or delete, on the server or on the device.</param>
    /// <param name="ct">Cancels between steps; applied steps stay journaled.</param>
    public Task<Result<SyncRunReport, SyncError>> ResolveConflictAsync(
        Guid pairId, RelativePath path, FolderAction action, CancellationToken ct) =>
        RunWithGateAsync(pairId, path, null, action, ct);

    /// <summary>
    /// The resolution doors' shared body: acquire the pair gate or refuse with the one-pair-one-run
    /// sentence; under the gate, run the pipeline with the plain run's recovery contract — a cut
    /// journals its applied evidence for the next run's resume, and an escaping bug lands in the
    /// run-log as a failure, never in the process (the screens call these through async-void
    /// commands). Exactly one of <paramref name="side"/> and <paramref name="folder"/> is set.
    /// </summary>
    private async Task<Result<SyncRunReport, SyncError>> RunWithGateAsync(
        Guid pairId, RelativePath path, KeepSide? side, FolderAction? folder, CancellationToken ct)
    {
        var gate = _locks.TryAcquire(pairId, ct);
        if (gate is null)
        {
            return Result<SyncRunReport, SyncError>.Failure(SyncError.Of(
                ErrorKind.Busy,
                "The pair already has an active run — one pair, one run — so the resolution was refused."));
        }

        using (gate)
        {
            var runId = Guid.NewGuid();
            var startedAt = _clock.UtcNow;
            var events = new List<SyncEvent>();
            try
            {
                return await ResolvePipelineAsync(runId, pairId, path, side, folder, startedAt, events, ct)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // cut between steps: applied evidence is journaled, the next run resumes the rest.
                events.Add(MakeEvent(EventKind.RunCancelled, SyncEventOutcome.Warning));
                await SaveRunAsync(runId, pairId, startedAt, SyncRunOutcome.Cancelled, events).ConfigureAwait(false);
                return Result<SyncRunReport, SyncError>.Success(
                    new SyncRunReport(runId, SyncRunOutcome.Cancelled, 0, 0, 0, null));
            }
            catch (Exception ex)
            {
                // the same last resort as the plain run: the resolution contract is Result plus
                // cancellation, everything else is a bug the run-log records as a failure
                return await FailAsync(runId, pairId, startedAt,
                    SyncError.Of(ErrorKind.Unknown, DiagnosticRedactor.Redact($"{ex.GetType().Name}: {ex.Message}"), ex),
                    EventPhrases.FailPipeline, events).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Resolution pipeline: the same gates as a plain run (scope, probe, scans), then the
    /// resolver's plan instead of diff-planning; the baseline projection and the run-log follow the identical rule.
    /// Exactly one of <paramref name="side"/> (a keep-side file resolution) and
    /// <paramref name="folder"/> (a folder-conflict action) is set.
    /// </summary>
    private async Task<Result<SyncRunReport, SyncError>> ResolvePipelineAsync(
        Guid runId, Guid pairId, RelativePath path, KeepSide? side, FolderAction? folder,
        DateTimeOffset startedAt, List<SyncEvent> events, CancellationToken ct)
    {
        var scopeResult = await _scopes.OpenAsync(pairId, ct).ConfigureAwait(false);
        if (scopeResult.IsFailure)
        {
            return await FailAsync(runId, pairId, startedAt, scopeResult.Error,
                EventPhrases.FailScope, events).ConfigureAwait(false);
        }

        var scope = scopeResult.Value;

        if (!RemotePath.TryParse(scope.Pair.RemoteRootPath, out var root) || root is null)
        {
            return await FailAsync(runId, pairId, startedAt,
                SyncError.Of(ErrorKind.Config, $"The pair '{scope.Pair.DisplayName}' carries a remote root that is not a path."),
                EventPhrases.FailConfig, events).ConfigureAwait(false);
        }

        // a resolution needs both sides live: it rewrites the record exactly where it disagrees
        var status = await scope.Probe.ProbeAsync(ct).ConfigureAwait(false);
        if (status.IsFailure)
        {
            return await FailAsync(runId, pairId, startedAt, status.Error,
                EventPhrases.FailProbe, events).ConfigureAwait(false);
        }

        if (status.Value.MaintenanceMode)
        {
            // the plain run's gate belongs to this door too: resolution rewrites both sides of
            // the record step by step, and a maintenance server that answers but serves nothing
            // would leave the record half-resolved mid-window - refused before any write, same
            // kind and phrase as the plain run's refusal
            var maintenance = SyncError.Of(ErrorKind.ServerGone, "status.php reported maintenance=true.");
            return await FailAsync(runId, pairId, startedAt, maintenance,
                EventPhrases.FailMaintenance, events).ConfigureAwait(false);
        }

        var baseline = await _state.LoadBaselineAsync(pairId, ct).ConfigureAwait(false);
        var localScan = await scope.Local.SnapshotAsync(ct).ConfigureAwait(false);
        if (localScan.IsFailure)
        {
            return await FailAsync(runId, pairId, startedAt, localScan.Error,
                EventPhrases.FailLocalScan, events).ConfigureAwait(false);
        }

        var remoteScan = await RemoteScanner
            .ScanAsync(scope.Remote, root, baseline, ct)
            .ConfigureAwait(false);
        if (remoteScan.IsFailure)
        {
            return await FailAsync(runId, pairId, startedAt, remoteScan.Error,
                EventPhrases.FailRemoteScan, events).ConfigureAwait(false);
        }

        // the same tolerant fold as the planner: a colliding name in the scan must not kill
        // a resolution of a different path (the dictionary would throw before the resolver starts)
        var localByKey = SnapshotIndex.From(localScan.Value);
        var remoteByKey = SnapshotIndex.From(remoteScan.Value);
        IReadOnlyList<SyncOperation> operations;
        if (folder is { } folderAction)
        {
            var folderPlan = ConflictResolver.BuildFolder(
                path, folderAction, localByKey, remoteByKey, _stash, _clock.UtcNow);
            if (folderPlan.IsFailure)
            {
                return await FailAsync(runId, pairId, startedAt, folderPlan.Error,
                    EventPhrases.FailPlanner, events).ConfigureAwait(false);
            }

            operations = folderPlan.Value.Operations;
        }
        else
        {
            var plan = ConflictResolver.Build(
                path, side!.Value, localByKey, remoteByKey, _stash, _clock.UtcNow);
            if (plan.IsFailure)
            {
                return await FailAsync(runId, pairId, startedAt, plan.Error,
                    EventPhrases.FailPlanner, events).ConfigureAwait(false);
            }

            operations = plan.Value.Operations;
        }

        var context = new SyncRunContext(
            scope.Pair, _clock.UtcNow,
            new Dictionary<RelativePath, FileSnapshot>(),
            new Dictionary<RelativePath, FileSnapshot>(),
            new Dictionary<RelativePath, FileSnapshot>());
        var executor = new OperationExecutor(
            scope.Local, scope.Remote, _state, _stash, _handlers,
            _observer is null ? null : pid => _observer.OnStepApplied(pid));

        events.Add(MakeEvent(EventKind.PlanSummary, count: operations.Count));
        _observer?.OnPlanned(pairId, operations.Count);

        var report = await executor.ExecuteAsync(context, operations, ct).ConfigureAwait(false);

        // The resolved marker only for a completed resolution: an interrupted one leaves the
        // conflict open — screens keep counting it until resume or re-plan closes it out.
        if (report.Completed)
        {
            events.Add(MakeEvent(
                EventKind.ConflictResolved, SyncEventOutcome.Success, path,
                side: SyncEventArgs.SideOf(folder, side),
                action: SyncEventArgs.ActionOf(folder)));
        }

        await _baseline
            .ApplyAsync(pairId, report.Applied, remoteScan.Value, localScan.Value, CancellationToken.None)
            .ConfigureAwait(false);

        var outcome = report.Completed
            ? SyncRunOutcome.Success
            : report.Applied.Count > 0 ? SyncRunOutcome.Partial : SyncRunOutcome.Failed;
        events.Add(report.Completed
            ? MakeEvent(EventKind.AppliedBaseline, SyncEventOutcome.Success, count: report.Applied.Count)
            : MakeEvent(EventKind.RunStopped, SyncEventOutcome.Error, detail: report.Error?.Message));

        await SaveRunAsync(runId, pairId, startedAt, outcome, events).ConfigureAwait(false);
        return Result<SyncRunReport, SyncError>.Success(
            new SyncRunReport(runId, outcome, operations.Count, report.Applied.Count, 0, report.Error));
    }

    /// <summary>
    /// A stage failed: Error event, Failed run-log, the failure returned with the same error.
    /// </summary>
    private async Task<Result<SyncRunReport, SyncError>> FailAsync(
        Guid runId, Guid pairId, DateTimeOffset startedAt, SyncError error,
        string label, List<SyncEvent> events)
    {
        events.Add(MakeEvent(EventKind.RunFailed, SyncEventOutcome.Error, label: label, detail: error.Message));
        await SaveRunAsync(runId, pairId, startedAt, SyncRunOutcome.Failed, events).ConfigureAwait(false);
        return Result<SyncRunReport, SyncError>.Failure(error);
    }

    /// <summary>
    /// Final run-log write. Written without <c>ct</c>: the log must survive the run's
    /// cancellation, otherwise the "Journal" screen wouldn't show "Cancelled". A write that the
    /// storage rejects degrades here: the run-log is presentation data, so neither a lost row nor
    /// a throwing repository may replace the stage error or the report the caller acts on —
    /// an escaping exception would also reach the scheduler as a crash to retry.
    /// </summary>
    private async Task SaveRunAsync(
        Guid runId, Guid pairId, DateTimeOffset startedAt, SyncRunOutcome outcome, List<SyncEvent> events)
    {
        try
        {
            await _state.SaveRunLogAsync(
                new SyncRunLog(runId, pairId, startedAt, _clock.UtcNow, outcome, events.ToArray()),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // the log may be lost; the outcome may not
        }
    }

    /// <summary>
    /// Journal event timed by <see cref="IClock"/>: only the kind + phrase parameters;
    /// the App renders them via AppStrings, so the journal repaints in the UI language.
    /// </summary>
    private SyncEvent MakeEvent(
        EventKind kind,
        SyncEventOutcome outcome = SyncEventOutcome.Info,
        RelativePath? path = null,
        int? count = null,
        string? detail = null,
        string? label = null,
        string? conflict = null,
        string? side = null,
        string? folder = null,
        string? action = null)
    {
        Dictionary<string, string>? args = null;
        if (count is { } n) (args ??= [])[SyncEventArgs.Count] = n.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (detail is { } d) (args ??= [])[SyncEventArgs.Detail] = d;
        if (label is { } l) (args ??= [])[SyncEventArgs.Label] = l;
        if (conflict is { } c) (args ??= [])[SyncEventArgs.Conflict] = c;
        if (side is { } s) (args ??= [])[SyncEventArgs.Side] = s;
        if (folder is { } f) (args ??= [])[SyncEventArgs.Folder] = f;
        if (action is { } a) (args ??= [])[SyncEventArgs.Action] = a;
        return new SyncEvent(_clock.UtcNow, kind, outcome, path, args);
    }
}
