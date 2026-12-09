namespace FileFerry.Core.Domain;

/// <summary>
/// One problem the app carried: when the dialog shows only the prepared safe line, the raw
/// diagnostic comes here - the time, the screen that hit it, the redacted English support
/// line (the same tongue the old on-screen tail kept). Storage is a ring: age and count
/// bounds live in <see cref="IssueRetention"/>.
/// </summary>
/// <param name="At">When it happened (wall clock at the catching site).</param>
/// <param name="Screen">Where it happened - the view model's own name.</param>
/// <param name="Message">Redacted raw diagnostic; never carries tokens or secrets.</param>
public sealed record AppIssue(DateTimeOffset At, string Screen, string Message);
