using FileFerry.Core.Domain;

namespace FileFerry.Core.Ports;

/// <summary>
/// The app's own problem log: what the safe dialogs no longer say, the store remembers -
/// redacted raw diagnostics with screen and time, read back newest-first by the log screen.
/// </summary>
public interface IAppIssueLog
{
    /// <summary>
    /// Record one problem. The message is expected pre-redacted
    /// (<see cref="DiagnosticRedactor.Redact"/>): the masking belongs to the voice that
    /// writes, not to every table.
    /// </summary>
    Task AppendAsync(AppIssue issue, CancellationToken ct);

    /// <summary>
    /// The freshest issues, newest first, at most <paramref name="limit"/>.
    /// </summary>
    Task<IReadOnlyList<AppIssue>> RecentAsync(int limit, CancellationToken ct);
}
