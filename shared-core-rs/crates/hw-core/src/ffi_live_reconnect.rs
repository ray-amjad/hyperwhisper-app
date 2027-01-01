//! UniFFI surface for the live-session reconnect state machine
//! (`hw_net::live::LiveReconnect`).
//!
//! Retained for the reconnect contract in
//! `shared-conformance/live-reconnect-vectors.json`.

use std::sync::{Arc, Mutex, MutexGuard};

use hw_net::live as lv;

/// Why a server refused the websocket upgrade. Mirrors
/// `lv::LiveUpgradeRefusal`.
#[derive(uniffi::Enum)]
pub enum HwLiveUpgradeRefusal {
    /// HTTP 402 — no balance to open a session with.
    InsufficientCredits,
    /// HTTP 401 / 403 — the key is missing, wrong, revoked or not permitted.
    Unauthorized,
}

impl From<lv::LiveUpgradeRefusal> for HwLiveUpgradeRefusal {
    fn from(r: lv::LiveUpgradeRefusal) -> Self {
        match r {
            lv::LiveUpgradeRefusal::InsufficientCredits => {
                HwLiveUpgradeRefusal::InsufficientCredits
            }
            lv::LiveUpgradeRefusal::Unauthorized => HwLiveUpgradeRefusal::Unauthorized,
        }
    }
}

/// How the wait before an attempt grows. Mirrors `lv::LiveBackoff`.
#[derive(uniffi::Enum, Debug, Clone, Copy, PartialEq, Eq)]
pub enum HwLiveBackoff {
    /// `base` before every attempt.
    Constant,
    /// `base × attempt` (1-based).
    Linear,
}

impl From<lv::LiveBackoff> for HwLiveBackoff {
    fn from(b: lv::LiveBackoff) -> Self {
        match b {
            lv::LiveBackoff::Constant => HwLiveBackoff::Constant,
            lv::LiveBackoff::Linear => HwLiveBackoff::Linear,
        }
    }
}

impl From<HwLiveBackoff> for lv::LiveBackoff {
    fn from(b: HwLiveBackoff) -> Self {
        match b {
            HwLiveBackoff::Constant => lv::LiveBackoff::Constant,
            HwLiveBackoff::Linear => lv::LiveBackoff::Linear,
        }
    }
}

/// The numbers behind the reconnect decision. Mirrors `lv::LiveReconnectPolicy`.
#[derive(uniffi::Record, Debug, Clone, PartialEq, Eq)]
pub struct HwLiveReconnectPolicy {
    /// Attempts allowed in the current budget.
    pub max_attempts: u32,
    /// Every drop starts a fresh budget.
    pub fresh_budget_per_drop: bool,
    /// A drop after a connection up at least this long starts a fresh budget.
    pub stable_reset_ms: Option<u64>,
    /// A failed attempt may be followed by another while the budget lasts.
    pub retry_failed_attempt: bool,
    /// The wait before attempt 1.
    pub backoff_base_ms: u32,
    /// How the wait grows.
    pub backoff: HwLiveBackoff,
    /// Successful reconnects allowed in a row with no transcript frame.
    pub max_reconnects_without_transcript: Option<u32>,
}

impl From<lv::LiveReconnectPolicy> for HwLiveReconnectPolicy {
    fn from(p: lv::LiveReconnectPolicy) -> Self {
        Self {
            max_attempts: p.max_attempts,
            fresh_budget_per_drop: p.fresh_budget_per_drop,
            stable_reset_ms: p.stable_reset_ms,
            retry_failed_attempt: p.retry_failed_attempt,
            backoff_base_ms: p.backoff_base_ms,
            backoff: p.backoff.into(),
            max_reconnects_without_transcript: p.max_reconnects_without_transcript,
        }
    }
}

impl From<HwLiveReconnectPolicy> for lv::LiveReconnectPolicy {
    fn from(p: HwLiveReconnectPolicy) -> Self {
        Self {
            max_attempts: p.max_attempts,
            fresh_budget_per_drop: p.fresh_budget_per_drop,
            stable_reset_ms: p.stable_reset_ms,
            retry_failed_attempt: p.retry_failed_attempt,
            backoff_base_ms: p.backoff_base_ms,
            backoff: p.backoff.into(),
            max_reconnects_without_transcript: p.max_reconnects_without_transcript,
        }
    }
}

/// What a close code means. Mirrors `lv::LiveCloseVerdict`.
#[derive(uniffi::Enum, Debug, Clone, Copy, PartialEq, Eq)]
pub enum HwLiveCloseVerdict {
    /// An ordinary drop: a fresh socket may work.
    Transient,
    /// 4001: the balance ran out mid-session.
    CreditsExhausted,
    /// 4002: the session reached its maximum duration.
    MaxDuration,
    /// A protocol-level fatal code.
    Terminal,
}

impl From<lv::LiveCloseVerdict> for HwLiveCloseVerdict {
    fn from(v: lv::LiveCloseVerdict) -> Self {
        match v {
            lv::LiveCloseVerdict::Transient => HwLiveCloseVerdict::Transient,
            lv::LiveCloseVerdict::CreditsExhausted => HwLiveCloseVerdict::CreditsExhausted,
            lv::LiveCloseVerdict::MaxDuration => HwLiveCloseVerdict::MaxDuration,
            lv::LiveCloseVerdict::Terminal => HwLiveCloseVerdict::Terminal,
        }
    }
}

/// Why the session ends instead of reconnecting. Mirrors `lv::LiveGiveUp`.
#[derive(uniffi::Enum)]
pub enum HwLiveGiveUp {
    /// Close code 4001.
    CreditsExhausted,
    /// Close code 4002.
    MaxDuration,
    /// A protocol-level fatal close code.
    TerminalClose { code: u16 },
    /// The server refused the websocket upgrade with a status the user must act on.
    UpgradeRefused { refusal: HwLiveUpgradeRefusal },
    /// The attempt budget is spent.
    RetriesExhausted,
    /// Too many successful reconnects in a row with no transcript frame.
    NoTranscript,
    /// The one attempt the policy allows failed.
    ReconnectFailed,
}

impl From<lv::LiveGiveUp> for HwLiveGiveUp {
    fn from(g: lv::LiveGiveUp) -> Self {
        match g {
            lv::LiveGiveUp::CreditsExhausted => HwLiveGiveUp::CreditsExhausted,
            lv::LiveGiveUp::MaxDuration => HwLiveGiveUp::MaxDuration,
            lv::LiveGiveUp::TerminalClose { code } => HwLiveGiveUp::TerminalClose { code },
            lv::LiveGiveUp::UpgradeRefused { refusal } => HwLiveGiveUp::UpgradeRefused {
                refusal: refusal.into(),
            },
            lv::LiveGiveUp::RetriesExhausted => HwLiveGiveUp::RetriesExhausted,
            lv::LiveGiveUp::NoTranscript => HwLiveGiveUp::NoTranscript,
            lv::LiveGiveUp::ReconnectFailed => HwLiveGiveUp::ReconnectFailed,
        }
    }
}

/// What the caller does next. Mirrors `lv::LiveReconnectAction`.
#[derive(uniffi::Enum)]
pub enum HwLiveReconnectAction {
    /// Wait `delay_ms`, then open a fresh socket.
    Reconnect { attempt: u32, delay_ms: u32 },
    /// End the session and report `reason`.
    Fail { reason: HwLiveGiveUp },
    /// End without a report.
    Quiet,
}

impl From<lv::LiveReconnectAction> for HwLiveReconnectAction {
    fn from(a: lv::LiveReconnectAction) -> Self {
        match a {
            lv::LiveReconnectAction::Reconnect { attempt, delay_ms } => {
                HwLiveReconnectAction::Reconnect { attempt, delay_ms }
            }
            lv::LiveReconnectAction::Fail { reason } => HwLiveReconnectAction::Fail {
                reason: reason.into(),
            },
            lv::LiveReconnectAction::Quiet => HwLiveReconnectAction::Quiet,
        }
    }
}

/// Where the session stands. Mirrors `lv::LiveReconnectPhase`.
#[derive(uniffi::Enum, Debug, Clone, Copy, PartialEq, Eq)]
pub enum HwLiveReconnectPhase {
    Idle,
    Connected,
    Reconnecting,
    Ended,
}

impl From<lv::LiveReconnectPhase> for HwLiveReconnectPhase {
    fn from(p: lv::LiveReconnectPhase) -> Self {
        match p {
            lv::LiveReconnectPhase::Idle => HwLiveReconnectPhase::Idle,
            lv::LiveReconnectPhase::Connected => HwLiveReconnectPhase::Connected,
            lv::LiveReconnectPhase::Reconnecting => HwLiveReconnectPhase::Reconnecting,
            lv::LiveReconnectPhase::Ended => HwLiveReconnectPhase::Ended,
        }
    }
}

/// The macOS preset: one attempt per drop after 1 s, 3 rapid drops, reset after 60 s up.
#[uniffi::export]
pub fn live_reconnect_policy_macos() -> HwLiveReconnectPolicy {
    lv::LiveReconnectPolicy::MACOS.into()
}

/// The Windows preset: 3 attempts per drop at 500 ms × attempt, 5 transcript-less reconnects.
#[uniffi::export]
pub fn live_reconnect_policy_windows() -> HwLiveReconnectPolicy {
    lv::LiveReconnectPolicy::WINDOWS.into()
}

/// The shared-dotnet (Linux) preset: 2 reconnects per session at 250 ms × attempt.
#[uniffi::export]
pub fn live_reconnect_policy_shared_dotnet() -> HwLiveReconnectPolicy {
    lv::LiveReconnectPolicy::SHARED_DOTNET.into()
}

/// What a websocket close code means for the session.
#[uniffi::export]
pub fn live_close_verdict(code: u16) -> HwLiveCloseVerdict {
    lv::close_verdict(code).into()
}

/// The reconnect state of one live session.
///
/// Disposable in C#, reference-counted in Swift: a consumer must dispose it.
/// Thread safety is a plain `Mutex`; no method calls another through the FFI.
#[derive(uniffi::Object)]
pub struct HwLiveReconnect {
    inner: Mutex<lv::LiveReconnect>,
}

impl HwLiveReconnect {
    /// Take the lock, recovering from a poisoned one.
    fn locked(&self) -> MutexGuard<'_, lv::LiveReconnect> {
        self.inner.lock().unwrap_or_else(|e| e.into_inner())
    }
}

#[uniffi::export]
impl HwLiveReconnect {
    /// A fresh session under `policy`.
    #[uniffi::constructor]
    pub fn new(policy: HwLiveReconnectPolicy) -> Arc<Self> {
        Arc::new(Self {
            inner: Mutex::new(lv::LiveReconnect::new(policy.into())),
        })
    }

    /// The policy this session runs under.
    pub fn policy(&self) -> HwLiveReconnectPolicy {
        self.locked().policy().into()
    }

    /// The current phase.
    pub fn phase(&self) -> HwLiveReconnectPhase {
        self.locked().phase().into()
    }

    /// Attempts counted against the current budget.
    pub fn attempts(&self) -> u32 {
        self.locked().attempts()
    }

    /// Successful reconnects since the last transcript frame.
    pub fn reconnects_without_transcript(&self) -> u32 {
        self.locked().reconnects_without_transcript()
    }

    /// Start over for a new session.
    pub fn reset(&self) {
        self.locked().reset();
    }

    /// A socket opened at `now_ms`: the first one, or a reconnect that landed.
    pub fn on_connected(&self, now_ms: u64) {
        self.locked().on_connected(now_ms);
    }

    /// A transcript frame arrived.
    pub fn on_transcript(&self) {
        self.locked().on_transcript();
    }

    /// The app is ending the session itself.
    pub fn on_stop(&self) {
        self.locked().on_stop();
    }

    /// The socket dropped at `now_ms`. See `lv::LiveReconnect::on_drop`.
    pub fn on_drop(
        &self,
        now_ms: u64,
        close_code: Option<u16>,
        upgrade_status: Option<u16>,
        ending: bool,
    ) -> HwLiveReconnectAction {
        self.locked()
            .on_drop(now_ms, close_code, upgrade_status, ending)
            .into()
    }

    /// The attempt the last `Reconnect` asked for failed.
    pub fn on_attempt_failed(&self, upgrade_status: Option<u16>, ending: bool) -> HwLiveReconnectAction {
        self.locked().on_attempt_failed(upgrade_status, ending).into()
    }
}
