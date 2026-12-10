namespace FileFerry.Core.Domain;

/// <summary>
/// The one owner of the schedule-to-interval rule: the enum values are minutes, and anything
/// the picker never offered (a corrupted row, a future value, Manual) takes the default
/// heartbeat — WorkManager throws below its 15-minute floor, and the app never hands it one.
/// </summary>
public static class SyncScheduleMap
{
    /// <summary>WorkManager's lower bound, the schedule's resting heartbeat.</summary>
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Periodic interval of a schedule; undefined or <see cref="SyncSchedule.Manual"/>
    /// values fall back to <see cref="DefaultInterval"/>.
    /// </summary>
    public static TimeSpan ToInterval(SyncSchedule schedule) =>
        schedule != SyncSchedule.Manual && Enum.IsDefined(schedule)
            ? TimeSpan.FromMinutes((int)schedule)
            : DefaultInterval;
}
