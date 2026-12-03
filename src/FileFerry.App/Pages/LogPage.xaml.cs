using FileFerry.App.ViewModels;

namespace FileFerry.App.Pages;

/// <summary>
/// Global log — global event log; the code-behind is a DI adapter plus a one-time load
/// on appear (no auto-scroll).
/// </summary>
public sealed partial class LogPage : ContentPage
{
    private readonly LogViewModel _viewModel;

    /// <summary>The load of the current appearance: departure stops it, a return starts a fresh one.</summary>
    private CancellationTokenSource? _loadCts;

    public LogPage(LogViewModel viewModel)
    {
        _viewModel = viewModel;
        BindingContext = viewModel;
        InitializeComponent();
    }

    /// <inheritdoc />
    protected override void OnAppearing()
    {
        base.OnAppearing();
        _loadCts?.Cancel(); // at most one load alive: the returning screen replaces the stale one
        var cts = _loadCts = new CancellationTokenSource();
        _ = _viewModel.LoadAsync(cts.Token);
    }

    /// <inheritdoc />
    protected override void OnDisappearing()
    {
        base.OnDisappearing();
        _loadCts?.Cancel(); // a closed screen must not keep reading the journal for nobody
        _viewModel.Detach(); // and owes no alert to a screen the user has left
    }
}
