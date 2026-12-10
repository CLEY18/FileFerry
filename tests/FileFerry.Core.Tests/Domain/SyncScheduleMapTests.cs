using FileFerry.Core.Domain;

namespace FileFerry.Core.Tests.Domain;

/// <summary>
/// The single schedule-to-interval door: defined values are minutes, anything WorkManager
/// would reject (undefined, Manual) falls to the 15-minute floor instead of throwing.
/// </summary>
[Trait("Category", "Unit")]
public sealed class SyncScheduleMapTests
{
    [Theory]
    [InlineData(SyncSchedule.Every15Minutes, 15)]
    [InlineData(SyncSchedule.Every30Minutes, 30)]
    [InlineData(SyncSchedule.Hourly, 60)]
    public void DefinedSchedules_MapToTheirMinutes(SyncSchedule schedule, int minutes) =>
        Assert.Equal(TimeSpan.FromMinutes(minutes), SyncScheduleMap.ToInterval(schedule));

    [Theory]
    [InlineData(SyncSchedule.Manual)]
    [InlineData((SyncSchedule)7)]
    [InlineData((SyncSchedule)(-1))]
    public void UndefinedAndManual_TakeTheFloor_NotAThrow(SyncSchedule schedule) =>
        Assert.Equal(SyncScheduleMap.DefaultInterval, SyncScheduleMap.ToInterval(schedule));
}
