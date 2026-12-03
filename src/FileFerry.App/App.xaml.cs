using FileFerry.App.Services;
using FileFerry.App.Theming;

namespace FileFerry.App;

/// <summary>
/// Application root: Shell stack and startup gate - first launch with no account
/// at all lands on the welcome screen; everything else goes to the pair list.
/// The boot pass itself lives in <see cref="StartupService"/>; the hook here is one-shot.
/// </summary>
public sealed partial class App : Application
{
    /// <summary>Shell.Loaded fires again on activity recreation; the boot pass belongs to the process.</summary>
    private static int _bootPassed;

    public App() => InitializeComponent();

    /// <summary>
    /// Window with the Shell stack (screen map); the MainPage setter is
    /// obsolete.NET 10.
    /// </summary>
    protected override Window CreateWindow(IActivationState? activationState)
    {
        // Theme is applied before the first render: token resources are already merged from App.xaml.
        var theme = MauiProgram.Application.Services.GetRequiredService<IThemeService>();
        AndroidAppBar.Attach(theme); // the app bar lives outside the resource tree: it repaints on the event
        theme.Initialize();
        var shell = new AppShell();
        shell.Loaded += async (_, _) =>
        {
            // one-shot: a re-fired Loaded must not sweep again, and above all must not run the
            // grant reconciliation a second time - it would revoke the tree the wizard picked
            // minutes ago and has not yet saved into a pair
            if (Interlocked.Exchange(ref _bootPassed, 1) == 0)
            {
                await MauiProgram.Application.Services.GetRequiredService<StartupService>().RunAsync();
            }
        };
        // (toolbar and status strip repaint with the stored palette from the shell's own
        // Loaded/Navigated wiring - see AppShell)
        return new Window(shell);
    }
}
