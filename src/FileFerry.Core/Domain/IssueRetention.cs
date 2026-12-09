namespace FileFerry.Core.Domain;

/// <summary>
/// The bounds of the two history rings (presentation data, both pruned on write): the app's
/// problem log and the sync journal the log screen reads. The numbers are product rules, named
/// once here - adapters quote them, SQL never invents its own.
/// </summary>
public static class IssueRetention
{
    /// <summary>An issue older than this is gone on the next write.</summary>
    public static readonly TimeSpan IssueMaxAge = TimeSpan.FromDays(14);

    /// <summary>No matter the age, only the freshest issues survive a write.</summary>
    public const int IssueKeep = 500;

    /// <summary>A journal event older than this is gone on the next run save.</summary>
    public static readonly TimeSpan SyncEventMaxAge = TimeSpan.FromDays(30);

    /// <summary>No matter the age, only the freshest events survive a run save.</summary>
    public const int SyncEventKeep = 2000;
}
