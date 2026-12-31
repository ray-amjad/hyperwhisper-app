using HyperWhisper.SharedCore;

namespace HyperWhisper.Services.AppShell;

/// <summary>
/// How long recordings are kept, and how often the app looks for old ones. The units and the
/// intervals are macOS's. The cutoff itself is the shared core's.
/// </summary>
public static class AutoDeletePlan
{
    /// <summary>A year in each unit, the limit Windows always had for days.</summary>
    private const int MaximumDays = 365;

    public static PortableRetentionUnit UnitFrom(string? stored) => stored switch
    {
        "minutes" => PortableRetentionUnit.Minutes,
        "hours" => PortableRetentionUnit.Hours,
        _ => PortableRetentionUnit.Days,
    };

    public static string Stored(PortableRetentionUnit unit) => unit switch
    {
        PortableRetentionUnit.Minutes => "minutes",
        PortableRetentionUnit.Hours => "hours",
        _ => "days",
    };

    public static int Clamp(PortableRetentionUnit unit, int value) =>
        Math.Clamp(value, 1, MaximumDays * PerDay(unit));

    /// <summary>
    /// The same time in whole days, rounded up. Older versions and their backups only know days, and
    /// may not delete a recording sooner than the user asked for.
    /// </summary>
    public static int WholeDays(PortableRetentionUnit unit, int value) =>
        (Clamp(unit, value) + PerDay(unit) - 1) / PerDay(unit);

    /// <summary>
    /// The time a backup asks for, or null when it has none. Its unit and value count only
    /// together, and only for minutes and hours: an older backup has whole days alone.
    /// </summary>
    public static (PortableRetentionUnit Unit, int Value)? FromBackup(int? wholeDays, string? unit, int? value)
    {
        if (value is { } number && UnitFrom(unit) is var stored and not PortableRetentionUnit.Days)
            return (stored, number);
        return wholeDays is { } days ? (PortableRetentionUnit.Days, days) : null;
    }

    /// <summary>The time between two checks.</summary>
    public static TimeSpan Interval(PortableRetentionUnit unit) => unit switch
    {
        PortableRetentionUnit.Minutes => TimeSpan.FromMinutes(1),
        PortableRetentionUnit.Hours => TimeSpan.FromMinutes(5),
        _ => TimeSpan.FromHours(1),
    };

    private static int PerDay(PortableRetentionUnit unit) => unit switch
    {
        PortableRetentionUnit.Minutes => 24 * 60,
        PortableRetentionUnit.Hours => 24,
        _ => 1,
    };
}
