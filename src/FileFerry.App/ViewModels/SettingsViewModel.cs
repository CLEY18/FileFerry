using System.Collections.ObjectModel;
using FileFerry.App.Navigation;
using FileFerry.App.Resources;
using FileFerry.App.Services;
using FileFerry.App.Theming;
using FileFerry.Core.Domain;
using FileFerry.Core.Ports;

namespace FileFerry.App.ViewModels;

/// <summary>
/// VM for the settings screen: theme segment, defaults for new pairs, battery-optimization
/// status, account with logout, navigation to log/about. No policy here —
/// it lives in the services themselves.
/// </summary>
public sealed class SettingsViewModel : Mvvm.ObservableObject
{
    private readonly IThemeService _theme;
    private readonly IGeneralSettings _settings;
    private readonly IBatteryOptimization _battery;
    private readonly IAccountRepository _accounts;
    private readonly IFolderPairRepository _pairs;
    private readonly ISecretStore _secrets;
    private readonly INavigationService _navigation;
    private readonly IAppDialogs _dialogs;
    private readonly Services.Diagnostics _diag;
    private readonly ISyncScheduler _scheduler;
    private readonly Services.IFolderGrants _grants;

    private string _defaultIntervalText = string.Empty;
    private bool _wifiOnlyDefault;
    private bool _detached; // the departure the revert alert must read: the setting stays, the departed screen's voice goes
    private string _batteryStatusText = string.Empty;
    private string _accountLine = AppStrings.AccountChipEmpty;

    public SettingsViewModel(
        IThemeService theme,
        IGeneralSettings settings,
        IBatteryOptimization battery,
        IAccountRepository accounts,
        IFolderPairRepository pairs,
        ISecretStore secrets,
        INavigationService navigation,
        IAppDialogs dialogs,
        Services.Diagnostics diag,
        ISyncScheduler scheduler,
        Services.IFolderGrants grants)
    {
        _theme = theme;
        _settings = settings;
        _battery = battery;
        _accounts = accounts;
        _pairs = pairs;
        _secrets = secrets;
        _navigation = navigation;
        _dialogs = dialogs;
        _diag = diag;
        _scheduler = scheduler;
        _grants = grants;

        Themes =
        [
            new ThemeChip(ThemeMode.Nextcloud, AppStrings.ThemeNextcloudLabel),
            new ThemeChip(ThemeMode.Dynamic, AppStrings.ThemeDynamicLabel),
        ];
        foreach (var chip in Themes)
        {
            var mode = chip.Value;
            chip.SelectCommand = new Mvvm.AsyncRelayCommand(async (_, ct) =>
            {
                await _theme.SetModeAsync(mode, ct);
                ApplyThemeSelection();
            });
        }

        ChangeDefaultIntervalCommand = new Mvvm.AsyncRelayCommand(ChangeDefaultIntervalAsync);
        BatteryCommand = new Mvvm.AsyncRelayCommand(async (_, ct) => await _battery.OpenRequestAsync(ct));
        LogoutCommand = new Mvvm.AsyncRelayCommand(LogoutAsync);
        OpenAboutCommand = new Mvvm.AsyncRelayCommand((_, ct) => _navigation.GoAsync(AppShell.AboutRoute, ct));
    }

    /// <summary>
    /// Palette segment (Nextcloud / Dynamic).
    /// </summary>
    public ObservableCollection<ThemeChip> Themes { get; }

    /// <summary>
    /// Default interval label for new pairs.
    /// </summary>
    public string DefaultIntervalText
    {
        get => _defaultIntervalText;
        private set
        {
            if (Set(ref _defaultIntervalText, value))
            {
                Raise(nameof(DefaultIntervalSemantic));
            }
        }
    }

    /// <summary>
    /// Screen-reader label of the default-interval row: the setting and its current value.
    /// </summary>
    public string DefaultIntervalSemantic =>
        string.Format(AppStrings.A11yRowValueFormat, AppStrings.SettingsDefaultIntervalTitle, DefaultIntervalText);

    /// <summary>
    /// "Wi-Fi/LAN only" constraint for new pairs (two-way switch).
    /// </summary>
    public bool WifiOnlyDefault
    {
        get => _wifiOnlyDefault;
        set
        {
            if (Set(ref _wifiOnlyDefault, value))
            {
                _ = SaveWifiOnlyDefaultAsync(value);
            }
        }
    }

    /// <summary>
    /// The switch's write door, guarded to no-throw (its task is unobserved by contract): the
    /// store either takes the new default or the switch moves back to the stored truth with a
    /// word of explanation - a switch glowing a lie would sign every future pair to a promise
    /// the store never made (the pause switch's doctrine, row-123).
    /// </summary>
    private async Task SaveWifiOnlyDefaultAsync(bool value)
    {
        try
        {
            await _settings.SetDefaultWifiOnlyAsync(value, CancellationToken.None);
        }
        catch (Exception ex)
        {
            await Application.Current!.Dispatcher.DispatchAsync(async () =>
            {
                Set(ref _wifiOnlyDefault, _settings.DefaultWifiOnly); // back to what the store actually keeps

                if (!_detached)
                {
                    _diag.Note("Settings", ex); // the switch reverted; the reason rides the store, not the dialog
                    var reason = Services.ErrorUi.Describe(
                        Core.Domain.SyncError.Of(Core.Domain.ErrorKind.Unknown, ex.Message));
                    await _dialogs.ShowAlertAsync(AppStrings.ErrorAlertTitle, reason, AppStrings.HelpOk, CancellationToken.None);
                }
            });
        }
    }

    /// <summary>
    /// Battery status: reliable background vs. possible delays (fact + consequence).
    /// </summary>
    public string BatteryStatusText
    {
        get => _batteryStatusText;
        private set => Set(ref _batteryStatusText, value);
    }

    /// <summary>
    /// Account line "user@host" (v1 — a single account).
    /// </summary>
    public string AccountLine
    {
        get => _accountLine;
        private set => Set(ref _accountLine, value);
    }

    /// <summary>
    /// Sheet for choosing the default interval (same vocabulary as the wizard).
    /// </summary>
    public Mvvm.AsyncRelayCommand ChangeDefaultIntervalCommand { get; }

    /// <summary>
    /// System request to ignore battery optimization.
    /// </summary>
    public Mvvm.AsyncRelayCommand BatteryCommand { get; }

    /// <summary>
    /// Logout: secret + account removed, pairs cascade-deleted, the shell is rebuilt.
    /// </summary>
    public Mvvm.AsyncRelayCommand LogoutCommand { get; }

    /// <summary>
    /// Navigate to the about screen.
    /// </summary>
    public Mvvm.AsyncRelayCommand OpenAboutCommand { get; }

    /// <summary>
    /// Reload all values (OnAppearing: the user may have changed system settings outside the screen).
    /// </summary>
    public async Task RefreshAsync(CancellationToken ct)
    {
        _detached = false; // this is the attach point: an appearing settings screen is alive again
        try
        {
            ApplyThemeSelection();
            DefaultIntervalText = ChoiceOption.LabelOf(_settings.DefaultSchedule);
            _wifiOnlyDefault = _settings.DefaultWifiOnly;
            Raise(nameof(WifiOnlyDefault));
            BatteryStatusText = _battery.IsIgnored ? AppStrings.BatteryIgnored : AppStrings.BatteryNotIgnored;

            var accounts = await _accounts.ListAsync(ct);
            await Application.Current!.Dispatcher.DispatchAsync(() =>
                AccountLine = accounts.Count > 0 ? $"{accounts[0].UserName}@{new Uri(accounts[0].BaseUrl).Host}" : AppStrings.AccountChipEmpty);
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

            // a reload that fails silently leaves the screen on stale values with no trace
            _diag.Note("Settings", ex); // the safe line stays on screen, the witness goes to the store
            await _dialogs.ShowAlertAsync(
                AppStrings.ScreenLoadFailedTitle,
                AppStrings.ScreenLoadFailedBody,
                AppStrings.HelpOk,
                CancellationToken.None);
        }
    }

    /// <summary>
    /// The screen is gone by any path (page.OnDisappearing): the logout confirmation and the
    /// interval sheet must not outlive it - an answer arriving after the departure would delete
    /// the account or rewrite defaults from a screen the user already left.
    /// </summary>
    public void Detach()
    {
        _detached = true; // the departed settings screen hears no revert alert (row-123)
        LogoutCommand.Cancel();
        ChangeDefaultIntervalCommand.Cancel();
    }

    /// <summary>
    /// Syncs the segment selection with the real mode of <see cref="IThemeService"/>.
    /// </summary>
    private void ApplyThemeSelection()
    {
        foreach (var chip in Themes)
        {
            chip.IsSelected = chip.Value == _theme.Mode;
        }
    }

    /// <summary>
    /// Choice dialog of the four known intervals, the current one marked → store the default
    /// (does not affect already-created pairs).
    /// </summary>
    private async Task ChangeDefaultIntervalAsync(CancellationToken ct)
    {
        var known = ChoiceOption.KnownSchedules();
        var choice = await _dialogs.ShowChoiceAsync(
            AppStrings.SettingsDefaultIntervalTitle, known.Select(k => k.Label).ToList(), ChoiceOption.IndexOf(_settings.DefaultSchedule), ct);
        if (choice >= 0)
        {
            await _settings.SetDefaultScheduleAsync(known[choice].Value, ct);
            await Application.Current!.Dispatcher.DispatchAsync(() => DefaultIntervalText = known[choice].Label);
        }
    }

    /// <summary>
    /// Logout: remove the token from the Keystore → delete the account (the FK cascade takes the
    /// pairs with it — we warn honestly), then rebuild the shell: the startup gate itself
    /// lands the logged-out user on the welcome screen.
    /// </summary>
    private async Task LogoutAsync(CancellationToken ct)
    {
        var accounts = await _accounts.ListAsync(ct);
        if (accounts.Count == 0)
        {
            return;
        }

        var account = accounts[0];
        var confirmed = await _dialogs.ConfirmAsync(
            AppStrings.LogoutTitle, AppStrings.LogoutBody, AppStrings.AccountLogout, AppStrings.DialogCancel,
            ct, destructive: true); // the most destructive dialog left in the app deserves the error-tone accept
        if (!confirmed)
        {
            return;
        }

        // confirmed once, done always (the delete-pair rule): leaving the screen now silences
        // dialogs, it cannot leave an account whose secret is already gone - a cut between the
        // removal and the delete strands exactly that state, and the welcome gate stays shut
        // while it does. So the row dies first: its cascade takes the pairs and the only reader
        // of the token ref; what follows can fail at worst into an ownerless secret - bytes
        // without a reference, harmless next to an account that can never sign in again

        // cancel all pairs' background jobs while the SQLite cascade has not taken them yet
        var dyingPairs = await _pairs.ListAsync(CancellationToken.None);
        foreach (var pair in dyingPairs)
        {
            await _scheduler.CancelAsync(pair.Id, CancellationToken.None);
        }

        await _accounts.DeleteAsync(account.Id, CancellationToken.None);
        await _secrets.RemoveAsync(account.TokenRef, CancellationToken.None);

        // the cascade took every pair; nothing remains that could justify a held folder
        foreach (var tree in dyingPairs.Select(static p => p.LocalTreeKey).Distinct())
        {
            _grants.Release(tree);
        }
        // The stack resets to the pair list - recreating the Shell wholesale would tear down
        // native views the render thread may still be drawing (a fatal hwui abort). The list
        // finds no account and lands the user on the welcome screen itself.
        await _navigation.GoAsync(AppShell.PairListRoute, ct); // the ride home still belongs to the screen
    }

}
