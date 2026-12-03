using FileFerry.App.ViewModels;

namespace FileFerry.App.Pages;

/// <summary>
/// Add-pair wizard — three steps on one route; the code-behind is a DI adapter and a
/// one-time loader on appear (all logic lives in <see cref="PairWizardViewModel"/>).
/// </summary>
public sealed partial class PairWizardPage : ContentPage
{
    private readonly PairWizardViewModel _viewModel;

    /// <summary>The load of the current appearance: departure stops it, a return starts a fresh one.</summary>
    private CancellationTokenSource? _loadCts;

    public PairWizardPage(PairWizardViewModel viewModel)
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
        // idempotent by its completed-initialization guard: a half-cancelled load left nothing to keep,
        // so this re-appearing wizard reloads exactly what the stop had not finished reading
        _ = _viewModel.LoadAsync(cts.Token);
    }

    /// <inheritdoc />
    protected override void OnDisappearing()
    {
        base.OnDisappearing();
        _loadCts?.Cancel(); // a closed screen must not keep reading for nobody — the VM's cancellation arm is the door
        _viewModel.Detach(); // a confirmed save finishes; late levels, picks and notices stay silent
    }
}
