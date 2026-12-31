using System.Globalization;

namespace HyperWhisper.Linux;

internal enum LinuxMemoryLevel { Normal, Warning, Critical }

/// <summary>
/// Frees idle local models when the machine runs short of memory. The Linux side of macOS'
/// MemoryPressureMonitor and ModelResidencyRegistry, with the same policy: on a warning only speech
/// models that were idle for ten minutes, in distress every idle model with the text model. A model
/// in use is never touched. Linux raises no event for it, so the kernel's figures are read.
/// </summary>
internal sealed class LinuxMemoryPressure(
    Func<(string Meminfo, string? Pressure)> read,
    Func<TimeSpan, Task> freeSpeechModels,
    Func<Task> freeTextModel,
    Func<bool> inUse,
    TimeProvider? clock = null)
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(15);
    /// <summary>ModelResidencyRegistry.warningPressureSTTMinIdle.</summary>
    public static readonly TimeSpan WarningMinimumIdle = TimeSpan.FromMinutes(10);
    /// <summary>Distress that lasts does not take a model away again right after it was loaded for a dictation.</summary>
    public static readonly TimeSpan CriticalRepeat = TimeSpan.FromMinutes(5);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private DateTimeOffset? _freedAll;

    public static (string, string?) ReadKernel() => (File.ReadAllText("/proc/meminfo"),
        // Absent on a kernel without PSI.
        File.Exists("/proc/pressure/memory") ? File.ReadAllText("/proc/pressure/memory") : null);

    /// <summary>
    /// Free memory below 5% is distress and below 10% a warning. So is a tenth of the last ten
    /// seconds that all tasks, or some, spent waiting for memory (PSI "full" and "some").
    /// </summary>
    internal static LinuxMemoryLevel Classify(string meminfo, string? pressure)
    {
        var free = LinuxMemory.Read(meminfo, "MemAvailable") is { } available && LinuxMemory.Read(meminfo, "MemTotal") is > 0 and { } total
            ? (double)available / total : 1;
        if (free < 0.05 || Stalled(pressure, "full") >= 10) return LinuxMemoryLevel.Critical;
        return free < 0.10 || Stalled(pressure, "some") >= 10 ? LinuxMemoryLevel.Warning : LinuxMemoryLevel.Normal;
    }

    private static double Stalled(string? pressure, string line) => pressure?.Split('\n')
        .FirstOrDefault(item => item.StartsWith(line + " ", StringComparison.Ordinal))?.Split(' ')
        .FirstOrDefault(item => item.StartsWith("avg10=", StringComparison.Ordinal)) is { } field
        && double.TryParse(field["avg10=".Length..], NumberStyles.Float, CultureInfo.InvariantCulture, out var percent) ? percent : 0;

    /// <summary>One look. Never throws: a machine that cannot say frees nothing.</summary>
    public async Task<LinuxMemoryLevel> CheckAsync()
    {
        try
        {
            var (meminfo, pressure) = read();
            var level = Classify(meminfo, pressure);
            if (level == LinuxMemoryLevel.Normal) { _freedAll = null; return level; }
            // A recording needs its model in a moment, although nothing uses it yet.
            if (inUse()) return level;
            if (level == LinuxMemoryLevel.Warning) { await freeSpeechModels(WarningMinimumIdle); return level; }
            var now = _clock.GetUtcNow();
            if (now - _freedAll < CriticalRepeat) return level;
            _freedAll = now;
            await freeSpeechModels(TimeSpan.Zero);
            await freeTextModel();
            return level;
        }
        catch (Exception) { return LinuxMemoryLevel.Normal; }
    }
}
