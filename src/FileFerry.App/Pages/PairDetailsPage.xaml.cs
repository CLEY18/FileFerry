using FileFerry.App.ViewModels;

namespace FileFerry.App.Pages;

/// <summary>
/// Pair details — details of one pair. Code-behind: DI adapter, the route query
/// parameter <c>id</c> and a reload trigger on appear; logic lives in the VM.
/// </summary>
public sealed partial class PairDetailsPage : ContentPage, IQueryAttributable
{
    private readonly PairDetailsViewModel _viewModel;
    private Guid? _pairId;

    /// <summary>The load of the current appearance: departure stops it, a return starts a fresh one.</summary>
    private CancellationTokenSource? _loadCts;

    public PairDetailsPage(PairDetailsViewModel viewModel)
    {
        _viewModel = viewModel;
        BindingContext = viewModel;
        InitializeComponent();
    }

    /// <inheritdoc />
    public void ApplyQueryAttributes(IDictionary<string, object> query)
    {
        if (query.TryGetValue("id", out var raw) && Guid.TryParse(raw?.ToString(), out var id))
        {
            _pairId = id;
        }
    }

    /// <inheritdoc />
    protected override void OnAppearing()
    {
        base.OnAppearing();
        if (_pairId is { } id)
        {
            _loadCts?.Cancel(); // at most one load alive: the returning screen replaces the stale one
            var cts = _loadCts = new CancellationTokenSource();
            _ = _viewModel.LoadAsync(id, cts.Token);
        }
    }

    /// <inheritdoc />
    protected override void OnDisappearing()
    {
        base.OnDisappearing();
        _loadCts?.Cancel(); // a closed screen must not keep reading for nobody — the VM's cancellation arm is the door
        _viewModel.Detach(); // unsubscribe from the run-state hub
    }
}
