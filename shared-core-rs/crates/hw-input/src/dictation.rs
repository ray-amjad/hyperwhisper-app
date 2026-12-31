//! The dictation coordinator, as a pure step function.
//!
//! One dictation is: a hotkey or push-to-talk press starts a recording, a second
//! press (or the release) stops it, the audio is optionally checked for speech,
//! transcribed (or a live stream is finalised), optionally post-processed,
//! inserted into the focused app and saved to history. Every head used to run
//! that flow in its own code, with its own answers to "what does a second press
//! do while transcribing?" and "what happens to a result that lands after
//! Cancel?".
//!
//! [`step`] owns those answers. It takes the whole [`DictationState`], one
//! [`DictationEvent`] and a monotonic `now_ms`, and returns the next state plus
//! the [`DictationEffect`]s the head must perform, in order. The head performs
//! them (it records, transcribes, pastes, writes its store, plays its sounds)
//! and feeds each outcome back as the next event. There is no I/O, no thread
//! and no clock in here.
//!
//! Rules that hold for every phase:
//! - An outcome event that does not belong to the current phase (a transcript
//!   that arrives after Cancel, a second `insert_finished`) is ignored: no state
//!   change and no effect. That is what makes a late result unable to paste.
//! - `change_mode_pressed` always asks the head to switch mode. A session keeps
//!   the post-processing, insertion and speech-check choices frozen when it
//!   started, so a switch mid-flow applies to the next dictation.
//! - Text never passes through here: `insert_raw` / `insert_post_processed` say
//!   WHICH text the head inserts.

/// Where a dictation is in its life. `Idle` is the only resting phase.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub enum DictationPhase {
    #[default]
    Idle,
    /// A start was requested; the recorder or the live connection is opening.
    Starting,
    /// Audio is being captured (batch) or streamed (live).
    Recording,
    /// The recorder is being stopped.
    Stopping,
    /// The captured audio is being checked for speech before it is sent.
    CheckingSpeech,
    /// The audio is being transcribed, or the live stream finalised.
    Transcribing,
    PostProcessing,
    /// The text is being delivered to the focused app.
    Inserting,
    /// The history row is being written.
    Saving,
}

impl DictationPhase {
    /// Stopping through Saving: the recording is over and its result is in flight.
    pub fn is_processing(self) -> bool {
        matches!(
            self,
            DictationPhase::Stopping
                | DictationPhase::CheckingSpeech
                | DictationPhase::Transcribing
                | DictationPhase::PostProcessing
                | DictationPhase::Inserting
                | DictationPhase::Saving
        )
    }
}

/// Batch records a file and transcribes it after the stop; streaming sends the
/// audio live and finalises the stream after the stop.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub enum DictationKind {
    #[default]
    Batch,
    Streaming,
}

/// Everything the coordinator remembers between events. The head keeps it and
/// hands it back on the next call (or rebuilds it from its own live session:
/// every field is something a head can observe).
#[derive(Debug, Clone, PartialEq, Eq, Default)]
pub struct DictationState {
    pub phase: DictationPhase,
    /// The kind of the current session. Meaningless while `Idle`.
    pub kind: DictationKind,
    /// The toggle hotkey is held down. Push-to-talk events are ignored while it
    /// is, so the two shortcuts cannot fight over one recording, and a second
    /// `toggle_down` is auto-repeat. A head whose hotkey has no key-up event
    /// must send `toggle_up` right after each `toggle_down`.
    pub toggle_held: bool,
    /// A live stream's worker ended on its own (connection lost, provider
    /// closed it) while the session is still held in `Recording`.
    pub stream_lost: bool,
    /// A stop arrived while the batch recording was still `Starting`; it is
    /// honoured as soon as the recording starts.
    pub stop_pending: bool,
    /// The user cancelled while the start was opening or the result was in
    /// flight, and the head has not reported `cancelled` yet. Until it does, no
    /// outcome may move the session on, so a late result can never paste.
    pub cancel_requested: bool,
    /// `now_ms` of `recording_started`, for the minimum-length rule.
    pub recording_started_ms: Option<u64>,
    /// Frozen at the start: this session's mode post-processes its text.
    pub post_process: bool,
    /// Frozen at the start: this session delivers its text to the focused app.
    pub insert_text: bool,
    /// Frozen at the start: this session checks for speech before sending.
    pub speech_check: bool,
}

/// The head's settings that the coordinator reads. The last three are copied
/// into the state when a session starts.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct DictationConfig {
    pub streaming_enabled: bool,
    pub sound_effects: bool,
    /// A batch recording shorter than this is discarded at the stop, silently.
    /// `0` turns the rule off.
    pub min_recording_ms: u64,
    pub post_process: bool,
    pub insert_text: bool,
    pub speech_check: bool,
}

impl Default for DictationConfig {
    fn default() -> Self {
        DictationConfig {
            streaming_enabled: true,
            sound_effects: true,
            min_recording_ms: 0,
            post_process: false,
            insert_text: true,
            speech_check: false,
        }
    }
}

/// What happened: an input from the user, or the outcome of an effect.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum DictationEvent {
    // --- input ---
    ToggleDown,
    ToggleUp,
    StreamingDown,
    /// The cancel shortcut, the session Escape, or the overlay's cancel.
    CancelPressed,
    PttDown,
    PttUp,
    /// Another key joined the push-to-talk chord: the user is typing a shortcut.
    PttInterfered,
    ChangeModePressed,
    // --- outcomes ---
    RecordingStarted,
    RecordingStartFailed,
    /// A `cancel_start` took effect: the start returned without a session.
    StartCancelled,
    /// The live stream's worker ended by itself while the session is held.
    LiveStreamEnded,
    /// The head's safety timer for one recording fired.
    DurationLimitReached,
    RecordingStopped,
    RecordingStopFailed,
    SpeechDetected,
    NoSpeechDetected,
    /// The transcriber (or the live stream) returned non-blank text.
    TranscriptionSucceeded,
    /// The transcriber returned nothing, or only whitespace.
    TranscriptionEmpty,
    TranscriptionFailed,
    /// The transcriber itself reported a cancellation.
    TranscriptionCancelled,
    PostProcessSucceeded,
    /// Post-processing failed, was skipped or returned nothing.
    PostProcessFailed,
    /// Delivery finished, pasted or not: a failed paste never fails a dictation.
    InsertFinished,
    HistorySaved,
    HistorySaveFailed,
    /// A `request_cancel` took effect: the session is over.
    Cancelled,
}

/// Something the user is told went wrong. The head owns the wording.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum DictationError {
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

/// One thing the head must do, in list order.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum DictationEffect {
    StartBatch,
    StartStreaming,
    /// Abort a start that is still opening (a live connection).
    CancelStart,
    StopRecording,
    /// End the session now: stop capture or abort the work in flight. The head
    /// may confirm with the user first, but only while `Recording`; once the
    /// work is in flight (Stopping to Inserting) it MUST report `cancelled`,
    /// even when there was nothing left to abort, because every outcome waits
    /// for it.
    RequestCancel,
    /// Throw the recording away: its audio and any processing history row.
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
    ShowError(DictationError),
    PlayStartSound,
    PlayStopSound,
    ResetPushToTalk,
    ChangeMode,
}

/// The result of one [`step`].
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct DictationStep {
    pub state: DictationState,
    pub effects: Vec<DictationEffect>,
}

/// Advance the coordinator by one event. Pure: the same input always gives the
/// same output. `now_ms` must be monotonic.
pub fn step(
    state: &DictationState,
    config: &DictationConfig,
    event: DictationEvent,
    now_ms: u64,
) -> DictationStep {
    use DictationEffect as E;
    use DictationEvent as Ev;
    use DictationPhase as P;

    let mut next = state.clone();
    let mut effects = Vec::new();

    // Key state first, so every phase sees the same toggle_held.
    match event {
        // Auto-repeat of a held toggle key is not a second press.
        Ev::ToggleDown if state.toggle_held => return DictationStep { state: next, effects },
        Ev::ToggleDown => next.toggle_held = true,
        Ev::ToggleUp => {
            next.toggle_held = false;
            return DictationStep { state: next, effects };
        }
        Ev::ChangeModePressed => {
            effects.push(E::ChangeMode);
            return DictationStep { state: next, effects };
        }
        _ => {}
    }

    let streaming = state.kind == DictationKind::Streaming;

    // A cancel is on its way: outcomes wait for `cancelled`. Delivery that
    // already finished is the exception (below): the text is out, so it is saved.
    if state.cancel_requested
        && matches!(
            state.phase,
            P::Stopping | P::CheckingSpeech | P::Transcribing | P::PostProcessing
        )
        && is_outcome(event)
    {
        return DictationStep { state: next, effects };
    }

    match (state.phase, event) {
        // ------------------------------------------------------------ Idle
        (P::Idle, Ev::ToggleDown) => begin(&mut next, config, DictationKind::Batch, &mut effects),
        (P::Idle, Ev::PttDown) if !state.toggle_held => {
            begin(&mut next, config, DictationKind::Batch, &mut effects)
        }
        (P::Idle, Ev::StreamingDown) => {
            if config.streaming_enabled {
                begin(&mut next, config, DictationKind::Streaming, &mut effects)
            } else {
                effects.push(E::ShowError(DictationError::StreamingDisabled))
            }
        }

        // -------------------------------------------------------- Starting
        (P::Starting, Ev::RecordingStarted) if state.cancel_requested => {
            // The start won the race with its cancel: end the session now.
            next.phase = P::Recording;
            next.recording_started_ms = Some(now_ms);
            next.stop_pending = false;
            next.cancel_requested = false;
            effects.push(E::RequestCancel);
        }
        (P::Starting, Ev::RecordingStarted) => {
            next.phase = P::Recording;
            next.recording_started_ms = Some(now_ms);
            next.stream_lost = false;
            if config.sound_effects {
                effects.push(E::PlayStartSound);
            }
            if state.stop_pending {
                next.stop_pending = false;
                stop(&mut next, config, now_ms, &mut effects);
            }
        }
        (P::Starting, Ev::RecordingStartFailed) => {
            reset(&mut next);
            effects.push(E::ShowError(DictationError::StartFailed));
            effects.push(E::ResetPushToTalk);
        }
        (P::Starting, Ev::StartCancelled) => {
            reset(&mut next);
            effects.push(E::ResetPushToTalk);
        }
        (P::Starting, Ev::CancelPressed) => {
            next.cancel_requested = true;
            effects.push(E::CancelStart);
        }
        (P::Starting, Ev::StreamingDown) if streaming => {
            next.cancel_requested = true;
            effects.push(E::CancelStart);
        }
        (P::Starting, Ev::StreamingDown) => {
            effects.push(E::ShowError(DictationError::StreamingWhileBatch))
        }
        (P::Starting, Ev::ToggleDown) if streaming => {
            effects.push(E::ShowError(DictationError::BatchWhileStreamingStarting))
        }
        (P::Starting, Ev::PttDown) if streaming => {
            effects.push(E::ResetPushToTalk);
            effects.push(E::ShowError(DictationError::BatchWhileStreamingStarting));
        }
        // A second press, or the release, while a batch start is still opening:
        // stop as soon as it is open instead of leaving it recording.
        (P::Starting, Ev::ToggleDown) => next.stop_pending = true,
        (P::Starting, Ev::PttUp) if !streaming && !state.toggle_held => next.stop_pending = true,
        (P::Starting, Ev::PttDown) => effects.push(E::ResetPushToTalk),

        // ------------------------------------------------------- Recording
        (P::Recording, Ev::ToggleDown) if streaming => {
            effects.push(E::ShowError(DictationError::BatchWhileStreaming))
        }
        (P::Recording, Ev::ToggleDown) => stop(&mut next, config, now_ms, &mut effects),
        (P::Recording, Ev::StreamingDown) if streaming => {
            stop(&mut next, config, now_ms, &mut effects)
        }
        (P::Recording, Ev::StreamingDown) => {
            effects.push(E::ShowError(DictationError::StreamingWhileBatch))
        }
        (P::Recording, Ev::PttUp) if !streaming && !state.toggle_held => {
            stop(&mut next, config, now_ms, &mut effects)
        }
        (P::Recording, Ev::PttInterfered) if !streaming && !state.toggle_held => {
            effects.push(E::RequestCancel)
        }
        (P::Recording, Ev::LiveStreamEnded) if streaming => {
            next.stream_lost = true;
            stop(&mut next, config, now_ms, &mut effects);
        }
        (P::Recording, Ev::DurationLimitReached) => {
            if !state.stream_lost {
                effects.push(E::ShowError(if streaming {
                    DictationError::StreamingDurationLimit
                } else {
                    DictationError::RecordingDurationLimit
                }));
            }
            next.recording_started_ms = None;
            stop_now(&mut next, config, &mut effects);
        }

        // ------------------------------------------------------ processing
        (P::Stopping, Ev::RecordingStopped) => {
            if state.speech_check && !streaming {
                next.phase = P::CheckingSpeech;
                effects.push(E::CheckSpeech);
            } else {
                transcribe(&mut next, &mut effects);
            }
        }
        // The recorder failed while stopping, or on its own mid-recording (a
        // device unplugged): whatever it captured is unusable.
        (P::Stopping | P::Recording, Ev::RecordingStopFailed) => {
            reset(&mut next);
            effects.push(E::DiscardRecording);
            effects.push(E::ShowError(DictationError::StopFailed));
            effects.push(E::ResetPushToTalk);
        }
        (P::CheckingSpeech, Ev::SpeechDetected) => transcribe(&mut next, &mut effects),
        (P::CheckingSpeech, Ev::NoSpeechDetected) => {
            reset(&mut next);
            effects.push(E::DiscardRecording);
            effects.push(E::ShowError(DictationError::NoSpeech));
        }
        (P::Transcribing, Ev::TranscriptionSucceeded) => {
            if state.post_process {
                next.phase = P::PostProcessing;
                effects.push(E::PostProcess);
            } else {
                deliver(&mut next, E::InsertRaw, &mut effects);
            }
        }
        (P::Transcribing, Ev::TranscriptionEmpty) => {
            reset(&mut next);
            effects.push(E::SaveFailed);
            effects.push(E::ShowError(DictationError::NoSpeech));
        }
        (P::Transcribing, Ev::TranscriptionFailed) => {
            reset(&mut next);
            effects.push(E::SaveFailed);
            effects.push(E::ShowError(DictationError::TranscriptionFailed));
        }
        (P::Transcribing, Ev::TranscriptionCancelled) => {
            reset(&mut next);
            effects.push(E::DiscardRecording);
        }
        (P::PostProcessing, Ev::PostProcessSucceeded) => {
            deliver(&mut next, E::InsertPostProcessed, &mut effects)
        }
        // A failed enhancement never loses the transcript: the raw text goes out.
        (P::PostProcessing, Ev::PostProcessFailed) => {
            deliver(&mut next, E::InsertRaw, &mut effects)
        }
        (P::Inserting, Ev::InsertFinished) => {
            next.phase = P::Saving;
            next.cancel_requested = false;
            effects.push(E::SaveCompleted);
        }
        (P::Saving, Ev::HistorySaved) => {
            reset(&mut next);
            effects.push(E::ShowCompleted);
        }
        (P::Saving, Ev::HistorySaveFailed) => {
            reset(&mut next);
            effects.push(E::SaveFailed);
            effects.push(E::ShowError(DictationError::HistorySaveFailed));
        }

        // --------------------------------------------------- any open session
        // Cancel ends a recording or the work in flight. A recording's cancel
        // may be declined (the head confirms long ones), so it remembers
        // nothing; once the work is in flight it must end. Once the text is
        // delivered (Saving) it is too late: the row is written as completed,
        // and a `cancelled` that arrives then is ignored too.
        (P::Recording, Ev::CancelPressed) => effects.push(E::RequestCancel),
        (
            P::Stopping | P::CheckingSpeech | P::Transcribing | P::PostProcessing | P::Inserting,
            Ev::CancelPressed,
        ) => {
            next.cancel_requested = true;
            effects.push(E::RequestCancel);
        }
        (phase, Ev::Cancelled) if !matches!(phase, P::Idle | P::Starting | P::Saving) => {
            reset(&mut next);
            effects.push(E::DiscardRecording);
            effects.push(E::ResetPushToTalk);
        }
        // Push-to-talk pressed while a session is open: the monitor must not
        // keep a phantom hold, so it goes back to idle.
        (phase, Ev::PttDown) if phase != P::Idle => effects.push(E::ResetPushToTalk),
        // A live-transcription press while a batch result is in flight.
        (phase, Ev::StreamingDown) if phase.is_processing() && !streaming => {
            effects.push(E::ShowError(DictationError::StreamingWhileBatch))
        }

        // Everything else is ignored: a press that means nothing here, or an
        // outcome that is stale.
        _ => {}
    }

    DictationStep {
        state: next,
        effects,
    }
}

/// An outcome of an effect, as opposed to an input from the user.
fn is_outcome(event: DictationEvent) -> bool {
    use DictationEvent as Ev;
    matches!(
        event,
        Ev::RecordingStopped
            | Ev::RecordingStopFailed
            | Ev::SpeechDetected
            | Ev::NoSpeechDetected
            | Ev::TranscriptionSucceeded
            | Ev::TranscriptionEmpty
            | Ev::TranscriptionFailed
            | Ev::TranscriptionCancelled
            | Ev::PostProcessSucceeded
            | Ev::PostProcessFailed
    )
}

fn begin(
    next: &mut DictationState,
    config: &DictationConfig,
    kind: DictationKind,
    effects: &mut Vec<DictationEffect>,
) {
    next.phase = DictationPhase::Starting;
    next.kind = kind;
    next.stream_lost = false;
    next.stop_pending = false;
    next.cancel_requested = false;
    next.recording_started_ms = None;
    next.post_process = config.post_process;
    next.insert_text = config.insert_text;
    next.speech_check = config.speech_check;
    effects.push(match kind {
        DictationKind::Batch => DictationEffect::StartBatch,
        DictationKind::Streaming => DictationEffect::StartStreaming,
    });
}

/// A user stop: honours the minimum length for batch recordings.
fn stop(
    next: &mut DictationState,
    config: &DictationConfig,
    now_ms: u64,
    effects: &mut Vec<DictationEffect>,
) {
    let too_short = next.kind == DictationKind::Batch
        && config.min_recording_ms > 0
        && next
            .recording_started_ms
            .is_some_and(|started| now_ms.saturating_sub(started) < config.min_recording_ms);
    if too_short {
        // macOS's rule: the stop sound still plays, then the clip is dropped
        // without an error and without a history row. The recorder is stopped
        // for real; its `recording_stopped` lands in Idle and is ignored. The
        // head must queue a new start behind that stop, as it does any start.
        reset(next);
        effects.push(DictationEffect::StopRecording);
        if config.sound_effects {
            effects.push(DictationEffect::PlayStopSound);
        }
        effects.push(DictationEffect::DiscardRecording);
        effects.push(DictationEffect::ResetPushToTalk);
        return;
    }
    stop_now(next, config, effects);
}

fn stop_now(next: &mut DictationState, config: &DictationConfig, effects: &mut Vec<DictationEffect>) {
    next.phase = DictationPhase::Stopping;
    effects.push(DictationEffect::StopRecording);
    if config.sound_effects {
        effects.push(DictationEffect::PlayStopSound);
    }
}

fn transcribe(next: &mut DictationState, effects: &mut Vec<DictationEffect>) {
    next.phase = DictationPhase::Transcribing;
    effects.push(match next.kind {
        DictationKind::Batch => DictationEffect::Transcribe,
        DictationKind::Streaming => DictationEffect::FinalizeStream,
    });
}

fn deliver(next: &mut DictationState, insert: DictationEffect, effects: &mut Vec<DictationEffect>) {
    if next.insert_text {
        next.phase = DictationPhase::Inserting;
        effects.push(insert);
    } else {
        next.phase = DictationPhase::Saving;
        effects.push(DictationEffect::SaveCompleted);
    }
}

/// Back to Idle. The held toggle key survives: it is a key, not a session.
fn reset(next: &mut DictationState) {
    *next = DictationState {
        toggle_held: next.toggle_held,
        ..DictationState::default()
    };
}

// ---------------------------------------------------------------------------
// Wire names, shared with shared-conformance/dictation-flow-vectors.json.
// ---------------------------------------------------------------------------

impl DictationPhase {
    pub fn wire_name(self) -> &'static str {
        match self {
            DictationPhase::Idle => "idle",
            DictationPhase::Starting => "starting",
            DictationPhase::Recording => "recording",
            DictationPhase::Stopping => "stopping",
            DictationPhase::CheckingSpeech => "checking_speech",
            DictationPhase::Transcribing => "transcribing",
            DictationPhase::PostProcessing => "post_processing",
            DictationPhase::Inserting => "inserting",
            DictationPhase::Saving => "saving",
        }
    }

    pub fn from_wire(name: &str) -> Option<Self> {
        ALL_PHASES.iter().copied().find(|p| p.wire_name() == name)
    }
}

const ALL_PHASES: [DictationPhase; 9] = [
    DictationPhase::Idle,
    DictationPhase::Starting,
    DictationPhase::Recording,
    DictationPhase::Stopping,
    DictationPhase::CheckingSpeech,
    DictationPhase::Transcribing,
    DictationPhase::PostProcessing,
    DictationPhase::Inserting,
    DictationPhase::Saving,
];

impl DictationEvent {
    pub const ALL: [DictationEvent; 27] = [
        DictationEvent::ToggleDown,
        DictationEvent::ToggleUp,
        DictationEvent::StreamingDown,
        DictationEvent::CancelPressed,
        DictationEvent::PttDown,
        DictationEvent::PttUp,
        DictationEvent::PttInterfered,
        DictationEvent::ChangeModePressed,
        DictationEvent::RecordingStarted,
        DictationEvent::RecordingStartFailed,
        DictationEvent::StartCancelled,
        DictationEvent::LiveStreamEnded,
        DictationEvent::DurationLimitReached,
        DictationEvent::RecordingStopped,
        DictationEvent::RecordingStopFailed,
        DictationEvent::SpeechDetected,
        DictationEvent::NoSpeechDetected,
        DictationEvent::TranscriptionSucceeded,
        DictationEvent::TranscriptionEmpty,
        DictationEvent::TranscriptionFailed,
        DictationEvent::TranscriptionCancelled,
        DictationEvent::PostProcessSucceeded,
        DictationEvent::PostProcessFailed,
        DictationEvent::InsertFinished,
        DictationEvent::HistorySaved,
        DictationEvent::HistorySaveFailed,
        DictationEvent::Cancelled,
    ];

    pub fn wire_name(self) -> &'static str {
        match self {
            DictationEvent::ToggleDown => "toggle_down",
            DictationEvent::ToggleUp => "toggle_up",
            DictationEvent::StreamingDown => "streaming_down",
            DictationEvent::CancelPressed => "cancel_pressed",
            DictationEvent::PttDown => "ptt_down",
            DictationEvent::PttUp => "ptt_up",
            DictationEvent::PttInterfered => "ptt_interfered",
            DictationEvent::ChangeModePressed => "change_mode_pressed",
            DictationEvent::RecordingStarted => "recording_started",
            DictationEvent::RecordingStartFailed => "recording_start_failed",
            DictationEvent::StartCancelled => "start_cancelled",
            DictationEvent::LiveStreamEnded => "live_stream_ended",
            DictationEvent::DurationLimitReached => "duration_limit_reached",
            DictationEvent::RecordingStopped => "recording_stopped",
            DictationEvent::RecordingStopFailed => "recording_stop_failed",
            DictationEvent::SpeechDetected => "speech_detected",
            DictationEvent::NoSpeechDetected => "no_speech_detected",
            DictationEvent::TranscriptionSucceeded => "transcription_succeeded",
            DictationEvent::TranscriptionEmpty => "transcription_empty",
            DictationEvent::TranscriptionFailed => "transcription_failed",
            DictationEvent::TranscriptionCancelled => "transcription_cancelled",
            DictationEvent::PostProcessSucceeded => "post_process_succeeded",
            DictationEvent::PostProcessFailed => "post_process_failed",
            DictationEvent::InsertFinished => "insert_finished",
            DictationEvent::HistorySaved => "history_saved",
            DictationEvent::HistorySaveFailed => "history_save_failed",
            DictationEvent::Cancelled => "cancelled",
        }
    }

    pub fn from_wire(name: &str) -> Option<Self> {
        Self::ALL.iter().copied().find(|e| e.wire_name() == name)
    }
}

impl DictationError {
    pub fn wire_name(self) -> &'static str {
        match self {
            DictationError::BatchWhileStreamingStarting => "batch_while_streaming_starting",
            DictationError::BatchWhileStreaming => "batch_while_streaming",
            DictationError::StreamingWhileBatch => "streaming_while_batch",
            DictationError::StreamingDisabled => "streaming_disabled",
            DictationError::StartFailed => "start_failed",
            DictationError::StopFailed => "stop_failed",
            DictationError::NoSpeech => "no_speech",
            DictationError::TranscriptionFailed => "transcription_failed",
            DictationError::HistorySaveFailed => "history_save_failed",
            DictationError::RecordingDurationLimit => "recording_duration_limit",
            DictationError::StreamingDurationLimit => "streaming_duration_limit",
        }
    }
}

impl DictationEffect {
    /// `show_error:<error>` for errors, the bare action name otherwise.
    pub fn wire_name(self) -> String {
        let name = match self {
            DictationEffect::StartBatch => "start_batch",
            DictationEffect::StartStreaming => "start_streaming",
            DictationEffect::CancelStart => "cancel_start",
            DictationEffect::StopRecording => "stop_recording",
            DictationEffect::RequestCancel => "request_cancel",
            DictationEffect::DiscardRecording => "discard_recording",
            DictationEffect::CheckSpeech => "check_speech",
            DictationEffect::Transcribe => "transcribe",
            DictationEffect::FinalizeStream => "finalize_stream",
            DictationEffect::PostProcess => "post_process",
            DictationEffect::InsertRaw => "insert_raw",
            DictationEffect::InsertPostProcessed => "insert_post_processed",
            DictationEffect::SaveCompleted => "save_completed",
            DictationEffect::SaveFailed => "save_failed",
            DictationEffect::ShowCompleted => "show_completed",
            DictationEffect::ShowError(error) => return format!("show_error:{}", error.wire_name()),
            DictationEffect::PlayStartSound => "play_start_sound",
            DictationEffect::PlayStopSound => "play_stop_sound",
            DictationEffect::ResetPushToTalk => "reset_push_to_talk",
            DictationEffect::ChangeMode => "change_mode",
        };
        name.to_string()
    }
}

#[cfg(test)]
mod tests;
