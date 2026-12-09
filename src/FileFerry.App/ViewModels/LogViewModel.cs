using System.Collections.ObjectModel;
using FileFerry.App.Resources;
using FileFerry.App.Services;
using FileFerry.Core.Domain;
using FileFerry.Core.Ports;
using FileFerry.Core.Sync;

namespace FileFerry.App.ViewModels;

/// <summary>
/// VM for the global log: events of recent runs of all pairs merged by time, plus the app's
/// own problem rows; filter chips "all / conflicts / errors / app". No auto-scroll — the list
/// is static after load.
/// </summary>
public sealed class LogViewModel : Mvvm.ObservableObject
{
    private const string AllKey = "all";
    private const string WarningKey = "warning";
    private const string ErrorKey = "error";
    private const string AppKey = "app";
    private const int RunsPerPair = 10;
    private const int RowCap = 200;
    private const int IssueCap = RowCap; // one screen of history from each source; the merge caps again

    private readonly IFolderPairRepository _pairs;
    private readonly ISyncStateRepository _state;
    private readonly IAppIssueLog _issues;
    private readonly IAppDialogs _dialogs;
    private readonly Services.Diagnostics _diag;
    private IReadOnlyList<LogRow> _allRows = [];
    private bool _isEmpty = true;
    private bool _detached; // the departure the journal must read: the rows stay read, the screen's voice goes

    public LogViewModel(IFolderPairRepository pairs, ISyncStateRepository state, IAppIssueLog issues, IAppDialogs dialogs, Services.Diagnostics diag)
    {
        _pairs = pairs;
        _state = state;
        _issues = issues;
        _dialogs = dialogs;
        _diag = diag;

        Filters =
        [
            new LogFilterChip(AllKey, AppStrings.LogFilterAll),
            new LogFilterChip(WarningKey, AppStrings.DetailsConflictsTitle),
            new LogFilterChip(ErrorKey, AppStrings.LogFilterErrors),
            new LogFilterChip(AppKey, AppStrings.LogFilterApp),
        ];
        Filters[0].IsSelected = true;
        foreach (var chip in Filters)
        {
            var key = chip.Key;
            chip.SelectCommand = new Mvvm.AsyncRelayCommand((_, _) =>
            {
                foreach (var other in Filters)
                {
                    other.IsSelected = ReferenceEquals(other, chip);
                }

                ApplyFilter(key);
                return Task.CompletedTask;
            });
        }
    }

    /// <summary>
    /// Filter chips of the global log; exactly one is active.
    /// </summary>
    public ObservableCollection<LogFilterChip> Filters { get; }

    /// <summary>
    /// Rows shown after filtering (newest on top).
    /// </summary>
    public ObservableCollection<LogRow> Items { get; } = [];

    /// <summary>
    /// Empty journal — calm EmptyState.
    /// </summary>
    public bool IsEmpty
    {
        get => _isEmpty;
        private set => Set(ref _isEmpty, value);
    }

    /// <summary>
    /// Silences the departed screen (page.OnDisappearing): the journal owes no alert to a
    /// screen the user has already left.
    /// </summary>
    public void Detach() => _detached = true;

    /// <summary>
    /// Load: the 10 latest runs per pair plus the app's own problems, descending by time,
    /// capped at 200 rows. Attach point: an appearing screen is alive again.
    /// </summary>
    public async Task LoadAsync(CancellationToken ct)
    {
        _detached = false;
        try
        {
            var pairs = await _pairs.ListAsync(ct);
            var merged = new List<(DateTimeOffset At, LogRow Row)>();
            foreach (var pair in pairs)
            {
                var runs = await _state.RecentRunsAsync(pair.Id, RunsPerPair, ct);
                merged.AddRange(runs.SelectMany(r => r.Events).Select(e => (e.At, Row(pair, e))));
            }

            var issues = await _issues.RecentAsync(IssueCap, ct);
            merged.AddRange(issues.Select(i => (i.At, Row(i))));

            _allRows = merged.OrderByDescending(x => x.At).Take(RowCap).Select(x => x.Row).ToList();
            await Application.Current!.Dispatcher.DispatchAsync(() => ApplyFilter(CurrentFilterKey));
        }
        catch (OperationCanceledException)
        {
            // the screen was closed while reading
        }
        catch (Exception ex)
        {
            // a reload that fails silently leaves the journal on stale rows with no trace
            if (_detached)
            {
                return; // the alert of a departed journal is a stranger's alert
            }

            _diag.Note("Log", ex); // the safe line stays on screen, the witness goes to the store
            await _dialogs.ShowAlertAsync(
                AppStrings.ScreenLoadFailedTitle,
                AppStrings.ScreenLoadFailedBody,
                AppStrings.HelpOk,
                CancellationToken.None);
        }
    }

    /// <summary>
    /// Key of the active filter (so a reload does not lose the selection).
    /// </summary>
    private string CurrentFilterKey => Filters.FirstOrDefault(f => f.IsSelected)?.Key ?? AllKey;

    /// <summary>
    /// Projects an event onto a row: the pair gives the name, <see cref="JournalPhrases"/>
    /// renders the phrase, the outcome maps through the one shared color map.
    /// </summary>
    private static LogRow Row(FolderPair pair, SyncEvent e) =>
        new(e.At.ToLocalTime().ToString("HH:mm"),
            string.IsNullOrWhiteSpace(pair.DisplayName) ? pair.RemoteRootPath : pair.DisplayName,
            JournalPhrases.Render(e),
            JournalEventRow.ColorTokenFor(e.Outcome))
        { Conflict = ConflictEvents.IsConflictRow(e), IsError = e.Outcome == SyncEventOutcome.Error };

    /// <summary>
    /// Projects an app problem onto a row: the screen takes the pair's place, the stored
    /// diagnostic is the text as-is (redacted English - the journal speaks support there).
    /// </summary>
    private static LogRow Row(AppIssue issue) =>
        new(issue.At.ToLocalTime().ToString("HH:mm"), issue.Screen, issue.Message, "StatusError")
        { IsError = true, IsAppIssue = true };

    /// <summary>
    /// Rebuilds the list for a filter (freshest on top — _allRows is already time-ordered).
    /// </summary>
    private void ApplyFilter(string key)
    {
        var filtered = key switch
        {
            WarningKey => _allRows.Where(r => r.Conflict).ToList(), // the shared rule, not the color
            ErrorKey => _allRows.Where(r => r.IsError).ToList(), // the outcome itself, not the token it wears
            AppKey => _allRows.Where(r => r.IsAppIssue).ToList(), // the app's own problems, and only they
            _ => _allRows.ToList(),
        };

        Items.Clear();
        foreach (var row in filtered)
        {
            Items.Add(row);
        }

        IsEmpty = Items.Count == 0;
    }
}
