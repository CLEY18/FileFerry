using FileFerry.App.Resources;
using FileFerry.Core.Domain;

namespace FileFerry.App.Services;

/// <summary>
/// User-facing error line = a localized label rendered from <see cref="ErrorKind"/> (AppStrings,
/// the render-time phrase pattern) and nothing else: the raw diagnostic lives in the app issue
/// log (see <see cref="Diagnostics"/>), never on the screen. An unknown kind (a future enum
/// value on old resources) shows its own key — visible, not fatal.
/// </summary>
public static class ErrorUi
{
    /// <summary>The label of the error's kind, in the UI language.</summary>
    public static string Describe(SyncError error) =>
        AppStrings.GetByKey(error.PhraseKey(), error.Kind.ToString());
}
