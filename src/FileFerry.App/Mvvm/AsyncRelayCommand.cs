using System.Windows.Input;
using FileFerry.Core.Domain;

namespace FileFerry.App.Mvvm;

/// <summary>
/// Async command for VMs: one concurrent task (repeat taps are ignored),
/// its own CTS per invocation plus <see cref="Cancel"/> for "close the screen".
/// An unexpected exception from the delegate never rides the void: this method is the process's
/// last line, and the edges this app rides (a launcher faulting a pick, a secret that will not
/// decode) proved twice that escaping means a dead process. The screen's own steps surface their
/// failures inline; whatever still escapes is recorded by <see cref="Report"/> and the app lives.
/// </summary>
public sealed class AsyncRelayCommand : ICommand
{
    private readonly Func<object?, CancellationToken, Task> _execute;
    private readonly Func<object?, bool>? _canExecute;
    private CancellationTokenSource? _cts;

    /// <summary>
    /// Records what escaped a command into the platform log under the app's stable tag.
    /// The error stream was the old sink: on Android it reaches logcat only inconsistently,
    /// so a screen failure could vanish exactly when it most needed a witness.
    /// </summary>
    private static void Report(Exception exception) =>
        Android.Util.Log.Error("FileFerry", "A screen command failed: " + DiagnosticRedactor.Redact(exception.ToString()));

    /// <summary>
    /// Creates the command without a parameter (the screen's primary action).
    /// </summary>
    public AsyncRelayCommand(Func<CancellationToken, Task> execute, Func<bool>? canExecute = null)
        : this((_, ct) => execute(ct), canExecute is null ? null : _ => canExecute())
    {
        ArgumentNullException.ThrowIfNull(execute);
    }

    /// <summary>
    /// Creates the command with a parameter (actions on a list/menu item).
    /// </summary>
    public AsyncRelayCommand(Func<object?, CancellationToken, Task> execute, Func<object?, bool>? canExecute = null)
    {
        _execute = execute ?? throw new ArgumentNullException(nameof(execute));
        _canExecute = canExecute;
    }

    /// <summary>
    /// Command is busy — repeat invocation is blocked (loading state).
    /// </summary>
    public bool IsRunning { get; private set; }

    /// <inheritdoc />
    public event EventHandler? CanExecuteChanged;

    /// <inheritdoc />
    public bool CanExecute(object? parameter) => !IsRunning && (_canExecute?.Invoke(parameter) ?? true);

    /// <inheritdoc />
    public async void Execute(object? parameter)
    {
        // The promise above is enforced here: the disable signal reaches a button one posted hop
        // after the tap that started the run, and a view-model invoking Execute directly never
        // passes a button at all. Without this door a second concurrent run would overwrite
        // _cts, and the first finisher would dispose the second run's source out from under it.
        if (!CanExecute(parameter))
        {
            return;
        }

        var cts = new CancellationTokenSource();
        _cts = cts;
        IsRunning = true;
        Raise();
        try
        {
            await _execute(parameter, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cts.Token.IsCancellationRequested)
        {
            // the screen closed this run - silence is exactly what the closing asked for
        }
        catch (Exception exception)
        {
            // rethrowing here would escalate through the async void and end the process; the
            // failure is recorded and the screen stays alive for the next honest tap
            Report(exception);
        }
        finally
        {
            IsRunning = false;
            cts.Dispose();
            if (ReferenceEquals(_cts, cts))
            {
                _cts = null; // this run's own source only - the field is not a claim on a newer one
            }

            Raise();
        }
    }

    /// <summary>
    /// Cancel the current invocation (the user closed the screen). A run that completed between
    /// reading the source and cancelling it has nothing left to cancel — that race is a no-op.
    /// </summary>
    public void Cancel()
    {
        try
        {
            _cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // the finisher disposed the source on another thread in this instant
        }
    }

    /// <summary>
    /// Re-evaluate <see cref="CanExecute"/> (the VM changed the availability condition, e.g. IsBusy).
    /// </summary>
    public void RaiseCanExecuteChanged() => Raise();

    /// <summary>
    /// Availability event — always on the UI thread (the native Button reacts in setEnabled).
    /// </summary>
    private void Raise() => BindingMainThread.Post(() => CanExecuteChanged?.Invoke(this, EventArgs.Empty));
}
