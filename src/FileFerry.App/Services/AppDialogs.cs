namespace FileFerry.App.Services;

/// <summary>
/// Port for showing a simple dialog (help on the welcome screen, wizard confirmations); declared by the VM layer.
/// </summary>
public interface IAppDialogs
{
    /// <summary>
    /// Show a modal alert; returns after it is dismissed.
    /// </summary>
    Task ShowAlertAsync(string title, string message, string close, CancellationToken ct);

    /// <summary>
    /// Modal confirmation: true — the user pressed "accept" (destructive actions).
    /// A destructive confirmation wears the platform dialog with the accept in the error tone;
    /// an ordinary one keeps the standard presentation.
    /// </summary>
    Task<bool> ConfirmAsync(string title, string message, string accept, string cancel, CancellationToken ct, bool destructive = false);

    /// <summary>
    /// Action list (the card's context menu); the selected index or −1 on "Cancel".
    /// </summary>
    Task<int> ShowActionAsync(string title, string cancel, IReadOnlyList<string> options, CancellationToken ct);

    /// <summary>
    /// Single-choice dialog with the current option marked (an exclusive setting — the user must
    /// see where they are before choosing); the chosen index or −1 on cancel/dismiss.
    /// </summary>
    Task<int> ShowChoiceAsync(string title, IReadOnlyList<string> options, int selectedIndex, CancellationToken ct);

    /// <summary>
    /// A transient result notice (a snackbar): for outcomes the user does not have to confirm;
    /// returns once the notice is on screen.
    /// </summary>
    Task NotifyAsync(string message, CancellationToken ct);
}
