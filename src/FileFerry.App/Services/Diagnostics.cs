using FileFerry.Core.Domain;
using FileFerry.Core.Ports;

namespace FileFerry.App.Services;

/// <summary>
/// The two halves of every failure behind one seam: the user gets the prepared localized line
/// (since the safe-dialog decision of 09.12 no dialog carries raw text), the store gets the
/// redacted diagnostic. Writing is fire-and-forget and guarded to never throw — the witness
/// must not crash the catch it is serving.
/// </summary>
public sealed class Diagnostics(IAppIssueLog issues)
{
    /// <summary>
    /// The prepared label for a domain error; the error's raw diagnostic goes to this
    /// screen's issue rows on the same call, so a door cannot show-and-forget.
    /// </summary>
    public string Describe(string screen, SyncError error)
    {
        Note(screen, error.Message);
        return ErrorUi.Describe(error);
    }

    /// <summary>
    /// Notes an exception's text as this screen's problem; a textless exception signs by type.
    /// </summary>
    public void Note(string screen, Exception error) =>
        Note(screen, string.IsNullOrWhiteSpace(error.Message) ? error.GetType().Name : error.Message);

    /// <summary>
    /// Notes raw diagnostic text, masked on the way in; empty text has nothing to witness.
    /// </summary>
    public void Note(string screen, string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        _ = NoteAsync(screen, DiagnosticRedactor.Redact(message));
    }

    private async Task NoteAsync(string screen, string redacted)
    {
        try
        {
            await issues.AppendAsync(new AppIssue(DateTimeOffset.UtcNow, screen, redacted), CancellationToken.None);
        }
        catch (Exception ex)
        {
            // a failed witness is noted in the oldest voice and dropped: the user already has
            // the safe line, the store only missed its copy - never escalate onto the screen
            Android.Util.Log.Warn("FileFerry", $"issue log write failed ({ex.GetType().Name})");
        }
    }
}
