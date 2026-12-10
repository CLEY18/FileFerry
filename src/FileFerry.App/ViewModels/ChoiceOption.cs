using FileFerry.App.Resources;
using FileFerry.Core.Domain;

namespace FileFerry.App.ViewModels;

/// <summary>
/// Schedule choice chip (add-pair wizard step 3 / settings screen): a <see cref="SyncSchedule"/> value + selected state.
/// </summary>
public sealed class ChoiceOption : OptionChip
{
    /// <summary>
    /// Creates the chip from a schedule value and a localized label.
    /// </summary>
    public ChoiceOption(SyncSchedule value, string label)
        : base(label) => Value = value;

    /// <summary>The schedule this chip selects.</summary>
    public SyncSchedule Value { get; }

    /// <summary>
    /// Labels of the known schedules (ordered from most to least frequent, per add-pair wizard step 3).
    /// </summary>
    public static IReadOnlyList<(SyncSchedule Value, string Label)> KnownSchedules() =>
    [
        (SyncSchedule.Every15Minutes, AppStrings.Schedule15),
        (SyncSchedule.Every30Minutes, AppStrings.Schedule30),
        (SyncSchedule.Hourly, AppStrings.Schedule60),
        (SyncSchedule.Manual, AppStrings.ScheduleManual),
    ];

    /// <summary>
    /// Position of a schedule in <see cref="KnownSchedules"/> (the mark of the current value
    /// in a choice dialog); −1 when the value is none of the known ones.
    /// </summary>
    public static int IndexOf(SyncSchedule value)
    {
        var known = KnownSchedules();
        for (var i = 0; i < known.Count; i++)
        {
            if (known[i].Value == value)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// The chip label of a schedule — one vocabulary for every screen (details, settings).
    /// A value outside the chips (only a stored config can reach it) answers by its own name:
    /// a label row never crashes on what it cannot name.
    /// </summary>
    public static string LabelOf(SyncSchedule value)
    {
        var i = IndexOf(value);
        return i >= 0 ? KnownSchedules()[i].Label : value.ToString();
    }
}
