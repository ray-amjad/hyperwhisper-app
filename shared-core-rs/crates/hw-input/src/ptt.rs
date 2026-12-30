//! The push-to-talk state machine, as a pure step function.
//!
//! # Why a step function and not an object
//!
//! There are no long-lived Rust-owned objects in this design. [`ptt_step`] takes
//! the whole machine record, one event, the current time and the platform's
//! configuration, and returns the next record plus the effects the platform must
//! perform. The head stores the record between events.
//!
//! That keeps the crate free of interior mutability, of `Mutex` poisoning under
//! the workspace's `panic = "abort"` profile, and of any assumption about which
//! thread an event arrives on. All three heads already marshal their key events
//! onto one thread (`Task { @MainActor }`, `Dispatcher.BeginInvoke`, and a raise
//! outside `lock (_gate)`), so serialising calls into [`ptt_step`] costs them
//! nothing.
//!
//! # The clock
//!
//! `now_ms` **must** come from a monotonic clock — `mach_absolute_time` /
//! `ContinuousClock` on macOS, `Environment.TickCount64` on Windows and Linux.
//! All three heads used to compare wall-clock timestamps, so an NTP step during a
//! locked recording could make the "time since lock" interval negative and defeat
//! bounce protection. Every interval here is computed with [`u64::saturating_sub`],
//! so a clock that does go backwards degrades to "zero elapsed" instead of
//! wrapping, but the head is still responsible for passing a monotonic reading.
//!
//! # What the platform still owns
//!
//! * The event source (CGEventTap, `WH_KEYBOARD_LL`, evdev/portal shortcuts).
//! * Which physical keys make up the configured shortcut, and therefore when a
//!   [`PttEvent::KeyDown`] / [`PttEvent::KeyUp`] is worth reporting at all.
//! * The timer primitive. The reducer only says *which* timer to start or cancel
//!   and for how long, via [`PttTimerCommand`].
//! * Any delay between the [`PttSignal::StartRecording`] signal and actually
//!   opening the microphone (macOS holds the quick-tap start back by 100 ms to
//!   let the audio engine warm up; it can key that off
//!   [`PttMachineState::entered_via_hold`]).
//! * Telemetry. [`PttStepResult::transition`] carries the from/to states, the
//!   reason and the relevant interval so macOS can keep its Sentry breadcrumbs
//!   native without re-deriving the transition table.

/// The five states. Named identically on all three heads before this crate
/// existed, which is what made the duplication so easy to miss.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub enum PttState {
    /// Not recording, no key held.
    #[default]
    Idle,
    /// Key is down; waiting out the activation delay to see whether this is a
    /// push-to-talk hold or the leading modifier of a keyboard shortcut.
    WaitingForActivation,
    /// Recording. Reached either by holding past the activation delay
    /// (`entered_via_hold`) or by the first tap of a double-tap lock sequence.
    PttActive,
    /// Recording hands-free after a confirmed double-tap lock. Releasing the key
    /// does not stop it.
    LatchActive,
    /// First tap of the unlock sequence has been seen; still recording.
    UnlatchPending,
}

/// Everything the machine remembers between events. The head owns one of these
/// and passes it back in on the next call.
///
/// `first_tap_ms` is the first release of a lock or unlock sequence, including
/// while that release is being debounced. Without a probe, a single tap's
/// lock window still starts at debounce completion. For a hold this records
/// when recording started, unless a tap was already pending.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct PttMachineState {
    pub state: PttState,
    /// Whether the configured shortcut is currently satisfied, as last reported
    /// by the head. Read by the activation timeout and by the key-up debounce.
    pub key_down: bool,
    /// `true` when [`PttState::PttActive`] was entered by holding past the
    /// activation delay, `false` when it was entered by a quick tap.
    ///
    /// macOS had no equivalent flag, so a hold longer than the activation delay
    /// released inside the double-press window **latched** into hands-free
    /// recording where Windows and Linux stopped. Unified onto the
    /// Windows/Linux reading: a hold always stops on release.
    ///
    /// While waiting with the key up, `true` means the activation deadline
    /// passed before the hardware check could confirm a hold.
    pub entered_via_hold: bool,
    /// See the timing rules on [`PttMachineState`].
    pub first_tap_ms: Option<u64>,
    /// Bounce protection measures `minimum_lock_ms` from the locking release.
    /// If tap two interrupts the first debounce, track its press here until
    /// key-up, then its actual release time while awaiting confirmation.
    /// With the key up and first_tap_ms cleared, the pair qualified for
    /// lock but interference must cancel it if the release proves spurious.
    pub last_lock_ms: Option<u64>,
}

impl PttMachineState {
    /// A freshly reset machine: idle, no key held, no timestamps.
    pub fn idle() -> Self {
        Self::default()
    }
}

/// The activation delay. Filters out the leading modifier of a keyboard
/// shortcut (Cmd+C, Ctrl+C, Alt+Tab). Identical on all three heads.
pub const ACTIVATION_DELAY_MS: u64 = 250;

/// The double-press window, used for both the lock and the unlock sequence, and
/// as the "no second tap arrived" timeout. Identical on all three heads.
pub const DOUBLE_PRESS_WINDOW_MS: u64 = 1500;

/// The timing constants and the one user-facing toggle.
///
/// `activation_delay_ms` and `double_press_window_ms` already agreed across the
/// three heads and are filled in by [`PttConfig::new`]. `minimum_lock_ms` and
/// `key_up_debounce_ms` did **not** agree, and this change deliberately does not
/// unify them — each head passes what it ships today:
///
/// | | minimum lock | key-up debounce |
/// |---|---|---|
/// | macOS | 1000 ms | 0 (none) |
/// | Windows | 2000 ms | 100 ms |
/// | Linux | 2000 ms | 100 ms |
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct PttConfig {
    pub activation_delay_ms: u64,
    pub double_press_window_ms: u64,
    /// How long [`PttState::LatchActive`] must be held before a key-down may
    /// start the unlock sequence. Guards against key bounce and wireless RF
    /// glitches immediately re-opening the lock.
    pub minimum_lock_ms: u64,
    /// How long to wait after a key-up before committing the release, so a
    /// spurious mid-hold key-up (a dropped 2.4 GHz packet, typically) does not
    /// stop the recording. `0` disables the wait and commits the release
    /// immediately, which is what macOS does.
    pub key_up_debounce_ms: u64,
    /// Whether double-tap-to-lock (hands-free recording) is enabled.
    pub double_press_lock: bool,
    /// The caller can confirm a pending release at the debounce callback.
    pub has_hardware_probe: bool,
}

impl PttConfig {
    /// Build a config with the two shared constants already filled in, so a head
    /// cannot drift on them.
    pub fn new(minimum_lock_ms: u64, key_up_debounce_ms: u64, double_press_lock: bool) -> Self {
        Self {
            activation_delay_ms: ACTIVATION_DELAY_MS,
            double_press_window_ms: DOUBLE_PRESS_WINDOW_MS,
            minimum_lock_ms,
            key_up_debounce_ms,
            double_press_lock,
            has_hardware_probe: false,
        }
    }
}

/// Everything that can drive the machine.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum PttEvent {
    /// The configured shortcut became satisfied.
    KeyDown,
    /// The configured shortcut stopped being satisfied.
    KeyUp,
    /// The [`PttTimer::Activation`] timer elapsed.
    ActivationTimeout,
    /// The [`PttTimer::Latch`] timer elapsed.
    LatchTimeout,
    /// The [`PttTimer::KeyUpDebounce`] timer elapsed.
    ///
    /// `key_physically_held` is the head's hardware cross-check, taken *after*
    /// the key event has been fully delivered — `GetAsyncKeyState` on Windows.
    /// A head with no probe leaves [`PttConfig::has_hardware_probe`] off and
    /// passes `false`. Only a probe can confirm a release after interference.
    KeyUpDebounceTimeout { key_physically_held: bool },
    /// Another key was pressed while the shortcut was held, so this was a
    /// keyboard shortcut and not push-to-talk.
    Interference,
    /// Tear the recording down because the head knows the key was released but
    /// never saw the release.
    ///
    /// macOS raises this after its CGEventTap is re-enabled: any modifier key-up
    /// delivered while the tap was disabled is dropped for good, and without
    /// this the machine stays in [`PttState::PttActive`] with the microphone
    /// open forever (issue #300).
    ///
    /// It is a distinct event on purpose. Synthesising a [`PttEvent::KeyUp`]
    /// instead would enter the quick-tap branch and could **latch** rather than
    /// stop — see the comment at `BareModifierKeyMonitor.swift:495`.
    ForceStop,
    /// Full reset: configuration changed, the monitor is starting or stopping.
    Reset,
    /// Recording was stopped by something other than this machine — a cancel
    /// shortcut, an error, the auto-paste suspension.
    ///
    /// Handled identically to [`PttEvent::Reset`]; kept separate so the head's
    /// two call sites stay legible and so the breadcrumb reads correctly. macOS
    /// and Windows used to ignore this from
    /// [`PttState::WaitingForActivation`], which left the activation timer armed
    /// to start a recording nobody asked for; Linux's full cancel is now the
    /// shared behaviour.
    ResetToIdle,
}

/// What the head must do to the recording.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum PttSignal {
    /// Start recording (`onModifierDown` / `Pressed`).
    StartRecording,
    /// Stop recording (`onModifierUp` / `Released`).
    StopRecording,
    /// Cancel: the key was part of a keyboard shortcut (`onInterferenceDetected`
    /// / `Interfered`). Any audio captured so far is discarded by the head.
    Interfered,
}

/// The three timers. The head supplies the primitive; the machine only ever
/// names one.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum PttTimer {
    /// Activation delay; fires [`PttEvent::ActivationTimeout`].
    Activation,
    /// Lock or unlock window. If a second press interrupts the debounce,
    /// this timer instead decides when that press becomes a hold.
    Latch,
    /// Key-up debounce; fires [`PttEvent::KeyUpDebounceTimeout`].
    KeyUpDebounce,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum PttTimerAction {
    Start,
    Cancel,
}

/// One timer instruction. `delay_ms` is meaningless for
/// [`PttTimerAction::Cancel`] and is reported as `0`.
///
/// Starting a timer that is already running replaces it, and cancelling one that
/// is not running is a no-op — that is how all three heads already behaved.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct PttTimerCommand {
    pub timer: PttTimer,
    pub action: PttTimerAction,
    pub delay_ms: u64,
}

/// Why the machine did what it did. Carried purely so the heads can log and
/// report without inspecting the transition table themselves; macOS keeps its
/// Sentry breadcrumbs native and reads its payloads off
/// [`PttStepResult::transition`].
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum PttReason {
    /// The event did not apply in this state.
    Ignored,
    /// Key went down from idle; the activation delay is now running.
    ActivationArmed,
    /// Held past the activation delay — recording starts.
    HoldActivated,
    /// A key-up was seen; the debounce is running before it is committed.
    ReleasePending,
    /// The debounce elapsed and the key turned out to be still held. The key-up
    /// was spurious and has been discarded.
    SpuriousKeyUpIgnored,
    /// A hold was released — recording stops. Never latches, on any platform.
    HoldReleaseStopped,
    /// Released before the activation delay elapsed: the first tap of a possible
    /// double-tap lock. Recording starts.
    QuickTapStarted,
    /// Released before the activation delay elapsed with double-tap lock turned
    /// off, so nothing happens at all.
    QuickTapDiscarded,
    /// Key came back down while recording; the auto-stop timeout is cancelled.
    Reacquired,
    /// Second tap released inside the double-press window — recording locks.
    DoubleTapLocked,
    /// Quick-tap recording released too late to lock — recording stops.
    SingleTapStopped,
    /// No second tap arrived inside the double-press window — recording stops.
    LatchTimeoutStopped,
    /// A key-down arrived too soon after locking to be believable. Ignored.
    BounceProtected,
    /// A key-down was accepted as the start of the unlock sequence.
    UnlockArmed,
    /// First tap of the unlock sequence released; waiting for the second.
    UnlockFirstTap,
    /// Second unlock tap released inside the window — recording stops.
    UnlockConfirmed,
    /// Second unlock tap released outside the window — stays locked.
    UnlockTooSlow,
    /// No second unlock tap arrived — stays locked.
    UnlockTimedOut,
    /// A key press proved the shortcut was a keyboard shortcut, before recording
    /// began.
    InterferenceCancelled,
    /// The same, but recording had already begun and is now discarded.
    InterferenceStopped,
    /// A release the head never saw has been reconciled; the recording is torn
    /// down deterministically.
    ForceStopped,
    /// The head reset the machine.
    ExternalReset,
}

/// What changed, for logs and telemetry.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct PttTransition {
    pub from: PttState,
    pub to: PttState,
    pub reason: PttReason,
    /// The interval the decision turned on, when there was one: time since the
    /// first tap for the tap reasons, time since the lock for
    /// [`PttReason::BounceProtected`] and [`PttReason::UnlockArmed`].
    pub elapsed_ms: Option<u64>,
}

/// The next state and everything the head must do about it.
///
/// At most one [`PttSignal`] is produced per step — no transition in the table
/// both starts and stops a recording.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct PttStepResult {
    pub state: PttMachineState,
    pub signal: Option<PttSignal>,
    pub timers: Vec<PttTimerCommand>,
    /// `Some(true)` to start watching for interfering key presses, `Some(false)`
    /// to stop, `None` to leave the head's current arming alone.
    ///
    /// Linux performed this inside its reducer at nearly every transition. It is
    /// reported here so the Linux wrapper does not have to re-derive the
    /// transition table to know when to arm — which is the duplication this
    /// crate exists to delete. macOS and Windows watch unconditionally and
    /// ignore the field.
    pub arm_interference: Option<bool>,
    /// Clear any keyboard state the head is holding on the machine's behalf.
    /// Linux calls `IGlobalShortcutService.ResetKeyboardState()`; the other two
    /// heads have no equivalent and ignore it.
    pub reset_keyboard_state: bool,
    pub transition: PttTransition,
}

/// Advance the push-to-talk machine by one event.
///
/// `now_ms` must be a monotonic reading — see the module note on the clock.
pub fn ptt_step(
    state: PttMachineState,
    event: PttEvent,
    now_ms: u64,
    config: PttConfig,
) -> PttStepResult {
    let mut step = Step::new(state);

    match event {
        PttEvent::KeyDown => step.key_down(now_ms, &config),
        PttEvent::KeyUp => step.key_up(now_ms, &config),
        PttEvent::ActivationTimeout => step.activation_timeout(now_ms, &config),
        PttEvent::LatchTimeout => step.latch_timeout(now_ms),
        PttEvent::KeyUpDebounceTimeout {
            key_physically_held,
        } => step.commit_key_up(now_ms, &config, key_physically_held),
        PttEvent::Interference => step.interference(&config),
        PttEvent::ForceStop => step.force_stop(),
        PttEvent::Reset | PttEvent::ResetToIdle => {
            step.full_reset();
            step.reason = PttReason::ExternalReset;
        }
    }

    step.finish()
}

// ===========================================================================
// Reducer
// ===========================================================================

/// Accumulates the effects of one step. Nothing here is public: the head sees
/// only [`PttStepResult`].
struct Step {
    st: PttMachineState,
    from: PttState,
    signal: Option<PttSignal>,
    timers: Vec<PttTimerCommand>,
    arm_interference: Option<bool>,
    reset_keyboard_state: bool,
    reason: PttReason,
    elapsed_ms: Option<u64>,
}

impl Step {
    fn new(st: PttMachineState) -> Self {
        Self {
            st,
            from: st.state,
            signal: None,
            timers: Vec::new(),
            arm_interference: None,
            reset_keyboard_state: false,
            reason: PttReason::Ignored,
            elapsed_ms: None,
        }
    }

    fn finish(self) -> PttStepResult {
        PttStepResult {
            state: self.st,
            signal: self.signal,
            timers: self.timers,
            arm_interference: self.arm_interference,
            reset_keyboard_state: self.reset_keyboard_state,
            transition: PttTransition {
                from: self.from,
                to: self.st.state,
                reason: self.reason,
                elapsed_ms: self.elapsed_ms,
            },
        }
    }

    // --- effect helpers ---------------------------------------------------

    fn start_timer(&mut self, timer: PttTimer, delay_ms: u64) {
        self.timers.push(PttTimerCommand {
            timer,
            action: PttTimerAction::Start,
            delay_ms,
        });
    }

    fn cancel_timer(&mut self, timer: PttTimer) {
        self.timers.push(PttTimerCommand {
            timer,
            action: PttTimerAction::Cancel,
            delay_ms: 0,
        });
    }

    /// Cancel every timer, drop every timestamp and go idle. This is the shared
    /// body of `Reset`, `ResetToIdle`, `Interference` and `ForceStop` — Linux's
    /// `ResetState()`, including the keyboard-state clear the other two heads
    /// ignore.
    fn full_reset(&mut self) {
        self.cancel_timer(PttTimer::Activation);
        self.cancel_timer(PttTimer::Latch);
        self.cancel_timer(PttTimer::KeyUpDebounce);
        self.st = PttMachineState::idle();
        self.arm_interference = Some(false);
        self.reset_keyboard_state = true;
    }

    // --- events -----------------------------------------------------------

    fn release_with_interference(&self) -> Option<u64> {
        match self.from {
            PttState::WaitingForActivation | PttState::PttActive
                if !self.st.key_down && self.st.first_tap_ms.is_none() =>
            {
                self.st.last_lock_ms
            }
            _ => None,
        }
    }

    fn key_down(&mut self, now_ms: u64, config: &PttConfig) {
        if self.release_with_interference().is_some() {
            // A new press cannot settle the previous release. Leave the
            // debounce armed until the hardware reading arrives.
            self.reason = PttReason::ReleasePending;
            return;
        }
        let was_down = self.st.key_down;
        self.st.key_down = true;

        match self.from {
            PttState::Idle => {
                self.st.state = PttState::WaitingForActivation;
                self.st.first_tap_ms = None;
                self.st.last_lock_ms = None;
                self.st.entered_via_hold = false;
                self.arm_interference = Some(true);
                self.start_timer(PttTimer::Activation, config.activation_delay_ms);
                self.reason = PttReason::ActivationArmed;
            }
            PttState::WaitingForActivation => {
                if !was_down && self.st.first_tap_ms.is_some() {
                    if !config.has_hardware_probe {
                        // Leave the debounce running. If this press continues,
                        // activation starts counting from that callback.
                        if config.double_press_lock {
                            self.st.last_lock_ms = Some(now_ms);
                            self.reason = PttReason::Reacquired;
                        }
                        return;
                    }
                    self.cancel_timer(PttTimer::KeyUpDebounce);
                    self.reason = PttReason::Reacquired;
                    // This might be tap two or a dropped key-up during a hold.
                    // Keep the original recording deadline. Give the second
                    // press its own tap interval, even across that deadline.
                    if config.double_press_lock && self.st.last_lock_ms.is_none() {
                        self.st.last_lock_ms = Some(now_ms);
                        self.start_timer(PttTimer::Latch, config.activation_delay_ms);
                    } else {
                        self.st.last_lock_ms = None;
                        self.st.first_tap_ms = None;
                    }
                    if self.st.entered_via_hold {
                        self.activation_timeout(now_ms, config);
                    }
                }
            }
            PttState::PttActive => {
                if was_down {
                    return;
                }
                // Either wireless bounce inside the debounce window or the user
                // genuinely pressing again. Either way the key is down, so drop
                // the pending release and the auto-stop timeout and keep
                // recording.
                self.cancel_timer(PttTimer::KeyUpDebounce);
                self.cancel_timer(PttTimer::Latch);
                if self.st.last_lock_ms.take().is_some() {
                    self.st.entered_via_hold = true;
                }
                self.reason = PttReason::Reacquired;
            }
            PttState::LatchActive => {
                let since_lock = self.st.last_lock_ms.map(|t| now_ms.saturating_sub(t));
                self.elapsed_ms = since_lock;
                if since_lock.is_none_or(|d| d >= config.minimum_lock_ms) {
                    self.st.state = PttState::UnlatchPending;
                    // Sentinel: the unlock window is measured key-up to key-up,
                    // symmetrically with the lock, so the time is set on the
                    // first release and not here.
                    self.st.first_tap_ms = None;
                    self.reason = PttReason::UnlockArmed;
                } else {
                    self.reason = PttReason::BounceProtected;
                }
            }
            // The unlock sequence tracks releases, not presses.
            PttState::UnlatchPending => {}
        }
    }

    fn key_up(&mut self, now_ms: u64, config: &PttConfig) {
        let was_down = self.st.key_down;
        self.st.key_down = false;

        match self.from {
            PttState::Idle => {}
            PttState::WaitingForActivation if !config.has_hardware_probe => {
                self.cancel_timer(PttTimer::Activation);
                // Only a completed second tap changes the ordinary debounce
                // path. A second press lasting a full activation delay is a hold.
                if was_down
                    && self.st.last_lock_ms.is_some_and(|down| {
                        now_ms.saturating_sub(down) < config.activation_delay_ms
                    })
                {
                    self.st.last_lock_ms = Some(now_ms);
                } else {
                    self.st.first_tap_ms = Some(now_ms);
                    self.st.last_lock_ms = None;
                }
                self.debounce_or_commit(now_ms, config);
            }
            PttState::WaitingForActivation | PttState::PttActive
                if self.st.last_lock_ms.is_some() =>
            {
                // Neither release has passed the hardware check yet.
                if was_down {
                    self.cancel_timer(PttTimer::Latch);
                    self.st.last_lock_ms = Some(now_ms);
                    self.debounce_or_commit(now_ms, config);
                }
            }
            PttState::WaitingForActivation => {
                if !was_down && self.st.first_tap_ms.is_some() {
                    return;
                }
                self.st.first_tap_ms = Some(now_ms);
                self.debounce_or_commit(now_ms, config);
            }
            PttState::PttActive => {
                if self.st.entered_via_hold {
                    // A hold always stops on release, whatever the double-press
                    // window says. macOS used to latch here.
                    self.debounce_or_commit(now_ms, config);
                } else {
                    self.cancel_timer(PttTimer::Latch);
                    self.finish_quick_tap(now_ms, config);
                }
            }
            // Locked recording ignores releases; only the unlock sequence stops it.
            PttState::LatchActive => {}
            PttState::UnlatchPending => match self.st.first_tap_ms {
                None => {
                    self.st.first_tap_ms = Some(now_ms);
                    self.start_timer(PttTimer::Latch, config.double_press_window_ms);
                    self.reason = PttReason::UnlockFirstTap;
                }
                Some(first) => {
                    let since_first = now_ms.saturating_sub(first);
                    self.elapsed_ms = Some(since_first);
                    self.cancel_timer(PttTimer::Latch);
                    if since_first <= config.double_press_window_ms {
                        self.st.state = PttState::Idle;
                        self.signal = Some(PttSignal::StopRecording);
                        self.reason = PttReason::UnlockConfirmed;
                    } else {
                        self.st.state = PttState::LatchActive;
                        self.reason = PttReason::UnlockTooSlow;
                    }
                }
            },
        }
    }

    fn finish_quick_tap(&mut self, released_ms: u64, config: &PttConfig) {
        if !self.try_lock(released_ms, config) {
            self.st.state = PttState::Idle;
            self.arm_interference = Some(false);
            self.signal = Some(PttSignal::StopRecording);
            self.reason = PttReason::SingleTapStopped;
        }
    }

    fn try_lock(&mut self, now_ms: u64, config: &PttConfig) -> bool {
        self.elapsed_ms = self.st.first_tap_ms.map(|t| now_ms.saturating_sub(t));
        let within_window = self
            .elapsed_ms
            .is_some_and(|d| d <= config.double_press_window_ms);
        if !config.double_press_lock || !within_window {
            return false;
        }
        self.lock(now_ms);
        true
    }

    fn lock(&mut self, now_ms: u64) {
        self.st.state = PttState::LatchActive;
        self.st.last_lock_ms = Some(now_ms);
        self.arm_interference = Some(false);
        self.reason = PttReason::DoubleTapLocked;
    }

    /// Either arm the debounce timer or, when the head has no debounce, commit
    /// the release straight away.
    fn debounce_or_commit(&mut self, now_ms: u64, config: &PttConfig) {
        if config.key_up_debounce_ms > 0 {
            self.start_timer(PttTimer::KeyUpDebounce, config.key_up_debounce_ms);
            self.reason = PttReason::ReleasePending;
        } else {
            self.commit_key_up(now_ms, config, false);
        }
    }

    /// Resolve a pending release. Shared by [`PttEvent::KeyUpDebounceTimeout`]
    /// and by the zero-debounce path above.
    fn commit_key_up(&mut self, now_ms: u64, config: &PttConfig, key_physically_held: bool) {
        if !matches!(
            self.from,
            PttState::WaitingForActivation | PttState::PttActive
        ) {
            return;
        }
        if let Some(released) = self.release_with_interference() {
            if !config.has_hardware_probe || key_physically_held {
                self.cancel_for_interference();
            } else {
                if self.from == PttState::WaitingForActivation {
                    self.cancel_timer(PttTimer::Activation);
                    self.signal = Some(PttSignal::StartRecording);
                }
                self.st.entered_via_hold = false;
                self.lock(released);
            }
            return;
        }
        if self.st.key_down {
            // A subsequent press supersedes the pending release. Without
            // a hardware check, keep the same activation timing as before.
            if !config.has_hardware_probe && self.from == PttState::WaitingForActivation {
                self.start_timer(PttTimer::Activation, config.activation_delay_ms);
                self.reason = PttReason::Reacquired;
            }
            return;
        }
        let second_release = self.st.last_lock_ms.take();
        if key_physically_held {
            self.st.key_down = true;
            self.reason = PttReason::SpuriousKeyUpIgnored;
            if self.st.state == PttState::WaitingForActivation {
                self.st.first_tap_ms = None;
                if !config.has_hardware_probe {
                    // A reading supplied only at timeout arrived after the
                    // original activation timer was cancelled.
                    self.start_timer(PttTimer::Activation, config.activation_delay_ms);
                } else if self.st.entered_via_hold {
                    self.activation_timeout(now_ms, config);
                }
            } else if second_release.is_some() {
                self.st.entered_via_hold = true;
            }
            return;
        }

        match self.st.state {
            PttState::PttActive if !self.st.entered_via_hold => {
                if let Some(released) = second_release {
                    self.finish_quick_tap(released, config);
                }
            }
            PttState::PttActive => {
                self.elapsed_ms = self.st.first_tap_ms.map(|t| now_ms.saturating_sub(t));
                self.st.state = PttState::Idle;
                self.arm_interference = Some(false);
                self.signal = Some(PttSignal::StopRecording);
                self.reason = PttReason::HoldReleaseStopped;
            }
            PttState::WaitingForActivation => {
                if config.has_hardware_probe {
                    self.cancel_timer(PttTimer::Activation);
                }
                self.st.entered_via_hold = false;
                if let Some(released) = second_release {
                    if self.try_lock(released, config) {
                        self.signal = Some(PttSignal::StartRecording);
                        return;
                    }
                    self.st.first_tap_ms = Some(released);
                }
                if config.double_press_lock {
                    self.st.state = PttState::PttActive;
                    if !config.has_hardware_probe {
                        self.st.first_tap_ms = Some(now_ms);
                    }
                    let elapsed = now_ms.saturating_sub(self.st.first_tap_ms.unwrap_or(now_ms));
                    self.signal = Some(PttSignal::StartRecording);
                    self.start_timer(
                        PttTimer::Latch,
                        config.double_press_window_ms.saturating_sub(elapsed),
                    );
                    self.reason = PttReason::QuickTapStarted;
                } else {
                    self.st.state = PttState::Idle;
                    self.arm_interference = Some(false);
                    self.reason = PttReason::QuickTapDiscarded;
                }
            }
            _ => {}
        }
    }

    fn activation_timeout(&mut self, now_ms: u64, config: &PttConfig) {
        if self.from != PttState::WaitingForActivation {
            return;
        }
        if !self.st.key_down {
            if self.st.first_tap_ms.is_some() {
                self.st.entered_via_hold = true;
                self.reason = PttReason::ReleasePending;
            }
            return;
        }
        // A probe-capable head keeps the original timer running across
        // both taps. Crossing its deadline says nothing about either release.
        if !config.has_hardware_probe {
            self.st.first_tap_ms = None;
            self.st.last_lock_ms = None;
        }
        self.st.state = PttState::PttActive;
        self.signal = Some(PttSignal::StartRecording);
        self.st.entered_via_hold = self.st.first_tap_ms.is_none();
        if self.st.entered_via_hold {
            self.st.first_tap_ms = Some(now_ms);
            self.reason = PttReason::HoldActivated;
        } else {
            self.reason = PttReason::QuickTapStarted;
        }
    }

    fn latch_timeout(&mut self, now_ms: u64) {
        self.elapsed_ms = self.st.first_tap_ms.map(|t| now_ms.saturating_sub(t));
        match self.from {
            PttState::PttActive if self.st.key_down => {
                // The second press itself lasted a full activation delay.
                self.st.last_lock_ms = None;
                self.st.entered_via_hold = true;
                self.reason = PttReason::HoldActivated;
            }
            PttState::PttActive => {
                self.st.state = PttState::Idle;
                self.arm_interference = Some(false);
                self.signal = Some(PttSignal::StopRecording);
                self.reason = PttReason::LatchTimeoutStopped;
            }
            PttState::UnlatchPending => {
                self.st.state = PttState::LatchActive;
                self.reason = PttReason::UnlockTimedOut;
            }
            _ => self.elapsed_ms = None,
        }
    }

    fn interference(&mut self, config: &PttConfig) {
        // A locked recording is hands-free by definition, so other keys are
        // expected and must not cancel it.
        if !matches!(
            self.from,
            PttState::WaitingForActivation | PttState::PttActive
        ) {
            return;
        }
        if !self.st.key_down {
            // Let a released hold stop normally (#2054).
            if self.from == PttState::PttActive && self.st.entered_via_hold {
                return;
            }
            if let Some(up) = self.st.last_lock_ms {
                // Check the window before dropping the first timestamp.
                // Typing after a real double tap is hands-free typing.
                let Some(first) = self.st.first_tap_ms else {
                    return;
                };
                if config.has_hardware_probe
                    && config.double_press_lock
                    && up.saturating_sub(first) <= config.double_press_window_ms
                {
                    self.st.first_tap_ms = None;
                    self.reason = PttReason::ReleasePending;
                    return;
                }
            }
        }
        self.cancel_for_interference();
    }

    fn cancel_for_interference(&mut self) {
        self.full_reset();
        self.signal = Some(PttSignal::Interfered);
        self.reason = if self.from == PttState::WaitingForActivation {
            PttReason::InterferenceCancelled
        } else {
            PttReason::InterferenceStopped
        };
    }

    fn force_stop(&mut self) {
        // Only the hold-to-talk states can be left stuck by a dropped release.
        // In a locked recording, releasing the modifier is expected.
        if !matches!(
            self.from,
            PttState::WaitingForActivation | PttState::PttActive
        ) {
            return;
        }
        let was_recording = self.from == PttState::PttActive;
        self.full_reset();
        if was_recording {
            self.signal = Some(PttSignal::StopRecording);
        }
        self.reason = PttReason::ForceStopped;
    }
}

#[cfg(test)]
mod tests;
