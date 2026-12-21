using uniffi.hyperwhisper_core;

namespace HyperWhisper.SharedCore;

// The dictation coordinator (Rust-unification piece 13): hw_input::dictation, pinned by
// shared-conformance/dictation-flow-vectors.json. Rust decides what a press or an outcome
// means in each phase; the head performs the effects and reports the outcomes. These public
// mirrors exist because the generated types are internal. Every enum lists its members in
// the generated order, so the casts below are exact.

/// <summary>Where a dictation is. <see cref="Idle"/> is the only resting phase.</summary>
public enum DictationPhase
{
    Idle,
    Starting,
    Recording,
    Stopping,
    CheckingSpeech,
    Transcribing,
    PostProcessing,
    Inserting,
    Saving,
}

public enum DictationKind
{
    Batch,
    Streaming,
}

/// <summary>An input from the user, or the outcome of an effect the head performed.</summary>
public enum DictationEvent
{
    ToggleDown,
    ToggleUp,
    StreamingDown,
    CancelPressed,
    PttDown,
    PttUp,
    PttInterfered,
    ChangeModePressed,
    RecordingStarted,
    RecordingStartFailed,
    StartCancelled,
    LiveStreamEnded,
    DurationLimitReached,
    RecordingStopped,
    RecordingStopFailed,
    SpeechDetected,
    NoSpeechDetected,
    TranscriptionSucceeded,
    TranscriptionEmpty,
    TranscriptionFailed,
    TranscriptionCancelled,
    PostProcessSucceeded,
    PostProcessFailed,
    InsertFinished,
    HistorySaved,
    HistorySaveFailed,
    Cancelled,
}

/// <summary>What the user is told went wrong. The head owns the wording.</summary>
public enum DictationError
{
    BatchWhileStreamingStarting,
    BatchWhileStreaming,
    StreamingWhileBatch,
    StreamingDisabled,
    StartFailed,
    StopFailed,
    NoSpeech,
    TranscriptionFailed,
    HistorySaveFailed,
    RecordingDurationLimit,
    StreamingDurationLimit,
}

/// <summary>One thing the head does. Only <see cref="ShowError"/> carries an error.</summary>
public enum DictationAction
{
    StartBatch,
    StartStreaming,
    CancelStart,
    StopRecording,
    RequestCancel,
    DiscardRecording,
    CheckSpeech,
    Transcribe,
    FinalizeStream,
    PostProcess,
    InsertRaw,
    InsertPostProcessed,
    SaveCompleted,
    SaveFailed,
    ShowCompleted,
    ShowError,
    PlayStartSound,
    PlayStopSound,
    ResetPushToTalk,
    ChangeMode,
}

public readonly record struct DictationEffect(DictationAction Action, DictationError? Error = null);

/// <summary>Everything the coordinator remembers between events (see hw_input::dictation).</summary>
public sealed record DictationState(
    DictationPhase Phase = DictationPhase.Idle,
    DictationKind Kind = DictationKind.Batch,
    bool ToggleHeld = false,
    bool StreamLost = false,
    bool StopPending = false,
    ulong? RecordingStartedMs = null,
    bool PostProcess = false,
    bool InsertText = false,
    bool SpeechCheck = false,
    bool CancelRequested = false)
{
    public static DictationState Idle { get; } = new();
}

/// <summary>The settings the coordinator reads. The last three are frozen into a session at its start.</summary>
public sealed record DictationConfig(
    bool StreamingEnabled = true,
    bool SoundEffects = true,
    ulong MinRecordingMs = 0,
    bool PostProcess = false,
    bool InsertText = true,
    bool SpeechCheck = false);

public sealed record DictationStepResult(DictationState State, IReadOnlyList<DictationEffect> Effects)
{
    public bool Has(DictationAction action) => Effects.Any(effect => effect.Action == action);

    /// <summary>The error a <see cref="DictationAction.ShowError"/> effect names, or null.</summary>
    public DictationError? Error => Effects.FirstOrDefault(effect => effect.Action == DictationAction.ShowError).Error;
}

public static partial class SharedCoreBridge
{
    /// <summary>Advances the dictation coordinator by one event. Pure; <paramref name="nowMs"/> is monotonic.</summary>
    public static DictationStepResult DictationStep(
        DictationState state, DictationConfig config, DictationEvent dictationEvent, ulong nowMs = 0)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(config);
        var step = HyperwhisperCoreMethods.DictationStep(ToHw(state), ToHw(config), (HwDictationEvent)(int)dictationEvent, nowMs);
        return new DictationStepResult(
            FromHw(step.@state),
            step.@effects.Select(FromHw).ToList());
    }

    /// <summary>The event a vector row names (<c>toggle_down</c>, ...), or null.</summary>
    public static DictationEvent? DictationEventFromWire(string name) =>
        HyperwhisperCoreMethods.DictationEventFromWire(name) is { } value ? (DictationEvent)(int)value : null;

    /// <summary>The phase a vector row names (<c>post_processing</c>, ...), or null.</summary>
    public static DictationPhase? DictationPhaseFromWire(string name) =>
        HyperwhisperCoreMethods.DictationPhaseFromWire(name) is { } value ? (DictationPhase)(int)value : null;

    public static string DictationPhaseWireName(DictationPhase phase) =>
        HyperwhisperCoreMethods.DictationPhaseWireName((HwDictationPhase)(int)phase);

    /// <summary><c>show_error:&lt;error&gt;</c> for errors, the action's wire name otherwise.</summary>
    public static string DictationEffectWireName(DictationEffect effect) =>
        HyperwhisperCoreMethods.DictationEffectWireName(new HwDictationEffect(
            (HwDictationAction)(int)effect.Action,
            effect.Error is { } error ? (HwDictationError)(int)error : null));

    /// <summary>The core's defaults, which the vectors assume.</summary>
    public static DictationConfig DictationDefaultConfig()
    {
        var config = HyperwhisperCoreMethods.DictationDefaultConfig();
        return new DictationConfig(
            config.@streamingEnabled, config.@soundEffects, config.@minRecordingMs,
            config.@postProcess, config.@insertText, config.@speechCheck);
    }

    private static HwDictationState ToHw(DictationState state) => new(
        (HwDictationPhase)(int)state.Phase,
        (HwDictationKind)(int)state.Kind,
        state.ToggleHeld,
        state.StreamLost,
        state.StopPending,
        state.CancelRequested,
        state.RecordingStartedMs,
        state.PostProcess,
        state.InsertText,
        state.SpeechCheck);

    private static DictationState FromHw(HwDictationState state) => new(
        (DictationPhase)(int)state.@phase,
        (DictationKind)(int)state.@kind,
        state.@toggleHeld,
        state.@streamLost,
        state.@stopPending,
        state.@recordingStartedMs,
        state.@postProcess,
        state.@insertText,
        state.@speechCheck,
        state.@cancelRequested);

    private static HwDictationConfig ToHw(DictationConfig config) => new(
        config.StreamingEnabled,
        config.SoundEffects,
        config.MinRecordingMs,
        config.PostProcess,
        config.InsertText,
        config.SpeechCheck);

    private static DictationEffect FromHw(HwDictationEffect effect) => new(
        (DictationAction)(int)effect.@action,
        effect.@error is { } error ? (DictationError)(int)error : null);
}
