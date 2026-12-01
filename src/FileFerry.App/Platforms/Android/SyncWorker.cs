using Android.Content;
using AndroidX.Work;
using FileFerry.Core.Ports;
using FileFerry.Core.Sync;
using Microsoft.Extensions.DependencyInjection;

namespace FileFerry.App;

/// <summary>
/// Thin worker ("Worker without policies"): takes the pair from the input data, gets
/// <see cref="SyncRun"/> from DI and maps its result onto WorkManager results.
/// There is no sync logic here at all; a WorkManager stop is turned into a
/// <see cref="CancellationToken"/> all the way down to HTTP. The body is a narrow bridge
/// from the synchronous <c>doWork()</c> binding onto the async pipeline (runs on a WorkManager pool thread).
/// </summary>
public sealed class SyncWorker : Worker
{
    /// <summary>
    /// Key of the pair id in the worker's input data.
    /// </summary>
    public const string PairIdKey = "pair_id";

    /// <summary>
    /// Key of the pair display-name (notification only — non-sensitive data).
    /// </summary>
    public const string PairNameKey = "pair_name";

    /// <summary>
    /// "Now" marker: the one-time job is a direct user order, so it runs even a paused pair —
    /// the pause stops the schedule, not the owner (only the "Now" job sets it; the periodic one never does).
    /// </summary>
    public const string RunNowKey = "run_now";

    private readonly CancellationTokenSource _stop = new();

    /// <summary>
    /// Constructor for WorkManager's reflective creation (mandatory signature).
    /// </summary>
    public SyncWorker(Context context, WorkerParameters parameters)
        : base(context, parameters)
    {
    }

    /// <summary>
    /// Synchronous entry of the binding: blocking await of the async run (this is a WorkManager background thread).
    /// </summary>
    public override ListenableWorker.Result DoWork()
    {
        try
        {
            return RunAsync().GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            // scheduler/UI stop — the run journal is already consistent, no retry needed
            return ListenableWorker.Result.InvokeSuccess()!;
        }
        catch (Exception ex)
        {
            // the last resort outside the run itself (the pipeline journals its own crashes):
            // a plain failure stops the job — a crash would hand WorkManager a crash-retry loop
            Android.Util.Log.WriteLine(Android.Util.LogPriority.Warn, "FileFerry", "sync job failed outside the run: " + ex);
            return ListenableWorker.Result.InvokeFailure()!;
        }
    }

    /// <summary>
    /// Stop from outside (pause/stopWork): translated into cancellation of the run.
    /// </summary>
    public override void OnStopped()
    {
        base.OnStopped();
        _stop.Cancel();
    }

    /// <summary>
    /// The Worker is IDisposable in the binding: release the cancellation source.
    /// </summary>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _stop.Dispose();
        }

        base.Dispose(disposing);
    }

    /// <summary>
    /// Body: acceptance at the hub → one <see cref="SyncRun"/>; the dataSync FGS notification
    /// (best-effort) appears when the run's plan announces work - only a run that really
    /// transfers owns it - and leaves when its own owner departs, not when any other pair's
    /// run finishes.
    /// </summary>
    private async Task<ListenableWorker.Result> RunAsync()
    {
        var context = ApplicationContext;
        var provider = MauiProgram.Application?.Services;
        if (provider is null || InputData?.GetString(PairIdKey) is not { Length: > 0 } raw)
        {
            // the app is not initialized yet / no more — a working situation, not a data fault
            return ListenableWorker.Result.InvokeRetry()!;
        }

        var pairId = Guid.Parse(raw);
        var pairName = InputData?.GetString(PairNameKey);

        var run = provider.GetRequiredService<SyncRun>();
        var status = provider.GetRequiredService<Services.SyncStatusService>();
        using var registration = status.Begin(pairId); // Worker→UI hub (#3)
        if (registration is null)
        {
            // a refused trigger did no transfer, so it must not dress one up: the documented rule
            // gives the service to an active transfer only - no enter means no dismissal either.
            // The pair being busy is a moment, not an answer, when the caller is the owner's own
            // "now": the order rides a retry and lands when the live run lets go; a scheduled
            // trigger that lost the race keeps its quiet success - the schedule will knock again.
            return InputData?.GetBoolean(RunNowKey, false) ?? false
                ? ListenableWorker.Result.InvokeRetry()!
                : ListenableWorker.Result.InvokeSuccess()!;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, registration.Token);

        // the notification means "this pair is transferring", so it waits for the run's plan to
        // announce work: a trigger the engine gate refuses and a run that found nothing to do
        // never had a transfer to advertise - and unlike the first applied step, the plan is
        // announced before the first byte, so a single large upload is covered from its start
        var firstWork = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnTick(object? sender, EventArgs e)
        {
            if (status.StatusFor(pairId) is { TotalSteps: > 0 })
            {
                firstWork.TrySetResult();
            }
        }

        status.StateChanged += OnTick;
        bool ownsNotification = false;
        try
        {
            // a "Now" job is the owner's direct order: it runs a paused pair too (the pause guards
            // the schedule, not the person); the periodic job carries no marker and keeps the guard
            var runTask = run.RunAsync(
                pairId, linked.Token, ignorePaused: InputData?.GetBoolean(RunNowKey, false) ?? false);

            if (await Task.WhenAny(runTask, firstWork.Task).ConfigureAwait(false) == firstWork.Task
                && !runTask.IsCompleted)
            {
                // the plan belongs to a live run of this pair: the gate was ours and work is planned
                ownsNotification = TryEnterForeground(context, pairName, pairId);
            }

            var result = await runTask.ConfigureAwait(false);
            return result.IsSuccess
                ? ListenableWorker.Result.InvokeSuccess()!
                : result.Error.IsTransient ? ListenableWorker.Result.InvokeRetry()! : ListenableWorker.Result.InvokeFailure()!;
        }
        finally
        {
            status.StateChanged -= OnTick;
            if (ownsNotification && context is not null)
            {
                // only this run's own claim leaves; while another pair still transfers, the
                // shared notification stays - it speaks for the live owners, not for this finisher
                SyncForeground.ReleaseOwnerAndDismiss(context, pairId);
            }
        }
    }

    /// <summary>
    /// Hands the FGS notification to the worker and claims ownership for the pair; a system
    /// refusal (missing permission) does not cancel the run itself and claims nothing.
    /// </summary>
    private bool TryEnterForeground(Context? context, string? pairName, Guid pairId)
    {
        if (context is null)
        {
            return false;
        }

        try
        {
            // the binding returns a Java future (not a Task): it is dispatched to the main thread,
            // and we block our own worker thread in DoWork() — there is nothing to await here
            SetForegroundAsync(SyncForeground.Info(context, pairName));
            SyncForeground.RegisterOwner(pairId);
            return true;
        }
        catch (Exception ex)
        {
            // the run stays valid in the background even without FGS — the notification is only
            // honesty with the user; the WARN is the witness if the platform ever strips the type
            Android.Util.Log.WriteLine(Android.Util.LogPriority.Warn, "FileFerry", "foreground notification failed, run continues: " + ex);
            return false;
        }
    }
}
