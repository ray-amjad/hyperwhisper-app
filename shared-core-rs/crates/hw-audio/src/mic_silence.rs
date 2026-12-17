//! The live "the microphone hears nothing" rule (#2411), one copy for every head.
//!
//! - Each audio block's PEAK in dBFS is "heard" when it is at or above
//!   [`MIC_SILENCE_THRESHOLD_DBFS`] (-60). An all-zero block is -infinity, and
//!   NaN is never heard.
//! - The warning shows once capture has run for [`MIC_SILENCE_WARN_AFTER_SECONDS`]
//!   (2 s) with no block heard yet. A clock tick drives it as well as blocks, so
//!   it also fires when the device delivers no blocks at all.
//! - The first heard block hides it and DISARMS the watcher for the rest of the
//!   recording, so pauses in speech never bring it back (noise-gated Bluetooth
//!   headsets, AirPods and Voice Isolation output digital zero between words).
//!
//! A pure step function over a small value: the head owns the state, the timer,
//! the threads and the UI, and passes in a monotonic `now` in seconds (only
//! differences are used). Rust has no clock.

/// A block whose peak reaches this level is "heard". Speech peaks around
/// -40..-6 dBFS and a live microphone's room noise above -60; a muted, blocked,
/// unplugged or idle virtual input reads exact zero or below -70.
pub const MIC_SILENCE_THRESHOLD_DBFS: f64 = -60.0;

/// How long capture must run with nothing heard before the warning shows.
pub const MIC_SILENCE_WARN_AFTER_SECONDS: f64 = 2.0;

/// Where one recording is in the rule.
#[derive(Clone, Copy, Debug, PartialEq)]
pub enum MicSilencePhase {
    /// No recording is capturing. Blocks and ticks are ignored.
    Idle,
    /// Capture is about to start and may already deliver blocks, but the clock
    /// does not run yet (a head whose start still awaits work after the device
    /// opened). `heard` remembers a heard block from this window, so the coming
    /// [`MicSilenceEvent::Start`] does not arm for it.
    Pending { heard: bool },
    /// Capturing since `since`; nothing heard yet.
    Listening { since: f64 },
    /// A block was heard in this recording. Disarmed until the next start.
    Heard,
}

/// The rule's whole state: the phase and whether the warning is on screen.
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct MicSilenceState {
    pub phase: MicSilencePhase,
    pub warning: bool,
}

impl MicSilenceState {
    /// No recording, no warning.
    pub const IDLE: MicSilenceState = MicSilenceState {
        phase: MicSilencePhase::Idle,
        warning: false,
    };
}

impl Default for MicSilenceState {
    fn default() -> Self {
        Self::IDLE
    }
}

/// Something that happened to the recording, with the head's monotonic time.
#[derive(Clone, Copy, Debug, PartialEq)]
pub enum MicSilenceEvent {
    /// Capture is about to start; blocks may arrive before [`Self::Start`].
    Listen,
    /// Capture has really started (not the hotkey, not a streaming connect).
    Start { now: f64 },
    /// One audio block's peak arrived.
    Block { peak_dbfs: f64, now: f64 },
    /// The clock moved on, with or without blocks.
    Tick { now: f64 },
    /// The recording stopped, was cancelled or failed.
    Stop,
}

/// True when a block with this peak counts as sound. NaN never does.
pub fn mic_silence_is_heard(peak_dbfs: f64) -> bool {
    peak_dbfs >= MIC_SILENCE_THRESHOLD_DBFS
}

/// The state after `event`.
pub fn mic_silence_step(state: MicSilenceState, event: MicSilenceEvent) -> MicSilenceState {
    use MicSilencePhase as P;
    let quiet = |phase| MicSilenceState {
        phase,
        warning: false,
    };
    match event {
        MicSilenceEvent::Listen => quiet(P::Pending { heard: false }),
        MicSilenceEvent::Start { now } => match state.phase {
            // A block heard between Listen and Start already proved the
            // microphone works: no clock for this recording.
            P::Pending { heard: true } => quiet(P::Heard),
            _ => quiet(P::Listening { since: now }),
        },
        MicSilenceEvent::Stop => MicSilenceState::IDLE,
        MicSilenceEvent::Block { peak_dbfs, now } => match state.phase {
            P::Pending { .. } if mic_silence_is_heard(peak_dbfs) => quiet(P::Pending { heard: true }),
            P::Listening { .. } if mic_silence_is_heard(peak_dbfs) => quiet(P::Heard),
            P::Listening { .. } => tick(state, now),
            _ => state,
        },
        MicSilenceEvent::Tick { now } => tick(state, now),
    }
}

/// Evaluates the clock. Once shown, the warning stays until a heard block or a
/// stop, so a clock that steps back never flickers it.
fn tick(state: MicSilenceState, now: f64) -> MicSilenceState {
    match state.phase {
        MicSilencePhase::Listening { since } => MicSilenceState {
            phase: state.phase,
            warning: state.warning || now - since >= MIC_SILENCE_WARN_AFTER_SECONDS,
        },
        phase => MicSilenceState {
            phase,
            warning: false,
        },
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use MicSilenceEvent as E;

    fn run(events: &[MicSilenceEvent]) -> MicSilenceState {
        events
            .iter()
            .fold(MicSilenceState::IDLE, |s, &e| mic_silence_step(s, e))
    }

    #[test]
    fn threshold_is_inclusive_and_nan_is_silence() {
        assert!(mic_silence_is_heard(-60.0));
        assert!(!mic_silence_is_heard(-60.01));
        assert!(!mic_silence_is_heard(f64::NEG_INFINITY));
        assert!(!mic_silence_is_heard(f64::NAN));
    }

    #[test]
    fn silent_blocks_warn_after_two_seconds() {
        let s = run(&[E::Start { now: 10.0 }, E::Block { peak_dbfs: -80.0, now: 11.9 }]);
        assert!(!s.warning);
        let s = mic_silence_step(s, E::Block { peak_dbfs: -80.0, now: 12.0 });
        assert!(s.warning);
        let s = mic_silence_step(s, E::Block { peak_dbfs: -30.0, now: 12.1 });
        assert_eq!(s, MicSilenceState { phase: MicSilencePhase::Heard, warning: false });
    }

    #[test]
    fn heard_while_pending_never_arms() {
        let s = run(&[E::Listen, E::Block { peak_dbfs: -10.0, now: 0.0 }, E::Start { now: 1.0 }, E::Tick { now: 9.0 }]);
        assert_eq!(s.phase, MicSilencePhase::Heard);
        assert!(!s.warning);
    }

    #[test]
    fn warning_is_sticky_until_heard_or_stop() {
        let s = run(&[E::Start { now: 5.0 }, E::Tick { now: 7.0 }, E::Tick { now: 6.0 }]);
        assert!(s.warning);
        assert_eq!(mic_silence_step(s, E::Stop), MicSilenceState::IDLE);
    }
}
