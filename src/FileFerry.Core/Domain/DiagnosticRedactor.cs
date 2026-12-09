using System.Text.RegularExpressions;

namespace FileFerry.Core.Domain;

/// <summary>
/// The mask a raw diagnostic wears before it reaches the store: secrets must not survive a
/// sentence (AGENTS: tokens are never logged). Exception texts carry server URLs, and some of
/// those URLs are themselves credentials - one-time links, bearer headers, token parameters.
/// The dialog never shows this text anymore, so its road to disk is the one that must be safe.
/// </summary>
public static partial class DiagnosticRedactor
{
    /// <summary>
    /// Masks bearer credentials, token query values and one-time direct-download segments.
    /// Ordinary text passes untouched: the diagnostic must stay useful, not become decor.
    /// </summary>
    public static string Redact(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        text = BearerPattern().Replace(text, "$1***");
        text = TokenParamPattern().Replace(text, "$1***");
        return DirectLinkPattern().Replace(text, "$1***");
    }

    [GeneratedRegex(@"(?i)(bearer\s+)[A-Za-z0-9._~+/=-]{4,}")]
    private static partial Regex BearerPattern();

    [GeneratedRegex(@"(?i)(token=)[^&\s""']+")]
    private static partial Regex TokenParamPattern();

    [GeneratedRegex(@"(?i)(/direct/)[0-9A-Za-z_-]+")]
    private static partial Regex DirectLinkPattern();
}
