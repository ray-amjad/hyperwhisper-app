// RECORDING DURATION LIMIT
// The rules behind Settings -> Storage -> "Max recording duration": the presets
// (20 minutes, 1 hour, 2 hours, Off, as on macOS), the default, the longest cap, and the one-shot guard a live recording runs under.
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
    /// The longest cap that is not Off: 2 hours. Mirrored by the shared core's
    /// <c>WINDOWS_MAX_RECORDING_DURATION_CEILING_SECS</c>, which clamps a backup import.
    /// </summary>
    public const int CeilingSeconds = 120 * 60;

    /// <summary>
    /// No limit: the recording runs until the user stops it. Only the picker writes it.
    /// The shared core drops a backup's 0, so an imported file cannot turn the cap off.
    /// </summary>
    public const int Off = 0;

    /// <summary>A recording shorter than this is a slip of the finger, as on macOS.</summary>
    internal static readonly TimeSpan Shortest = TimeSpan.FromSeconds(1);

    /// <summary>Whether a finished recording is dropped without a transcription or a History row.</summary>
    internal static bool IsTooShort(TimeSpan recorded) => recorded < Shortest;

    /// <summary>What the picker offers, in macOS's order.</summary>
    public static IReadOnlyList<int> Presets { get; } = [DefaultSeconds, 60 * 60, CeilingSeconds, Off];

    /// <summary>
    /// A usable cap for any stored value. 0 is Off, below 0 is the DEFAULT, and above
    /// the ceiling is the ceiling.
    /// </summary>
    public static int Clamp(int seconds) =>
        seconds < 0 ? DefaultSeconds : Math.Min(seconds, CeilingSeconds);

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

    /// <summary>The cap in seconds; <see cref="RecordingDurationLimit.Off"/> never trips.</summary>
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
        LimitSeconds != RecordingDurationLimit.Off && IsCurrent(current) && elapsed >= TimeSpan.FromSeconds(LimitSeconds) && Interlocked.Exchange(ref _tripped, 1) == 0;
}
