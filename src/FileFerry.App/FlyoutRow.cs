using System.ComponentModel;
using FileFerry.App.Theming;

namespace FileFerry.App;

/// <summary>
/// Drawer row of the flyout template. A VisualStateManager setter freezes one palette at load,
/// so the selected row paints itself from the live Selected token instead: the theme stamp and
/// the shell's navigation both re-resolve it, and the drawer retints with the whole app.
/// </summary>
public sealed class FlyoutRow : Grid
{
    private Shell? _watchedShell;

    public FlyoutRow()
    {
        Loaded += OnAttached;
        Unloaded += OnDetached;
        BindingContextChanged += (_, _) => Repaint();
    }

    private void OnThemeStamp(object? sender, PropertyChangedEventArgs e) => Repaint();

    private void OnAttached(object? sender, EventArgs e)
    {
        // one stamp hook per living row: the singleton must not outlive the drawer that built it
        ThemeState.Instance.PropertyChanged -= OnThemeStamp;
        ThemeState.Instance.PropertyChanged += OnThemeStamp;

        var shell = Shell.Current;
        if (shell is not null && !ReferenceEquals(_watchedShell, shell))
        {
            ReleaseShell();
            shell.Navigated += OnNavigated;
            _watchedShell = shell;
        }

        Repaint();
    }

    private void OnDetached(object? sender, EventArgs e)
    {
        ThemeState.Instance.PropertyChanged -= OnThemeStamp;
        ReleaseShell();
    }

    private void OnNavigated(object? sender, ShellNavigatedEventArgs e) => Repaint();

    private void ReleaseShell()
    {
        if (_watchedShell is { } shell)
        {
            shell.Navigated -= OnNavigated;
            _watchedShell = null;
        }
    }

    private void Repaint()
    {
        var selected = BindingContext is ShellItem item && ReferenceEquals(Shell.Current?.CurrentItem, item);
        var paint = selected
            && Application.Current?.Resources.TryGetValue("Selected", out var token) is true && token is Color color
                ? color
                : Colors.Transparent;
        BackgroundColor = paint;
    }
}
