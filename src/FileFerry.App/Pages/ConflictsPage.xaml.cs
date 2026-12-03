using FileFerry.App.ViewModels;

namespace FileFerry.App.Pages;

/// <summary>
/// Conflicts screen — a pair's conflict list; the code-behind is a DI adapter, the
/// <c>id</c> query parameter and a reload on appear (everything lives 
/// <see cref="ConflictsViewModel"/>).
/// </summary>
public sealed partial class ConflictsPage : ContentPage, IQueryAttributable
{
    private readonly ConflictsViewModel _viewModel;
    private Guid? _pairId;

    /// <summary>The load of the current appearance: departure stops it, a return starts a fresh one.</summary>
    private CancellationTokenSource? _loadCts;

    public ConflictsPage(ConflictsViewModel viewModel)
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
        _viewModel.Detach(); // a confirmed resolution finishes; its screen's voice does not follow the user
    }
}
