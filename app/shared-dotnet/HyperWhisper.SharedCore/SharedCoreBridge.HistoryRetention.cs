using uniffi.hyperwhisper_core;

namespace HyperWhisper.SharedCore;

/// <summary>The unit of the history auto-delete value. Windows and Linux only offer days.</summary>
public enum PortableRetentionUnit
{
    Minutes,
    Hours,
    Days,
}

public static partial class SharedCoreBridge
{
    /// <summary>
    /// How far back the auto-delete cutoff lies, or null when nothing is ever due: auto-delete is
    /// off, or <paramref name="value"/> is below 1. A value above 100 years counts as 100 years. The
    /// core's <c>hw_stats::retention</c>, pinned by <c>shared-conformance/history-retention-vectors.json</c>.
    /// </summary>
    public static TimeSpan? HistoryRetentionSpan(bool enabled, PortableRetentionUnit unit, long value)
    {
        var seconds = HyperwhisperCoreMethods.HistoryRetentionSeconds(new HwRetentionPolicy(enabled, ToHw(unit), value));
        return seconds is { } s ? TimeSpan.FromSeconds(s) : null;
    }

    /// <summary>
    /// The auto-delete cutoff: a transcript created before it (strictly) is due. Null when nothing
    /// is due. <paramref name="now"/> is injected; the core has no clock.
    /// </summary>
    public static DateTimeOffset? HistoryRetentionCutoff(bool enabled, PortableRetentionUnit unit, long value, DateTimeOffset now) =>
        HistoryRetentionSpan(enabled, unit, value) is { } span ? now.ToUniversalTime() - span : null;

    /// <summary>The cutoff in epoch seconds, straight from the core (the vectors' form).</summary>
    public static double? HistoryRetentionCutoffEpochSeconds(bool enabled, PortableRetentionUnit unit, long value, double nowEpochSeconds) =>
        HyperwhisperCoreMethods.HistoryRetentionCutoff(new HwRetentionPolicy(enabled, ToHw(unit), value), nowEpochSeconds);

    /// <summary>Whether a transcript created at <paramref name="createdAtEpochSeconds"/> is due. Strict.</summary>
    public static bool HistoryRetentionIsDue(double createdAtEpochSeconds, double cutoffEpochSeconds) =>
        HyperwhisperCoreMethods.HistoryRetentionIsDue(createdAtEpochSeconds, cutoffEpochSeconds);

    /// <summary>Seconds in one <paramref name="unit"/>.</summary>
    public static long HistoryRetentionUnitSeconds(PortableRetentionUnit unit) =>
        HyperwhisperCoreMethods.HistoryRetentionUnitSeconds(ToHw(unit));

    /// <summary>The largest value <paramref name="unit"/> accepts: 100 years in that unit.</summary>
    public static long HistoryRetentionUnitMaximum(PortableRetentionUnit unit) =>
        HyperwhisperCoreMethods.HistoryRetentionUnitMaximum(ToHw(unit));

    /// <summary><paramref name="value"/> brought into 1 to the unit's maximum.</summary>
    public static long HistoryRetentionClampValue(PortableRetentionUnit unit, long value) =>
        HyperwhisperCoreMethods.HistoryRetentionClampValue(ToHw(unit), value);

    private static HwRetentionUnit ToHw(PortableRetentionUnit unit) => unit switch
    {
        PortableRetentionUnit.Minutes => HwRetentionUnit.Minutes,
        PortableRetentionUnit.Hours => HwRetentionUnit.Hours,
        _ => HwRetentionUnit.Days,
    };
}
