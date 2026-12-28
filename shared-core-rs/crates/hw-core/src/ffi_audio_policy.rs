//! UniFFI surface for two small audio policies every head shares:
//!
//! - the live silent-microphone warning rule (`hw_audio::mic_silence`, #2411),
//!   a pure step function. The head keeps its state value, its timer, its
//!   threads and its UI, and passes a monotonic `now` in seconds;
//! - the trailing-silence trim (`hw_audio::trailing_silence_trim_point`,
//!   #1503/#1504), which tells the head how many samples to keep before a local
//!   whisper run.
//!
//! Mirrors the leaf types so `hw-audio` stays uniffi-free, the same way
//! `ffi_audio` mirrors the no-speech diagnostic. Pinned by
//! `shared-conformance/mic-silence-vectors.json` and
//! `shared-conformance/silence-trim-vectors.json`.

use hw_audio::mic_silence::{self, MicSilenceEvent, MicSilencePhase, MicSilenceState};

/// Where one recording is in the silent-mic rule. Mirrors `MicSilencePhase`.
#[derive(uniffi::Enum, Clone, Copy, Debug, PartialEq)]
pub enum HwMicSilencePhase {
    /// No recording is capturing. Blocks and ticks are ignored.
    Idle,
    /// Capture is about to start; the clock does not run yet. `heard` remembers
    /// a heard block from this window.
    Pending { heard: bool },
    /// Capturing since `since` (monotonic seconds); nothing heard yet.
    Listening { since: f64 },
    /// A block was heard in this recording. Disarmed until the next start.
    Heard,
}

/// The silent-mic rule's whole state. Mirrors `MicSilenceState`.
#[derive(uniffi::Record, Clone, Copy, Debug, PartialEq)]
pub struct HwMicSilenceState {
    pub phase: HwMicSilencePhase,
    /// Whether the warning should be on screen now.
    pub warning: bool,
}

/// Something that happened to the recording. Mirrors `MicSilenceEvent`; every
/// `now` is the head's monotonic clock in seconds.
#[derive(uniffi::Enum, Clone, Copy, Debug, PartialEq)]
pub enum HwMicSilenceEvent {
    /// Capture is about to start; blocks may arrive before `Start`.
    Listen,
    /// Capture has really started.
    Start { now: f64 },
    /// One audio block's peak, in dBFS (-infinity for all zeros).
    Block { peak_dbfs: f64, now: f64 },
    /// The clock moved on, with or without blocks.
    Tick { now: f64 },
    /// The recording stopped, was cancelled or failed.
    Stop,
}

impl From<HwMicSilencePhase> for MicSilencePhase {
    fn from(p: HwMicSilencePhase) -> Self {
        match p {
            HwMicSilencePhase::Idle => MicSilencePhase::Idle,
            HwMicSilencePhase::Pending { heard } => MicSilencePhase::Pending { heard },
            HwMicSilencePhase::Listening { since } => MicSilencePhase::Listening { since },
            HwMicSilencePhase::Heard => MicSilencePhase::Heard,
        }
    }
}

impl From<MicSilencePhase> for HwMicSilencePhase {
    fn from(p: MicSilencePhase) -> Self {
        match p {
            MicSilencePhase::Idle => HwMicSilencePhase::Idle,
            MicSilencePhase::Pending { heard } => HwMicSilencePhase::Pending { heard },
            MicSilencePhase::Listening { since } => HwMicSilencePhase::Listening { since },
            MicSilencePhase::Heard => HwMicSilencePhase::Heard,
        }
    }
}

impl From<HwMicSilenceState> for MicSilenceState {
    fn from(s: HwMicSilenceState) -> Self {
        MicSilenceState {
            phase: s.phase.into(),
            warning: s.warning,
        }
    }
}

impl From<MicSilenceState> for HwMicSilenceState {
    fn from(s: MicSilenceState) -> Self {
        HwMicSilenceState {
            phase: s.phase.into(),
            warning: s.warning,
        }
    }
}

impl From<HwMicSilenceEvent> for MicSilenceEvent {
    fn from(e: HwMicSilenceEvent) -> Self {
        match e {
            HwMicSilenceEvent::Listen => MicSilenceEvent::Listen,
            HwMicSilenceEvent::Start { now } => MicSilenceEvent::Start { now },
            HwMicSilenceEvent::Block { peak_dbfs, now } => MicSilenceEvent::Block { peak_dbfs, now },
            HwMicSilenceEvent::Tick { now } => MicSilenceEvent::Tick { now },
            HwMicSilenceEvent::Stop => MicSilenceEvent::Stop,
        }
    }
}

/// The level at or above which a block's peak is "heard", in dBFS (-60).
#[uniffi::export]
pub fn mic_silence_threshold_dbfs() -> f64 {
    mic_silence::MIC_SILENCE_THRESHOLD_DBFS
}

/// How long capture runs with nothing heard before the warning shows, in seconds (2).
#[uniffi::export]
pub fn mic_silence_warn_after_seconds() -> f64 {
    mic_silence::MIC_SILENCE_WARN_AFTER_SECONDS
}

/// True when a block with this peak counts as sound. NaN never does.
#[uniffi::export]
pub fn mic_silence_is_heard(peak_dbfs: f64) -> bool {
    mic_silence::mic_silence_is_heard(peak_dbfs)
}

/// The state before any recording: idle, no warning.
#[uniffi::export]
pub fn mic_silence_idle_state() -> HwMicSilenceState {
    MicSilenceState::IDLE.into()
}

/// The silent-mic state after `event`.
#[uniffi::export]
pub fn mic_silence_step(state: HwMicSilenceState, event: HwMicSilenceEvent) -> HwMicSilenceState {
    mic_silence::mic_silence_step(state.into(), event.into()).into()
}

/// How many of `samples` to keep so the audio ends 0.3 s after the last 50 ms
/// window loud enough to be speech, never less than 1.1 s (#1503, #1504).
#[uniffi::export]
pub fn audio_trailing_silence_trim_point(samples: Vec<f32>, sample_rate: u32) -> u64 {
    hw_audio::trailing_silence_trim_point(&samples, sample_rate)
}

/// [`audio_trailing_silence_trim_point`] from the RMS of each whole 50 ms
/// window, so a head can measure while it streams the decode. A partial window
/// at the end is not in `window_rms`; `sample_count` still counts it.
#[uniffi::export]
pub fn audio_trailing_silence_trim_point_from_windows(
    window_rms: Vec<f64>,
    sample_count: u64,
    sample_rate: u32,
) -> u64 {
    hw_audio::trailing_silence_trim_point_from_windows(&window_rms, sample_count, sample_rate)
}
