// RECORDING DURATION LIMIT
// The rules behind Settings -> Storage -> "Max recording duration": the two presets,
// the default, the hard ceiling, and the one-shot guard a live recording runs under.
// No UI, no settings file and no clock in here, so the boundaries can be tested.
// Live recording only: Transcribe File never reads it.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace HyperWhisper.Services;

/// <summary>The recording cap's numbers and the arithmetic on them, in seconds.</summary>
public static class RecordingDurationLimit
{
    /// <summary>The cap when nothing (or nothing usable) is stored: 20 minutes.</summary>
    public const int DefaultSeconds = 20 * 60;

    /// <summary>
    /// The longest cap any writer can set: 1 hour. Mirrored by the shared core's
    /// <c>WINDOWS_MAX_RECORDING_DURATION_CEILING_SECS</c>, which clamps a backup import.
    /// </summary>
    public const int CeilingSeconds = 60 * 60;

    /// <summary>What the picker offers. There is no "off" on Windows.</summary>
    public static IReadOnlyList<int> Presets { get; } = [DefaultSeconds, CeilingSeconds];

    /// <summary>
    /// A usable cap for any stored value. Below 1 (macOS's 0, "no limit") is the
    /// DEFAULT, not the ceiling; above the ceiling is the ceiling. Never "off".
    /// </summary>
    public static int Clamp(int seconds) =>
        seconds < 1 ? DefaultSeconds : Math.Min(seconds, CeilingSeconds);

    /// <summary>
    /// The picker's rows: the presets, with a cap that is not one of them (restored
    /// from a backup) in front, so the picker is never blank. As macOS does.
    /// </summary>
    public static IReadOnlyList<int> OptionsFor(int currentSeconds) =>
        Presets.Contains(currentSeconds) ? Presets : [currentSeconds, .. Presets];

    /// <summary>The cap in whole minutes, as the picker and the toast name it. At least 1, as on macOS.</summary>
    public static int WholeMinutes(int seconds) => Math.Max(1, seconds / 60);
}

/// <summary>
/// The cap one recording runs under. It is built when the recording starts and keeps
/// the limit it read then, so a settings change applies from the next recording.
/// </summary>
public sealed class RecordingDurationGuard
{
    private int _tripped;

    public RecordingDurationGuard(int configuredSeconds)
    {
        LimitSeconds = RecordingDurationLimit.Clamp(configuredSeconds);
    }

    public int LimitSeconds { get; }

    /// <summary>
    /// False once this guard's recording is over: <paramref name="current"/>, the live
    /// recording's guard, is then null or a later recording's.
    /// </summary>
    public bool IsCurrent(RecordingDurationGuard? current) => ReferenceEquals(this, current);

    /// <summary>
    /// True exactly once: the first time <paramref name="elapsed"/> is at or past the
    /// limit while this is the <paramref name="current"/> guard. Safe to call from
    /// overlapping timer ticks.
    /// </summary>
    public bool TryTrip(TimeSpan elapsed, RecordingDurationGuard? current) =>
        IsCurrent(current) && elapsed >= TimeSpan.FromSeconds(LimitSeconds) && Interlocked.Exchange(ref _tripped, 1) == 0;
}
