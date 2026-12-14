using uniffi.hyperwhisper_core;

namespace HyperWhisper.SharedCore;

/// <summary>Where one recording is in the silent-microphone rule (#2411). Mirrors the core's <c>HwMicSilencePhase</c>.</summary>
public enum PortableMicSilencePhase
{
    /// <summary>No recording is capturing. Blocks and ticks are ignored.</summary>
    Idle,

    /// <summary>Capture is about to start; the clock does not run yet.</summary>
    Pending,

    /// <summary>Capturing since <see cref="PortableMicSilenceState.Since"/>; nothing heard yet.</summary>
    Listening,

    /// <summary>A block was heard in this recording. Disarmed until the next start.</summary>
    Heard,
}

/// <summary>
/// The silent-microphone rule's whole state, a plain value the head keeps. <see cref="PendingHeard"/>
/// matters only in <see cref="PortableMicSilencePhase.Pending"/>, <see cref="Since"/> only in
/// <see cref="PortableMicSilencePhase.Listening"/> (monotonic seconds).
/// </summary>
public readonly record struct PortableMicSilenceState(
    PortableMicSilencePhase Phase,
    bool Warning,
    bool PendingHeard = false,
    double Since = 0)
{
    /// <summary>No recording, no warning.</summary>
    public static PortableMicSilenceState Idle => default;
}

public static partial class SharedCoreBridge
{
    /// <summary>A block whose peak is at least this many dBFS is "heard" (-60).</summary>
    public static double MicSilenceThresholdDbfs() => HyperwhisperCoreMethods.MicSilenceThresholdDbfs();

    /// <summary>How long capture runs with nothing heard before the warning shows (2 s).</summary>
    public static TimeSpan MicSilenceWarnAfter() =>
        TimeSpan.FromSeconds(HyperwhisperCoreMethods.MicSilenceWarnAfterSeconds());

    /// <summary>True when a block with this peak counts as sound. NaN never does.</summary>
    public static bool MicSilenceIsHeard(double peakDbfs) => HyperwhisperCoreMethods.MicSilenceIsHeard(peakDbfs);

    /// <summary>Capture is about to start; blocks may arrive before <see cref="MicSilenceStart"/>.</summary>
    public static PortableMicSilenceState MicSilenceListen(PortableMicSilenceState state) =>
        Step(state, new HwMicSilenceEvent.Listen());

    /// <summary>Capture has really started at <paramref name="now"/> (monotonic).</summary>
    public static PortableMicSilenceState MicSilenceStart(PortableMicSilenceState state, TimeSpan now) =>
        Step(state, new HwMicSilenceEvent.Start(now.TotalSeconds));

    /// <summary>One captured block's peak, in dBFS, arrived at <paramref name="now"/>.</summary>
    public static PortableMicSilenceState MicSilenceBlock(PortableMicSilenceState state, double peakDbfs, TimeSpan now) =>
        Step(state, new HwMicSilenceEvent.Block(peakDbfs, now.TotalSeconds));

    /// <summary>The clock moved on to <paramref name="now"/>, with or without blocks.</summary>
    public static PortableMicSilenceState MicSilenceTick(PortableMicSilenceState state, TimeSpan now) =>
        Step(state, new HwMicSilenceEvent.Tick(now.TotalSeconds));

    /// <summary>The recording stopped, was cancelled or failed.</summary>
    public static PortableMicSilenceState MicSilenceStop(PortableMicSilenceState state) =>
        Step(state, new HwMicSilenceEvent.Stop());

    /// <summary>
    /// How many samples of a recording to keep so it ends 0.3 s after the last 50 ms window loud
    /// enough to be speech, never less than 1.1 s (#1503). The core's
    /// <c>hw_audio::trailing_silence_trim_point_from_windows</c>, pinned by
    /// <c>shared-conformance/silence-trim-vectors.json</c>.
    /// </summary>
    public static long TrailingSilenceTrimPoint(ReadOnlySpan<double> windowRms, long sampleCount, int sampleRate)
    {
        if (sampleCount < 0 || sampleRate <= 0) return sampleCount;
        var keep = HyperwhisperCoreMethods.AudioTrailingSilenceTrimPointFromWindows(
            [.. windowRms], (ulong)sampleCount, (uint)sampleRate);
        return checked((long)keep);
    }

    /// <summary>The trim point measured from the samples themselves (whole 50 ms windows).</summary>
    public static int TrailingSilenceTrimPoint(ReadOnlySpan<float> samples, int sampleRate)
    {
        if (sampleRate <= 0) return samples.Length;
        var keep = HyperwhisperCoreMethods.AudioTrailingSilenceTrimPoint([.. samples], (uint)sampleRate);
        return checked((int)keep);
    }

    private static PortableMicSilenceState Step(PortableMicSilenceState state, HwMicSilenceEvent @event) =>
        FromHw(HyperwhisperCoreMethods.MicSilenceStep(ToHw(state), @event));

    private static HwMicSilenceState ToHw(PortableMicSilenceState state)
    {
        HwMicSilencePhase phase = state.Phase switch
        {
            PortableMicSilencePhase.Pending => new HwMicSilencePhase.Pending(state.PendingHeard),
            PortableMicSilencePhase.Listening => new HwMicSilencePhase.Listening(state.Since),
            PortableMicSilencePhase.Heard => new HwMicSilencePhase.Heard(),
            _ => new HwMicSilencePhase.Idle(),
        };
        return new HwMicSilenceState(phase, state.Warning);
    }

    private static PortableMicSilenceState FromHw(HwMicSilenceState state) => state.@phase switch
    {
        HwMicSilencePhase.Pending pending => new(PortableMicSilencePhase.Pending, state.@warning, PendingHeard: pending.@heard),
        HwMicSilencePhase.Listening listening => new(PortableMicSilencePhase.Listening, state.@warning, Since: listening.@since),
        HwMicSilencePhase.Heard => new(PortableMicSilencePhase.Heard, state.@warning),
        _ => new(PortableMicSilencePhase.Idle, state.@warning),
    };
}
