using System.Collections.ObjectModel;
using FileFerry.App.Navigation;
using FileFerry.App.Resources;
using FileFerry.App.Services;
using FileFerry.Core.Domain;
using FileFerry.Core.Ports;
using FileFerry.Core.Sync;

namespace FileFerry.App.ViewModels;

/// <summary>
/// VM for the conflicts screen: KeepBoth conflicts never "hang" — the run applied them as
/// Warning events and both versions are safe. A file row carries the two keep-side actions; a
/// folder row (no copies exist) carries its four folder actions. A tap confirms, then runs the
/// engine's resolution (lock-guarded, stash-first). A successful resolution acknowledges the
/// row: it turns into its result status and stops counting on the pair card.
/// </summary>
public sealed class ConflictsViewModel : Mvvm.ObservableObject
{
    private readonly ISyncStateRepository _state;
    private readonly IClock _clock;
    private readonly IAppDialogs _dialogs;
    private readonly Services.Diagnostics _diag;
    private readonly SyncRun _syncRun;
    private Guid _pairId;
    private bool _isEmpty = true;
    private bool _detached; // the departure the resolutions must read: work stays, the screen's voice goes

    public ConflictsViewModel(ISyncStateRepository state, IClock clock, IAppDialogs dialogs, Services.Diagnostics diag, SyncRun syncRun)
    {
        _state = state;
        _clock = clock;
        _dialogs = dialogs;
        _diag = diag;
        _syncRun = syncRun;

        KeepServerCommand = new Mvvm.AsyncRelayCommand(
            (row, ct) => ResolveAsync(row as ConflictRow, KeepSide.Server, ct));
        KeepLocalCommand = new Mvvm.AsyncRelayCommand(
            (row, ct) => ResolveAsync(row as ConflictRow, KeepSide.Local, ct));
        FolderRenameServerCommand = new Mvvm.AsyncRelayCommand(
            (row, ct) => ResolveFolderAsync(row as ConflictRow, FolderAction.RenameServer, ct));
        FolderRenameLocalCommand = new Mvvm.AsyncRelayCommand(
            (row, ct) => ResolveFolderAsync(row as ConflictRow, FolderAction.RenameLocal, ct));
        FolderDeleteServerCommand = new Mvvm.AsyncRelayCommand(
            (row, ct) => ResolveFolderAsync(row as ConflictRow, FolderAction.DeleteServer, ct));
        FolderDeleteLocalCommand = new Mvvm.AsyncRelayCommand(
            (row, ct) => ResolveFolderAsync(row as ConflictRow, FolderAction.DeleteLocal, ct));
    }

    /// <summary>
    /// Conflict rows (Warning events of recent runs), newest first.
    /// </summary>
    public ObservableCollection<ConflictRow> Items { get; } = [];

    /// <summary>
    /// List is empty → reassuring EmptyState.
    /// </summary>
    public bool IsEmpty
    {
        get => _isEmpty;
        private set => Set(ref _isEmpty, value);
    }

    /// <summary>
    /// "Keep server version" action (confirmation → engine resolution). Passes the whole row.
    /// </summary>
    public Mvvm.AsyncRelayCommand KeepServerCommand { get; }

    /// <summary>
    /// "Keep local version" action (confirmation → engine resolution).
    /// </summary>
    public Mvvm.AsyncRelayCommand KeepLocalCommand { get; }

    /// <summary>
    /// Folder action: rename the server folder under a conflict name (one MOVE, then the
    /// normal sync spreads both subtrees).
    /// </summary>
    public Mvvm.AsyncRelayCommand FolderRenameServerCommand { get; }

    /// <summary>
    /// Folder action: rename the device folder under a conflict name.
    /// </summary>
    public Mvvm.AsyncRelayCommand FolderRenameLocalCommand { get; }

    /// <summary>
    /// Folder action: buffer every server file of the folder, then delete it on the server.
    /// </summary>
    public Mvvm.AsyncRelayCommand FolderDeleteServerCommand { get; }

    /// <summary>
    /// Folder action: buffer every device file of the folder, then delete it on the device.
    /// </summary>
    public Mvvm.AsyncRelayCommand FolderDeleteLocalCommand { get; }

    /// <summary>
    /// Load: the shared run window → Warning events with a path, freshest on top; rows a later
    /// keep-side resolution already acknowledged render their kept side instead of actions.
    /// </summary>
    /// <param name="pairId">Pair taken from the route.</param>
    public async Task LoadAsync(Guid pairId, CancellationToken ct)
    {
        _pairId = pairId;
        _detached = false; // this is the attach point: an appearing screen is alive again
        try
        {
            var runs = await _state.RecentRunsAsync(pairId, Services.RunWindow.Recent, ct);
            var now = _clock.UtcNow;
            var resolutions = ConflictEvents.Resolutions(runs);
            var rows = runs
                .SelectMany(r => r.Events)
                .Where(ConflictEvents.IsConflictRow)
                .OrderByDescending(e => e.At)
                .Select(e =>
                {
                    var acknowledged =
                        resolutions.TryGetValue(e.Path!, out var resolution) && resolution.At > e.At
                            ? resolution
                            : null;
                    var folder = ConflictEvents.IsFolderConflict(e);
                    return new ConflictRow(
                        e.Path!,
                        e.Path!.ToString(),
                        Humanize.Ago(e.At, now),
                        Services.JournalPhrases.Render(e),
                        acknowledged is not null
                            ? Services.JournalPhrases.Render(acknowledged)
                            : folder
                                ? string.Empty
                                : AppStrings.ConflictKeptBoth,
                        KeepServerCommand,
                        KeepLocalCommand,
                        IsResolved: acknowledged is not null,
                        IsFolder: folder,
                        FolderRenameServerCommand: FolderRenameServerCommand,
                        FolderRenameLocalCommand: FolderRenameLocalCommand,
                        FolderDeleteServerCommand: FolderDeleteServerCommand,
                        FolderDeleteLocalCommand: FolderDeleteLocalCommand);
                })
                .ToList();

            await Application.Current!.Dispatcher.DispatchAsync(() =>
            {
                if (_detached)
                {
                    return; // a read that landed after the departure paints no gone screen
                }

                Items.Clear();
                foreach (var row in rows)
                {
                    Items.Add(row);
                }

                IsEmpty = Items.Count == 0;
            });
        }
        catch (OperationCanceledException)
        {
            // the screen was closed while reading
        }
        catch (Exception ex)
        {
            if (_detached)
            {
                // the alert of a departed screen would pop over whatever the user reached next;
                // returning to this screen reloads it and the failure says itself again
                return;
            }

            // a reload that fails silently leaves the conflict list on stale rows with no trace
            _diag.Note("Conflicts", ex); // the safe line stays on screen, the witness goes to the store
            await _dialogs.ShowAlertAsync(
                AppStrings.ScreenLoadFailedTitle,
                AppStrings.ScreenLoadFailedBody,
                AppStrings.HelpOk,
                CancellationToken.None);
        }
    }

    /// <summary>
    /// Keep-side resolution: confirm → engine (a busy pair is refused by the run lock, a
    /// resolved-elsewhere row answers "not found") → honest result dialog → reload the list.
    /// </summary>
    private async Task ResolveAsync(ConflictRow? row, KeepSide side, CancellationToken ct)
    {
        if (row is null || row.IsResolved || row.IsFolder)
        {
            return;
        }

        var confirmed = await _dialogs.ConfirmAsync(
            AppStrings.ConflictResolveConfirmTitle,
            string.Format(
                side == KeepSide.Server
                    ? AppStrings.ConflictResolveServerConfirmFormat
                    : AppStrings.ConflictResolveLocalConfirmFormat,
                row.PathText),
            side == KeepSide.Server ? AppStrings.ConflictKeepServer : AppStrings.ConflictKeepLocal,
            AppStrings.DialogCancel,
            ct);
        if (!confirmed)
        {
            return;
        }

        // confirmed: the resolution is no longer this screen's property - it runs on to its
        // end however the user travels; only its answers to the user watch the departure
        var result = await _syncRun.ResolveConflictAsync(_pairId, row.Path, side, CancellationToken.None);
        if (_detached)
        {
            return;
        }

        if (result.IsFailure)
        {
            await _dialogs.ShowAlertAsync(
                AppStrings.ConflictResolveFailedTitle, _diag.Describe("Conflicts", result.Error), AppStrings.HelpOk, ct);
            return;
        }

        if (result.Value.Outcome != SyncRunOutcome.Success)
        {
            await _dialogs.ShowAlertAsync(
                AppStrings.ConflictResolveFailedTitle, AppStrings.ConflictResolvePartialBody, AppStrings.HelpOk, ct);
            return;
        }

        // the resolved pair needs no confirmation tap - the list itself changes and the notice
        // says what happened; dialogs stay for the outcomes that genuinely stop the user
        await _dialogs.NotifyAsync(AppStrings.ConflictResolvedBody, ct);
        // the tail reload belongs to the living screen only: LoadAsync is an attach point, and
        // waking it for a departed page would re-arm the very alerts Detach just silenced
        // (the next appearance loads anyway - the truth is in the journal, not in this cache)
        if (!_detached)
        {
            await LoadAsync(_pairId, CancellationToken.None);
        }
    }

    /// <summary>
    /// Folder action: confirm → engine folder resolution (same pair lock; delete buffers every
    /// file first) → honest result dialog → reload. The resolution event acknowledges the row,
    /// and the next plain run spreads or accepts what survives.
    /// </summary>
    private async Task ResolveFolderAsync(ConflictRow? row, FolderAction action, CancellationToken ct)
    {
        if (row is null || row.IsResolved || !row.IsFolder)
        {
            return;
        }

        var (label, confirmFormat, successBody) = FolderActionText(action);
        var confirmed = await _dialogs.ConfirmAsync(
            AppStrings.ConflictResolveConfirmTitle,
            string.Format(confirmFormat, row.PathText),
            label,
            AppStrings.DialogCancel,
            ct);
        if (!confirmed)
        {
            return;
        }

        // the same promise as the keep-side door: confirmed work finishes, the departed screen
        // keeps no voice in it
        var result = await _syncRun.ResolveConflictAsync(_pairId, row.Path, action, CancellationToken.None);
        if (_detached)
        {
            return;
        }

        if (result.IsFailure)
        {
            await _dialogs.ShowAlertAsync(
                AppStrings.ConflictResolveFailedTitle, _diag.Describe("Conflicts", result.Error), AppStrings.HelpOk, ct);
            return;
        }

        if (result.Value.Outcome != SyncRunOutcome.Success)
        {
            await _dialogs.ShowAlertAsync(
                AppStrings.ConflictResolveFailedTitle, AppStrings.ConflictResolvePartialBody, AppStrings.HelpOk, ct);
            return;
        }

        await _dialogs.NotifyAsync(successBody, ct);
        // the tail reload stays with the living screen (same rule as the file resolution above)
        if (!_detached)
        {
            await LoadAsync(_pairId, CancellationToken.None);
        }
    }

    /// <summary>
    /// The screen is gone (page.OnDisappearing): a resolution confirmed on it still runs to
    /// completion - its work belongs to the data, not to a page - but its notices, alerts and
    /// reloads stay unsaid: the returning screen reloads and reads the truth from the journal.
    /// A confirmation still unanswered dies with the screen, like on every other screen here.
    /// </summary>
    public void Detach()
    {
        _detached = true;
        KeepServerCommand.Cancel();
        KeepLocalCommand.Cancel();
        FolderRenameServerCommand.Cancel();
        FolderRenameLocalCommand.Cancel();
        FolderDeleteServerCommand.Cancel();
        FolderDeleteLocalCommand.Cancel();
    }

    /// <summary>
    /// The wording trio of one folder action: accept label, confirmation body, success notice.
    /// </summary>
    private static (string Label, string ConfirmFormat, string SuccessBody) FolderActionText(FolderAction action) =>
        action switch
        {
            FolderAction.RenameServer => (AppStrings.ConflictFolderRenameServer, AppStrings.ConflictFolderRenameServerConfirmFormat, AppStrings.ConflictFolderRenamedBody),
            FolderAction.RenameLocal => (AppStrings.ConflictFolderRenameLocal, AppStrings.ConflictFolderRenameLocalConfirmFormat, AppStrings.ConflictFolderRenamedBody),
            FolderAction.DeleteServer => (AppStrings.ConflictFolderDeleteServer, AppStrings.ConflictFolderDeleteServerConfirmFormat, AppStrings.ConflictFolderDeletedBody),
            _ => (AppStrings.ConflictFolderDeleteLocal, AppStrings.ConflictFolderDeleteLocalConfirmFormat, AppStrings.ConflictFolderDeletedBody),
        };
}
