namespace FileFerry.App.Services;

/// <summary>
/// How far back the screens read the journal. The status chip, the details counters and the
/// conflict badge must summarize the same runs - one rule, one home.
/// </summary>
public static class RunWindow
{
    /// <summary>Runs per pair the shared summaries read.</summary>
    public const int Recent = 20;
}
