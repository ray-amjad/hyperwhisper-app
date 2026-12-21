//! UniFFI surface for the cloud transcription attempt driver
//! (`hw_net::attempt`, Rust-unification piece 11).
//!
//! Follows the `ffi_stats` / `ffi_vocabulary_transfer` shape: the leaf crate's
//! types are mirrored here as `Hw`-prefixed records and enums with `From`
//! impls, so `hw-net` stays a plain crate with no UniFFI in it.
//!
//! Each app's retry wrapper (macOS `RustRetry.swift`, Windows `RustRetry.cs`,
//! shared-dotnet `CloudTranscriptionService.SendWithRetryAsync`) sends one
//! request, reports the outcome through [`cloud_attempt_next`], and does what
//! the returned action says. The wrappers keep the HTTP client, the sleep,
//! cancellation, the recovery hook body and the provider error parse.

use hw_net::attempt as at;

/// The bounds one attempt sequence runs under. See
/// [`cloud_attempt_default_policy`].
#[derive(uniffi::Record, Clone, Copy, Debug, PartialEq, Eq)]
pub struct HwCloudAttemptPolicy {
    /// Total backoff the sequence may sleep, in ms. `0` = unbounded.
    pub budget_ms: u64,
    /// Connection-level failures before giving up. `0` = no cap.
    pub max_connection_failures: u32,
    /// Per-attempt timeouts before giving up. `0` = no cap.
    pub max_timeout_failures: u32,
}

impl From<HwCloudAttemptPolicy> for at::AttemptPolicy {
    fn from(p: HwCloudAttemptPolicy) -> Self {
        at::AttemptPolicy {
            budget_ms: p.budget_ms,
            max_connection_failures: p.max_connection_failures,
            max_timeout_failures: p.max_timeout_failures,
        }
    }
}

impl From<at::AttemptPolicy> for HwCloudAttemptPolicy {
    fn from(p: at::AttemptPolicy) -> Self {
        HwCloudAttemptPolicy {
            budget_ms: p.budget_ms,
            max_connection_failures: p.max_connection_failures,
            max_timeout_failures: p.max_timeout_failures,
        }
    }
}

/// Where one sequence stands. Start from [`cloud_attempt_initial_state`] and
/// pass back the state each step returns.
#[derive(uniffi::Record, Clone, Copy, Debug, PartialEq, Eq)]
pub struct HwCloudAttemptState {
    pub attempt: u32,
    pub slept_ms: u64,
    pub connection_failures: u32,
    pub timeout_failures: u32,
    pub recovery_requested: bool,
}

impl From<HwCloudAttemptState> for at::AttemptState {
    fn from(s: HwCloudAttemptState) -> Self {
        at::AttemptState {
            attempt: s.attempt,
            slept_ms: s.slept_ms,
            connection_failures: s.connection_failures,
            timeout_failures: s.timeout_failures,
            recovery_requested: s.recovery_requested,
        }
    }
}

impl From<at::AttemptState> for HwCloudAttemptState {
    fn from(s: at::AttemptState) -> Self {
        HwCloudAttemptState {
            attempt: s.attempt,
            slept_ms: s.slept_ms,
            connection_failures: s.connection_failures,
            timeout_failures: s.timeout_failures,
            recovery_requested: s.recovery_requested,
        }
    }
}

/// A failure with no HTTP response.
#[derive(uniffi::Enum, Clone, Copy, Debug, PartialEq, Eq)]
pub enum HwCloudTransportFailure {
    /// Refused, reset, DNS, TLS.
    Connection,
    /// The per-attempt timeout fired; the caller did not cancel.
    Timeout,
    /// The audio file the request streams from could not be read.
    LocalFile,
}

impl From<HwCloudTransportFailure> for at::TransportFailure {
    fn from(f: HwCloudTransportFailure) -> Self {
        match f {
            HwCloudTransportFailure::Connection => at::TransportFailure::Connection,
            HwCloudTransportFailure::Timeout => at::TransportFailure::Timeout,
            HwCloudTransportFailure::LocalFile => at::TransportFailure::LocalFile,
        }
    }
}

/// What one attempt produced.
#[derive(uniffi::Enum, Clone, Debug, PartialEq, Eq)]
pub enum HwCloudAttemptOutcome {
    /// Any HTTP response. `retry_after_secs` is the integer `Retry-After`
    /// header as parsed by the app (negative = 0).
    Response {
        status: u16,
        body: String,
        retry_after_secs: Option<i64>,
    },
    Transport { failure: HwCloudTransportFailure },
}

impl From<HwCloudAttemptOutcome> for at::AttemptOutcome {
    fn from(o: HwCloudAttemptOutcome) -> Self {
        match o {
            HwCloudAttemptOutcome::Response {
                status,
                body,
                retry_after_secs,
            } => at::AttemptOutcome::Response {
                status,
                body,
                retry_after_secs,
            },
            HwCloudAttemptOutcome::Transport { failure } => at::AttemptOutcome::Transport {
                failure: failure.into(),
            },
        }
    }
}

/// Why a sequence gave up (for the log line).
#[derive(uniffi::Enum, Clone, Copy, Debug, PartialEq, Eq)]
pub enum HwCloudGiveUpReason {
    Policy,
    Budget,
    ConnectionCap,
    TimeoutCap,
    LocalFile,
}

impl From<at::GiveUpReason> for HwCloudGiveUpReason {
    fn from(r: at::GiveUpReason) -> Self {
        match r {
            at::GiveUpReason::Policy => HwCloudGiveUpReason::Policy,
            at::GiveUpReason::Budget => HwCloudGiveUpReason::Budget,
            at::GiveUpReason::ConnectionCap => HwCloudGiveUpReason::ConnectionCap,
            at::GiveUpReason::TimeoutCap => HwCloudGiveUpReason::TimeoutCap,
            at::GiveUpReason::LocalFile => HwCloudGiveUpReason::LocalFile,
        }
    }
}

/// The failure to surface when a sequence gives up.
#[derive(uniffi::Enum, Clone, Copy, Debug, PartialEq, Eq)]
pub enum HwCloudAttemptFailure {
    /// Run the provider parser over the last response; fill a rate limit's
    /// missing retry-after from `retry_after_secs`.
    Http {
        status: u16,
        retry_after_secs: Option<u64>,
    },
    /// No response; `timed_out` = the last failure was a timeout.
    Network { timed_out: bool, failures: u32 },
    AudioFileUnreadable,
}

impl From<at::AttemptFailure> for HwCloudAttemptFailure {
    fn from(f: at::AttemptFailure) -> Self {
        match f {
            at::AttemptFailure::Http {
                status,
                retry_after_secs,
            } => HwCloudAttemptFailure::Http {
                status,
                retry_after_secs,
            },
            at::AttemptFailure::Network {
                timed_out,
                failures,
            } => HwCloudAttemptFailure::Network {
                timed_out,
                failures,
            },
            at::AttemptFailure::AudioFileUnreadable => HwCloudAttemptFailure::AudioFileUnreadable,
        }
    }
}

/// What the app does next.
#[derive(uniffi::Enum, Clone, Copy, Debug, PartialEq, Eq)]
pub enum HwCloudAttemptAction {
    /// A 2xx: parse the response.
    Accept,
    /// Run the recovery hook first when asked, then sleep `delay_ms` and send
    /// again.
    Retry {
        delay_ms: u64,
        run_recovery_hook: bool,
    },
    GiveUp {
        reason: HwCloudGiveUpReason,
        failure: HwCloudAttemptFailure,
    },
}

impl From<at::AttemptAction> for HwCloudAttemptAction {
    fn from(a: at::AttemptAction) -> Self {
        match a {
            at::AttemptAction::Accept => HwCloudAttemptAction::Accept,
            at::AttemptAction::Retry {
                delay_ms,
                run_recovery_hook,
            } => HwCloudAttemptAction::Retry {
                delay_ms,
                run_recovery_hook,
            },
            at::AttemptAction::GiveUp { reason, failure } => HwCloudAttemptAction::GiveUp {
                reason: reason.into(),
                failure: failure.into(),
            },
        }
    }
}

/// One step's answer: the action, and the state to pass to the next step.
#[derive(uniffi::Record, Clone, Copy, Debug, PartialEq, Eq)]
pub struct HwCloudAttemptStep {
    pub action: HwCloudAttemptAction,
    pub state: HwCloudAttemptState,
}

/// The interactive policy: the 30 s backoff budget, 4 connection failures,
/// 2 timeouts.
#[uniffi::export]
pub fn cloud_attempt_default_policy() -> HwCloudAttemptPolicy {
    at::AttemptPolicy::default().into()
}

/// The state before the first attempt.
#[uniffi::export]
pub fn cloud_attempt_initial_state() -> HwCloudAttemptState {
    at::AttemptState::default().into()
}

/// One step of the attempt state machine. `jitter_unit` in `0.0..=1.0` (a
/// uniform random draw; `0.0` = no jitter) scales a retry delay by
/// `1 + unit * 0.3` before the budget cap.
#[uniffi::export]
pub fn cloud_attempt_next(
    policy: HwCloudAttemptPolicy,
    state: HwCloudAttemptState,
    outcome: HwCloudAttemptOutcome,
    jitter_unit: f64,
) -> HwCloudAttemptStep {
    let (action, state) =
        at::next_action(&policy.into(), &state.into(), &outcome.into(), jitter_unit);
    HwCloudAttemptStep {
        action: action.into(),
        state: state.into(),
    }
}

/// The sleep admitted for a core delay: jitter, then the remaining-budget cap.
/// `budget_ms == 0` = no cap.
#[uniffi::export]
pub fn cloud_attempt_admitted_sleep_ms(
    core_delay_ms: u64,
    slept_ms: u64,
    budget_ms: u64,
    jitter_unit: f64,
) -> u64 {
    at::admitted_sleep_ms(core_delay_ms, slept_ms, budget_ms, jitter_unit)
}
