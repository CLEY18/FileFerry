using FileFerry.App.Theming;

namespace FileFerry.App.ViewModels;

/// <summary>
/// Settings screen theme segment chip: a <see cref="ThemeMode"/> palette (NC/Dynamic).
/// </summary>
public sealed class ThemeChip : OptionChip
{
    /// <summary>Creates the chip for one palette mode.</summary>
    public ThemeChip(ThemeMode value, string label)
        : base(label) => Value = value;

    /// <summary>The mode this chip selects.</summary>
    public ThemeMode Value { get; }
}
