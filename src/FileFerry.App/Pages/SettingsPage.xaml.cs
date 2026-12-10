using FileFerry.App.ViewModels;

namespace FileFerry.App.Pages;

/// <summary>
/// Settings screen — the code-behind is a DI adapter plus a value reload on appear
/// (battery status/account may have changed off-screen; logic lives in the VM).
/// </summary>
public sealed partial class SettingsPage : ContentPage
{
    private readonly SettingsViewModel _viewModel;

    /// <summary>The reload of the current appearance: departure stops it, a return starts a fresh one.</summary>
    private CancellationTokenSource? _loadCts;

    public SettingsPage(SettingsViewModel viewModel)
    {
        _viewModel = viewModel;
        BindingContext = viewModel;
        InitializeComponent();
    }

    /// <inheritdoc />
    protected override void OnAppearing()
    {
        base.OnAppearing();
        _loadCts?.Cancel(); // at most one reload alive: the returning screen replaces the stale one
        var cts = _loadCts = new CancellationTokenSource();
        _ = _viewModel.RefreshAsync(cts.Token);
    }

    /// <inheritdoc />
    protected override void OnDisappearing()
    {
        base.OnDisappearing();
        _loadCts?.Cancel(); // a closed screen must not keep reading settings for nobody
        _viewModel.Detach(); // confirmations must not outlive the screen that asked for them
    }
}
