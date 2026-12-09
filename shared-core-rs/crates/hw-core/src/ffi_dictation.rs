//! UniFFI surface for the dictation coordinator (`hw_input::dictation`,
//! Rust-unification piece 13).
//!
//! Mirrors the leaf crate's records and enums so `hw-input` stays uniffi-free,
//! the same way `ffi_input` mirrors the push-to-talk machine. There is no
//! Rust-owned object: [`dictation_step`] takes the whole state record and
//! returns the next one plus the effects the head performs, in order. The head
//! keeps the state between events, or rebuilds it from its own live session.
//!
//! **`now_ms` must be a monotonic reading**, as for `ptt_step`.
//!
//! The vectors in `shared-conformance/dictation-flow-vectors.json` name events,
//! phases and effects by the wire names below ([`dictation_event_from_wire`],
//! [`dictation_effect_wire_name`], [`dictation_phase_wire_name`]), so every
//! head replays them through this binding without its own name table.

use hw_input::dictation as d;

#[derive(uniffi::Enum, Debug, Clone, Copy, PartialEq, Eq)]
pub enum HwDictationPhase {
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

#[derive(uniffi::Enum, Debug, Clone, Copy, PartialEq, Eq)]
pub enum HwDictationKind {
    Batch,
    Streaming,
}

/// Mirrors `dictation::DictationState`. See the leaf type for each field.
#[derive(uniffi::Record, Debug, Clone, PartialEq, Eq)]
pub struct HwDictationState {
    pub phase: HwDictationPhase,
    pub kind: HwDictationKind,
    pub toggle_held: bool,
    pub stream_lost: bool,
    pub stop_pending: bool,
    pub cancel_requested: bool,
    pub recording_started_ms: Option<u64>,
    pub post_process: bool,
    pub insert_text: bool,
    pub speech_check: bool,
}

/// Mirrors `dictation::DictationConfig`.
#[derive(uniffi::Record, Debug, Clone, PartialEq, Eq)]
pub struct HwDictationConfig {
    pub streaming_enabled: bool,
    pub sound_effects: bool,
    pub min_recording_ms: u64,
    pub post_process: bool,
    pub insert_text: bool,
    pub speech_check: bool,
}

#[derive(uniffi::Enum, Debug, Clone, Copy, PartialEq, Eq)]
pub enum HwDictationEvent {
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

#[derive(uniffi::Enum, Debug, Clone, Copy, PartialEq, Eq)]
pub enum HwDictationError {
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

/// One action the head performs. `ShowError` is the only one with a payload,
/// so it is a separate field rather than an enum with data: every head can
/// switch on `action` alone.
#[derive(uniffi::Enum, Debug, Clone, Copy, PartialEq, Eq)]
pub enum HwDictationAction {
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

#[derive(uniffi::Record, Debug, Clone, PartialEq, Eq)]
pub struct HwDictationEffect {
    pub action: HwDictationAction,
    /// Set exactly when `action` is `ShowError`.
    pub error: Option<HwDictationError>,
}

#[derive(uniffi::Record, Debug, Clone, PartialEq, Eq)]
pub struct HwDictationStep {
    pub state: HwDictationState,
    pub effects: Vec<HwDictationEffect>,
}

// ---------------------------------------------------------------------------
// Conversions
// ---------------------------------------------------------------------------

macro_rules! mirror_enum {
    ($hw:ident, $leaf:path, [$($v:ident),* $(,)?]) => {
        impl From<$hw> for $leaf {
            fn from(value: $hw) -> Self {
                use $leaf as L;
                match value { $($hw::$v => L::$v),* }
            }
        }
        impl From<$leaf> for $hw {
            fn from(value: $leaf) -> Self {
                use $leaf as L;
                match value { $(L::$v => $hw::$v),* }
            }
        }
    };
}

mirror_enum!(HwDictationPhase, d::DictationPhase, [
    Idle, Starting, Recording, Stopping, CheckingSpeech, Transcribing, PostProcessing,
    Inserting, Saving,
]);
mirror_enum!(HwDictationKind, d::DictationKind, [Batch, Streaming]);
mirror_enum!(HwDictationEvent, d::DictationEvent, [
    ToggleDown, ToggleUp, StreamingDown, CancelPressed, PttDown, PttUp, PttInterfered,
    ChangeModePressed, RecordingStarted, RecordingStartFailed, StartCancelled, LiveStreamEnded,
    DurationLimitReached, RecordingStopped, RecordingStopFailed, SpeechDetected, NoSpeechDetected,
    TranscriptionSucceeded, TranscriptionEmpty, TranscriptionFailed, TranscriptionCancelled,
    PostProcessSucceeded, PostProcessFailed, InsertFinished, HistorySaved, HistorySaveFailed,
    Cancelled,
]);
mirror_enum!(HwDictationError, d::DictationError, [
    BatchWhileStreamingStarting, BatchWhileStreaming, StreamingWhileBatch, StreamingDisabled,
    StartFailed, StopFailed, NoSpeech, TranscriptionFailed, HistorySaveFailed,
    RecordingDurationLimit, StreamingDurationLimit,
]);

impl From<HwDictationState> for d::DictationState {
    fn from(s: HwDictationState) -> Self {
        d::DictationState {
            phase: s.phase.into(),
            kind: s.kind.into(),
            toggle_held: s.toggle_held,
            stream_lost: s.stream_lost,
            stop_pending: s.stop_pending,
            cancel_requested: s.cancel_requested,
            recording_started_ms: s.recording_started_ms,
            post_process: s.post_process,
            insert_text: s.insert_text,
            speech_check: s.speech_check,
        }
    }
}

impl From<d::DictationState> for HwDictationState {
    fn from(s: d::DictationState) -> Self {
        HwDictationState {
            phase: s.phase.into(),
            kind: s.kind.into(),
            toggle_held: s.toggle_held,
            stream_lost: s.stream_lost,
            stop_pending: s.stop_pending,
            cancel_requested: s.cancel_requested,
            recording_started_ms: s.recording_started_ms,
            post_process: s.post_process,
            insert_text: s.insert_text,
            speech_check: s.speech_check,
        }
    }
}

impl From<HwDictationConfig> for d::DictationConfig {
    fn from(c: HwDictationConfig) -> Self {
        d::DictationConfig {
            streaming_enabled: c.streaming_enabled,
            sound_effects: c.sound_effects,
            min_recording_ms: c.min_recording_ms,
            post_process: c.post_process,
            insert_text: c.insert_text,
            speech_check: c.speech_check,
        }
    }
}

impl From<d::DictationEffect> for HwDictationEffect {
    fn from(e: d::DictationEffect) -> Self {
        use d::DictationEffect as E;
        use HwDictationAction as A;
        let action = match e {
            E::StartBatch => A::StartBatch,
            E::StartStreaming => A::StartStreaming,
            E::CancelStart => A::CancelStart,
            E::StopRecording => A::StopRecording,
            E::RequestCancel => A::RequestCancel,
            E::DiscardRecording => A::DiscardRecording,
            E::CheckSpeech => A::CheckSpeech,
            E::Transcribe => A::Transcribe,
            E::FinalizeStream => A::FinalizeStream,
            E::PostProcess => A::PostProcess,
            E::InsertRaw => A::InsertRaw,
            E::InsertPostProcessed => A::InsertPostProcessed,
            E::SaveCompleted => A::SaveCompleted,
            E::SaveFailed => A::SaveFailed,
            E::ShowCompleted => A::ShowCompleted,
            E::ShowError(error) => {
                return HwDictationEffect {
                    action: A::ShowError,
                    error: Some(error.into()),
                }
            }
            E::PlayStartSound => A::PlayStartSound,
            E::PlayStopSound => A::PlayStopSound,
            E::ResetPushToTalk => A::ResetPushToTalk,
            E::ChangeMode => A::ChangeMode,
        };
        HwDictationEffect {
            action,
            error: None,
        }
    }
}

impl From<HwDictationEffect> for d::DictationEffect {
    fn from(e: HwDictationEffect) -> Self {
        use d::DictationEffect as E;
        use HwDictationAction as A;
        match e.action {
            A::StartBatch => E::StartBatch,
            A::StartStreaming => E::StartStreaming,
            A::CancelStart => E::CancelStart,
            A::StopRecording => E::StopRecording,
            A::RequestCancel => E::RequestCancel,
            A::DiscardRecording => E::DiscardRecording,
            A::CheckSpeech => E::CheckSpeech,
            A::Transcribe => E::Transcribe,
            A::FinalizeStream => E::FinalizeStream,
            A::PostProcess => E::PostProcess,
            A::InsertRaw => E::InsertRaw,
            A::InsertPostProcessed => E::InsertPostProcessed,
            A::SaveCompleted => E::SaveCompleted,
            A::SaveFailed => E::SaveFailed,
            A::ShowCompleted => E::ShowCompleted,
            // A head never builds an error effect without its payload; an
            // absent one reads as the generic transcription failure.
            A::ShowError => E::ShowError(
                e.error
                    .map(Into::into)
                    .unwrap_or(d::DictationError::TranscriptionFailed),
            ),
            A::PlayStartSound => E::PlayStartSound,
            A::PlayStopSound => E::PlayStopSound,
            A::ResetPushToTalk => E::ResetPushToTalk,
            A::ChangeMode => E::ChangeMode,
        }
    }
}

// ---------------------------------------------------------------------------
// Exports
// ---------------------------------------------------------------------------

/// The resting state: `Idle`, nothing held.
#[uniffi::export]
pub fn dictation_initial_state() -> HwDictationState {
    d::DictationState::default().into()
}

/// The defaults the vectors assume: streaming on, sounds on, no minimum
/// length, no post-processing, insertion on, no speech check.
#[uniffi::export]
pub fn dictation_default_config() -> HwDictationConfig {
    let c = d::DictationConfig::default();
    HwDictationConfig {
        streaming_enabled: c.streaming_enabled,
        sound_effects: c.sound_effects,
        min_recording_ms: c.min_recording_ms,
        post_process: c.post_process,
        insert_text: c.insert_text,
        speech_check: c.speech_check,
    }
}

/// Advance the coordinator by one event. See `hw_input::dictation::step`.
#[uniffi::export]
pub fn dictation_step(
    state: HwDictationState,
    config: HwDictationConfig,
    event: HwDictationEvent,
    now_ms: u64,
) -> HwDictationStep {
    let out = d::step(&state.into(), &config.into(), event.into(), now_ms);
    HwDictationStep {
        state: out.state.into(),
        effects: out.effects.into_iter().map(Into::into).collect(),
    }
}

/// The event a vector names (`toggle_down`, `transcription_empty`, ...), or
/// `None` for an unknown name.
#[uniffi::export]
pub fn dictation_event_from_wire(name: String) -> Option<HwDictationEvent> {
    d::DictationEvent::from_wire(&name).map(Into::into)
}

/// The phase a vector names, or `None` for an unknown name.
#[uniffi::export]
pub fn dictation_phase_from_wire(name: String) -> Option<HwDictationPhase> {
    d::DictationPhase::from_wire(&name).map(Into::into)
}

/// A phase's wire name (`idle`, `post_processing`, ...).
#[uniffi::export]
pub fn dictation_phase_wire_name(phase: HwDictationPhase) -> String {
    d::DictationPhase::from(phase).wire_name().to_string()
}

/// An effect's wire name: `show_error:<error>` for errors, the action otherwise.
#[uniffi::export]
pub fn dictation_effect_wire_name(effect: HwDictationEffect) -> String {
    d::DictationEffect::from(effect).wire_name()
}
