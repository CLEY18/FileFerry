using Android.Content;
using AndroidX.Work;
using FileFerry.Core.Domain;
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
            // scheduler/UI stop — the run journal is already consistent, no retry needed.
            // A witness goes to the log: on Android 14+ the system also stops a dataSync
            // foreground around its quota, and this stop arrives exactly like the user's -
            // without the line, the two are indistinguishable after the fact
            Android.Util.Log.WriteLine(Android.Util.LogPriority.Warn, "FileFerry",
                "sync job stopped before completing (user pause or system reclaim - Android 14 dataSync quota arrives here too)");
            return ListenableWorker.Result.InvokeSuccess()!;
        }
        catch (Exception ex)
        {
            // the last resort outside the run itself (the pipeline journals its own crashes):
            // a plain failure stops the job — a crash would hand WorkManager a crash-retry loop;
            // the exception's text can carry a tree URI, so only its type name reaches the log
            Android.Util.Log.WriteLine(Android.Util.LogPriority.Warn, "FileFerry", "sync job failed outside the run: " + ex.GetType().Name);
            return ListenableWorker.Result.InvokeFailure()!;
        }
    }

    /// <summary>
    /// Stop from outside (pause/stopWork): translated into cancellation of the run.
    /// </summary>
    public override void OnStopped()
    {
        base.OnStopped();
        try
        {
            _stop.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // WorkManager may call this after the worker's Dispose released the source
        }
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
        var raw = InputData?.GetString(PairIdKey);
        if (string.IsNullOrEmpty(raw))
        {
            // a work spec without its pair id is a data defect, not a moment: unlimited retry
            // with linear backoff would wake on identical input forever, so the loop ends here.
            // The witness states the fact only - no payload ever enters the log
            Android.Util.Log.WriteLine(Android.Util.LogPriority.Warn, "FileFerry", "sync job arrived without a pair id, not retried");
            return ListenableWorker.Result.InvokeFailure()!;
        }

        if (provider is null)
        {
            // the app is not initialized yet / no more — WorkManager genuinely starts before the
            // MAUI Application does (its provider runs before OnCreate), so this state heals:
            // a working situation, retry is the honest answer
            return ListenableWorker.Result.InvokeRetry()!;
        }

        var pairId = Guid.Parse(raw);
        var pairName = InputData?.GetString(PairNameKey);
        var runNow = InputData?.GetBoolean(RunNowKey, false) ?? false;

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
            return runNow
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
            var runTask = run.RunAsync(pairId, linked.Token, ignorePaused: runNow);

            if (await Task.WhenAny(runTask, firstWork.Task).ConfigureAwait(false) == firstWork.Task
                && !runTask.IsCompleted)
            {
                // the plan belongs to a live run of this pair: the gate was ours and work is planned
                ownsNotification = TryEnterForeground(context, pairName, pairId);
            }

            var result = await runTask.ConfigureAwait(false);
            if (result.IsSuccess)
            {
                return ListenableWorker.Result.InvokeSuccess()!;
            }

            // the engine's gate says the same "busy" the hub gate upstairs says: the owner's
            // "now" rides the retry to the moment the holder lets go; the scheduled trigger
            // keeps its quiet success, and a mid-run Conflict (a real state clash) stays a failure
            return result.Error.IsTransient || (runNow && result.Error.Kind == ErrorKind.Busy)
                ? ListenableWorker.Result.InvokeRetry()!
                : ListenableWorker.Result.InvokeFailure()!;
        }
        finally
        {
            status.StateChanged -= OnTick;
            if (ownsNotification && context is not null)
            {
                // only this run's own claim leaves: the id it cancels is the id this worker posted,
                // so a finishing pair can no longer strip another pair's notification
                SyncForeground.ReleaseAndDismiss(context, pairId);
            }
        }
    }

    /// <summary>
    /// How long the worker waits for the platform's answer to startForeground: the call is
    /// dispatched to the main thread and resolves in milliseconds; a bound only keeps a wedged
    /// main thread from parking the transfer forever. An expired wait reads as a refusal.
    /// </summary>
    private const long ForegroundAnswerWaitMillis = 5_000;

    /// <summary>
    /// Hands the FGS notification to the worker and claims the pair's own id; a system
    /// refusal (missing permission, background limit, silent late rejection) does not cancel
    /// the run itself and claims nothing - the answer is awaited, not assumed.
    /// </summary>
    private bool TryEnterForeground(Context? context, string? pairName, Guid pairId)
    {
        if (context is null)
        {
            return false;
        }

        var notificationId = SyncForeground.ClaimNotificationId(pairId);
        try
        {
            // the binding returns a Java future (not a Task): the worker blocks its own thread -
            // DoWork needs no other of its uses until the transfer ends - because only the
            // future's completion knows whether the notification exists. The old fire-and-forget
            // claimed ownership of a notification the platform may have refused asynchronously,
            // and WorkManager's own failure through that same future passed unheard.
            var posted = SetForegroundAsync(SyncForeground.Info(context, pairName, notificationId))
                ?? throw new InvalidOperationException("WorkManager answered setForeground with no future at all.");
            posted.Get(ForegroundAnswerWaitMillis, Java.Util.Concurrent.TimeUnit.Milliseconds!);
            return true;
        }
        catch (Exception ex)
        {
            // the run stays valid in the background even without FGS — the notification is only
            // honesty with the user; the WARN is the witness if the platform ever strips the type
            SyncForeground.ReleaseAndDismiss(context, pairId);
            Android.Util.Log.WriteLine(Android.Util.LogPriority.Warn, "FileFerry", "foreground notification failed, run continues: " + ex.GetType().Name);
            return false;
        }
    }
}
