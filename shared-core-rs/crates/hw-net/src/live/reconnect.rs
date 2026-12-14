//! When a dropped live session reconnects, how long it waits, and when it gives up.
//!
//! Before this module each app kept its own copy of the rule:
//!
//! * macOS `StreamingTranscriptionClient.handleUnexpectedDisconnect`: one
//!   attempt per drop after a fixed 1 s wait, at most 3 drops in a row, and a
//!   drop after a connection that stayed up 60 s or more starts the count over
//!   (#246, #1655). A failed attempt ends the session.
//! * Windows `StreamingTranscriptionClient.TryReconnectAsync`: up to 3 attempts
//!   per drop with a linear 500 ms backoff, and at most 5 successful reconnects
//!   in a row with no transcript frame in between (#2784).
//! * shared-dotnet `LiveStreamingSessionController`: at most 2 reconnects per
//!   session with a linear 250 ms backoff, a failed attempt counting as one.
//!
//! The three disagree on the numbers. This module keeps all three as presets of
//! one [`LiveReconnectPolicy`] so no app changes behaviour by moving here; the
//! numbers are now one table (`shared-conformance/live-reconnect-vectors.json`
//! pins it) and unifying them is a one-line change per preset.
//!
//! Sans-IO: the caller owns the socket and the timer, passes the time in
//! milliseconds from any monotonic clock, and acts on the returned
//! [`LiveReconnectAction`].

use super::policy::{is_terminal_close_code, upgrade_refusal, LiveUpgradeRefusal};

/// How the wait before an attempt grows with the attempt number.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum LiveBackoff {
    /// `base` before every attempt.
    Constant,
    /// `base × attempt` (1-based).
    Linear,
}

/// The numbers behind the reconnect decision.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct LiveReconnectPolicy {
    /// Attempts allowed in the current budget. The attempt that would exceed it
    /// is never made: the session fails with [`LiveGiveUp::RetriesExhausted`].
    pub max_attempts: u32,
    /// Every drop starts a fresh budget (Windows: "3 attempts per drop").
    pub fresh_budget_per_drop: bool,
    /// A drop after a connection that stayed up at least this long starts a
    /// fresh budget: an isolated blip, not a flapping loop (macOS #246).
    pub stable_reset_ms: Option<u64>,
    /// A failed attempt may be followed by another one while the budget lasts.
    /// When false, the first failed attempt ends the session.
    pub retry_failed_attempt: bool,
    /// The wait before attempt 1.
    pub backoff_base_ms: u32,
    /// How the wait grows.
    pub backoff: LiveBackoff,
    /// Successful reconnects allowed in a row with no transcript frame between
    /// them (Windows #2784: a server that accepts every upgrade and then drops
    /// it would otherwise be reconnected to forever).
    pub max_reconnects_without_transcript: Option<u32>,
}

impl LiveReconnectPolicy {
    /// macOS: one attempt per drop after 1 s, 3 rapid drops, reset after 60 s up.
    pub const MACOS: Self = Self {
        max_attempts: 3,
        fresh_budget_per_drop: false,
        stable_reset_ms: Some(60_000),
        retry_failed_attempt: false,
        backoff_base_ms: 1_000,
        backoff: LiveBackoff::Constant,
        max_reconnects_without_transcript: None,
    };

    /// Windows: 3 attempts per drop at 500/1000/1500 ms, 5 transcript-less reconnects.
    pub const WINDOWS: Self = Self {
        max_attempts: 3,
        fresh_budget_per_drop: true,
        stable_reset_ms: None,
        retry_failed_attempt: true,
        backoff_base_ms: 500,
        backoff: LiveBackoff::Linear,
        max_reconnects_without_transcript: Some(5),
    };

    /// shared-dotnet (Linux): 2 reconnects per session at 250/500 ms.
    pub const SHARED_DOTNET: Self = Self {
        max_attempts: 2,
        fresh_budget_per_drop: false,
        stable_reset_ms: None,
        retry_failed_attempt: true,
        backoff_base_ms: 250,
        backoff: LiveBackoff::Linear,
        max_reconnects_without_transcript: None,
    };

    /// The wait before `attempt` (1-based).
    pub fn delay_ms(&self, attempt: u32) -> u32 {
        match self.backoff {
            LiveBackoff::Constant => self.backoff_base_ms,
            LiveBackoff::Linear => self.backoff_base_ms.saturating_mul(attempt.max(1)),
        }
    }
}

/// What a close code means for the session.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum LiveCloseVerdict {
    /// An ordinary drop (1000, 1001, 1006, 1012, 1013, anything unknown): a
    /// fresh socket may work.
    Transient,
    /// 4001, HyperWhisper Cloud: the balance ran out mid-session.
    CreditsExhausted,
    /// 4002, HyperWhisper Cloud: the session reached its maximum duration.
    MaxDuration,
    /// A protocol-level fatal code ([`is_terminal_close_code`]): the same
    /// request would be refused again.
    Terminal,
}

/// Classify a websocket close code.
pub fn close_verdict(code: u16) -> LiveCloseVerdict {
    match code {
        4001 => LiveCloseVerdict::CreditsExhausted,
        4002 => LiveCloseVerdict::MaxDuration,
        c if is_terminal_close_code(c) => LiveCloseVerdict::Terminal,
        _ => LiveCloseVerdict::Transient,
    }
}

/// Why the session ends instead of reconnecting.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum LiveGiveUp {
    /// Close code 4001.
    CreditsExhausted,
    /// Close code 4002.
    MaxDuration,
    /// A protocol-level fatal close code.
    TerminalClose { code: u16 },
    /// The server refused the websocket upgrade with a status the user must act on.
    UpgradeRefused { refusal: LiveUpgradeRefusal },
    /// The attempt budget is spent.
    RetriesExhausted,
    /// Too many successful reconnects in a row with no transcript frame.
    NoTranscript,
    /// The one attempt the policy allows failed.
    ReconnectFailed,
}

/// What the caller does next.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum LiveReconnectAction {
    /// Wait `delay_ms`, then open a fresh socket. Report the result with
    /// [`LiveReconnect::on_connected`] or [`LiveReconnect::on_attempt_failed`].
    Reconnect { attempt: u32, delay_ms: u32 },
    /// End the session and report `reason` to the user.
    Fail { reason: LiveGiveUp },
    /// End without a report: the app is already stopping, or the session has
    /// already failed and said so.
    Quiet,
}

/// Where the session stands.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum LiveReconnectPhase {
    /// No socket yet.
    Idle,
    /// A socket is open.
    Connected,
    /// Between a drop and the next socket.
    Reconnecting,
    /// Over: failed or stopped. Every later drop is [`LiveReconnectAction::Quiet`].
    Ended,
}

/// The reconnect state of one live session.
#[derive(Debug, Clone)]
pub struct LiveReconnect {
    policy: LiveReconnectPolicy,
    phase: LiveReconnectPhase,
    attempts: u32,
    reconnects_without_transcript: u32,
    connected_at_ms: Option<u64>,
}

impl LiveReconnect {
    /// A fresh session under `policy`.
    pub fn new(policy: LiveReconnectPolicy) -> Self {
        Self {
            policy,
            phase: LiveReconnectPhase::Idle,
            attempts: 0,
            reconnects_without_transcript: 0,
            connected_at_ms: None,
        }
    }

    /// The policy this session runs under.
    pub fn policy(&self) -> LiveReconnectPolicy {
        self.policy
    }

    /// The current phase.
    pub fn phase(&self) -> LiveReconnectPhase {
        self.phase
    }

    /// Attempts counted against the current budget (macOS's `reconnectCount`).
    pub fn attempts(&self) -> u32 {
        self.attempts
    }

    /// Successful reconnects since the last transcript frame.
    pub fn reconnects_without_transcript(&self) -> u32 {
        self.reconnects_without_transcript
    }

    /// Start over for a new session.
    pub fn reset(&mut self) {
        *self = Self::new(self.policy);
    }

    /// A socket opened at `now_ms`: the first one, or a reconnect that landed.
    pub fn on_connected(&mut self, now_ms: u64) {
        if self.phase == LiveReconnectPhase::Reconnecting {
            self.reconnects_without_transcript = self.reconnects_without_transcript.saturating_add(1);
        }
        self.phase = LiveReconnectPhase::Connected;
        self.connected_at_ms = Some(now_ms);
    }

    /// A transcript frame arrived (any, even empty): this connection reaches a
    /// server that processes audio.
    pub fn on_transcript(&mut self) {
        self.reconnects_without_transcript = 0;
    }

    /// The app is ending the session itself. Every later drop is quiet.
    pub fn on_stop(&mut self) {
        self.phase = LiveReconnectPhase::Ended;
    }

    /// The socket dropped at `now_ms`.
    ///
    /// `close_code` is the peer's close code when there was one,
    /// `upgrade_status` the HTTP status that came back instead of a `101` when
    /// the socket never opened, and `ending` whether the app already decided
    /// the session is over (a stop in progress, or a terminal error already
    /// reported) — that drop is expected and stays quiet.
    pub fn on_drop(
        &mut self,
        now_ms: u64,
        close_code: Option<u16>,
        upgrade_status: Option<u16>,
        ending: bool,
    ) -> LiveReconnectAction {
        if ending || self.phase == LiveReconnectPhase::Ended {
            self.phase = LiveReconnectPhase::Ended;
            return LiveReconnectAction::Quiet;
        }
        if let Some(reason) = Self::refusal(upgrade_status) {
            return self.fail(reason);
        }
        if let Some(code) = close_code {
            match close_verdict(code) {
                LiveCloseVerdict::Transient => {}
                LiveCloseVerdict::CreditsExhausted => return self.fail(LiveGiveUp::CreditsExhausted),
                LiveCloseVerdict::MaxDuration => return self.fail(LiveGiveUp::MaxDuration),
                LiveCloseVerdict::Terminal => return self.fail(LiveGiveUp::TerminalClose { code }),
            }
        }
        if let Some(max) = self.policy.max_reconnects_without_transcript {
            if self.reconnects_without_transcript >= max {
                return self.fail(LiveGiveUp::NoTranscript);
            }
        }
        let connected_for = match (self.phase, self.connected_at_ms) {
            (LiveReconnectPhase::Connected, Some(at)) => now_ms.saturating_sub(at),
            _ => 0,
        };
        let stable = self
            .policy
            .stable_reset_ms
            .is_some_and(|stable| connected_for >= stable);
        if self.policy.fresh_budget_per_drop || stable {
            self.attempts = 0;
        }
        self.next_attempt()
    }

    /// The attempt [`LiveReconnectAction::Reconnect`] asked for failed.
    ///
    /// `upgrade_status` and `ending` mean the same as in [`Self::on_drop`].
    pub fn on_attempt_failed(&mut self, upgrade_status: Option<u16>, ending: bool) -> LiveReconnectAction {
        if ending || self.phase == LiveReconnectPhase::Ended {
            self.phase = LiveReconnectPhase::Ended;
            return LiveReconnectAction::Quiet;
        }
        if let Some(reason) = Self::refusal(upgrade_status) {
            return self.fail(reason);
        }
        if !self.policy.retry_failed_attempt {
            return self.fail(LiveGiveUp::ReconnectFailed);
        }
        self.next_attempt()
    }

    fn refusal(upgrade_status: Option<u16>) -> Option<LiveGiveUp> {
        upgrade_status
            .and_then(upgrade_refusal)
            .map(|refusal| LiveGiveUp::UpgradeRefused { refusal })
    }

    fn fail(&mut self, reason: LiveGiveUp) -> LiveReconnectAction {
        self.phase = LiveReconnectPhase::Ended;
        LiveReconnectAction::Fail { reason }
    }

    fn next_attempt(&mut self) -> LiveReconnectAction {
        self.attempts = self.attempts.saturating_add(1);
        if self.attempts > self.policy.max_attempts {
            return self.fail(LiveGiveUp::RetriesExhausted);
        }
        self.phase = LiveReconnectPhase::Reconnecting;
        LiveReconnectAction::Reconnect {
            attempt: self.attempts,
            delay_ms: self.policy.delay_ms(self.attempts),
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn reconnect(attempt: u32, delay_ms: u32) -> LiveReconnectAction {
        LiveReconnectAction::Reconnect { attempt, delay_ms }
    }

    fn fail(reason: LiveGiveUp) -> LiveReconnectAction {
        LiveReconnectAction::Fail { reason }
    }

    #[test]
    fn macos_budget_matches_the_old_pure_function() {
        // reconnectBudget(previousCount:connectedFor:) from StreamingReconnectBudgetTests.
        let mut s = LiveReconnect::new(LiveReconnectPolicy::MACOS);
        s.on_connected(0);
        assert_eq!(s.on_drop(1_000, None, None, false), reconnect(1, 1_000));
        s.on_connected(2_000);
        assert_eq!(s.on_drop(3_000, None, None, false), reconnect(2, 1_000));
        s.on_connected(4_000);
        assert_eq!(s.on_drop(5_000, None, None, false), reconnect(3, 1_000));
        s.on_connected(6_000);
        assert_eq!(s.on_drop(7_000, None, None, false), fail(LiveGiveUp::RetriesExhausted));
        assert_eq!(s.attempts(), 4);

        let mut s = LiveReconnect::new(LiveReconnectPolicy::MACOS);
        s.on_connected(0);
        s.on_drop(1, None, None, false);
        s.on_connected(10);
        s.on_drop(20, None, None, false);
        s.on_connected(100);
        // Exactly 60 s up resets the budget before counting.
        assert_eq!(s.on_drop(60_100, None, None, false), reconnect(1, 1_000));
    }

    #[test]
    fn macos_failed_attempt_ends_the_session() {
        let mut s = LiveReconnect::new(LiveReconnectPolicy::MACOS);
        s.on_connected(0);
        s.on_drop(10, None, None, false);
        assert_eq!(s.on_attempt_failed(None, false), fail(LiveGiveUp::ReconnectFailed));
        assert_eq!(s.on_drop(20, None, None, false), LiveReconnectAction::Quiet);
    }

    #[test]
    fn windows_three_linear_attempts_then_give_up() {
        let mut s = LiveReconnect::new(LiveReconnectPolicy::WINDOWS);
        s.on_connected(0);
        assert_eq!(s.on_drop(10, Some(1006), None, false), reconnect(1, 500));
        assert_eq!(s.on_attempt_failed(None, false), reconnect(2, 1_000));
        assert_eq!(s.on_attempt_failed(None, false), reconnect(3, 1_500));
        assert_eq!(s.on_attempt_failed(None, false), fail(LiveGiveUp::RetriesExhausted));
    }

    #[test]
    fn windows_no_transcript_budget() {
        let mut s = LiveReconnect::new(LiveReconnectPolicy::WINDOWS);
        s.on_connected(0);
        for _ in 0..5 {
            assert_eq!(s.on_drop(1, None, None, false), reconnect(1, 500));
            s.on_connected(2);
        }
        assert_eq!(s.on_drop(3, None, None, false), fail(LiveGiveUp::NoTranscript));

        let mut s = LiveReconnect::new(LiveReconnectPolicy::WINDOWS);
        s.on_connected(0);
        for _ in 0..5 {
            s.on_drop(1, None, None, false);
            s.on_connected(2);
        }
        s.on_transcript();
        assert_eq!(s.on_drop(3, None, None, false), reconnect(1, 500));
    }

    #[test]
    fn close_codes_and_refusals_end_the_session() {
        for policy in [
            LiveReconnectPolicy::MACOS,
            LiveReconnectPolicy::WINDOWS,
            LiveReconnectPolicy::SHARED_DOTNET,
        ] {
            let mut s = LiveReconnect::new(policy);
            s.on_connected(0);
            assert_eq!(s.on_drop(1, Some(4001), None, false), fail(LiveGiveUp::CreditsExhausted));
            let mut s = LiveReconnect::new(policy);
            assert_eq!(s.on_drop(1, Some(4002), None, false), fail(LiveGiveUp::MaxDuration));
            let mut s = LiveReconnect::new(policy);
            assert_eq!(
                s.on_drop(1, Some(1011), None, false),
                fail(LiveGiveUp::TerminalClose { code: 1011 })
            );
            let mut s = LiveReconnect::new(policy);
            assert_eq!(
                s.on_drop(1, None, Some(402), false),
                fail(LiveGiveUp::UpgradeRefused {
                    refusal: LiveUpgradeRefusal::InsufficientCredits
                })
            );
            let mut s = LiveReconnect::new(policy);
            assert_eq!(s.on_drop(1, Some(1011), None, true), LiveReconnectAction::Quiet);
        }
    }

    #[test]
    fn shared_dotnet_counts_failures_per_session() {
        let mut s = LiveReconnect::new(LiveReconnectPolicy::SHARED_DOTNET);
        assert_eq!(s.on_drop(0, None, None, false), reconnect(1, 250));
        assert_eq!(s.on_drop(0, None, None, false), reconnect(2, 500));
        assert_eq!(s.on_drop(0, None, None, false), fail(LiveGiveUp::RetriesExhausted));
    }

    #[test]
    fn delay_saturates() {
        let p = LiveReconnectPolicy {
            backoff_base_ms: u32::MAX,
            ..LiveReconnectPolicy::WINDOWS
        };
        assert_eq!(p.delay_ms(3), u32::MAX);
    }
}
