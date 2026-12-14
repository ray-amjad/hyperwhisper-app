//! The cloud transcription **attempt driver** as a sans-I/O state machine
//! (Rust-unification piece 11, first slice).
//!
//! [`crate::retry`] answers one question: "this attempt failed with this
//! status; retry, and after how long?" Each app then wrapped that answer in its
//! own loop, and the loops grew their own rules:
//!
//! | rule                                   | macOS `RustRetry.swift` | Windows `RustRetry.cs` | shared-dotnet `SendWithRetryAsync` |
//! |----------------------------------------|-------------------------|------------------------|------------------------------------|
//! | connection-level failure cap           | none (budget only)      | 4                      | 4                                  |
//! | per-attempt timeout cap                | none (budget only)      | 2                      | not caught: surfaced as Cancelled  |
//! | local file unreadable                  | fail at once            | not retried (IOException escapes) | not retried (IOException escapes) |
//! | 0–30% jitter, capped at the budget     | yes                     | yes                    | no jitter                          |
//! | one-shot recovery hook before a retry  | yes                     | yes                    | no hook                            |
//! | give-up reason (budget vs policy) log  | yes                     | yes                    | no                                 |
//!
//! This module owns all of it. The app sends the request, reports what came
//! back as an [`AttemptOutcome`], and gets an [`AttemptAction`]: accept the
//! response, sleep and retry, or give up (with why, and with the failure to
//! surface). The app keeps the HTTP client, the sleep, cancellation, the
//! recovery hook itself and the provider-specific error parse; the decision is
//! made here, once.
//!
//! Pure: no clock, no RNG. Jitter is an input (`jitter_unit` in `0.0..=1.0`;
//! the app draws it, a test pins it), so every sequence is golden-testable.

use crate::retry::{next_retry, next_retry_within_budget, DEFAULT_BUDGET_MS};
use crate::RetryDecision;

/// Attempts that may end in a connection-level transport failure (refused,
/// reset, DNS) before the sequence fails. Windows' and shared-dotnet's value:
/// it restores the 1.7.0 ~14 s failure envelope against a dead network.
pub const MAX_CONNECTION_FAILURES: u32 = 4;

/// Attempts that may end in a per-attempt timeout before the sequence fails.
/// Windows' value: the one useful retry is the one after the recovery hook has
/// rebuilt the connection pool; a second identical timeout means the wait was
/// already spent.
pub const MAX_TIMEOUT_FAILURES: u32 = 2;

/// Upper bound of the platform jitter, as a fraction of the core delay.
pub const JITTER_FRACTION: f64 = 0.3;

/// The bounds one attempt sequence runs under.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct AttemptPolicy {
    /// Total backoff this sequence may sleep, in ms. `0` = unbounded.
    pub budget_ms: u64,
    /// See [`MAX_CONNECTION_FAILURES`]. `0` = no cap (the attempt ceiling and
    /// the budget still apply).
    pub max_connection_failures: u32,
    /// See [`MAX_TIMEOUT_FAILURES`]. `0` = no cap.
    pub max_timeout_failures: u32,
}

impl Default for AttemptPolicy {
    /// The interactive policy every app uses for a dictation or file import.
    fn default() -> Self {
        AttemptPolicy {
            budget_ms: DEFAULT_BUDGET_MS,
            max_connection_failures: MAX_CONNECTION_FAILURES,
            max_timeout_failures: MAX_TIMEOUT_FAILURES,
        }
    }
}

/// Where one sequence stands. Starts at [`AttemptState::default`]; the app
/// keeps the value [`next_action`] returns and passes it back on the next call.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub struct AttemptState {
    /// Attempts made so far (the one just reported included, once stepped).
    pub attempt: u32,
    /// Backoff admitted so far, in ms (jitter included). Never request time.
    pub slept_ms: u64,
    pub connection_failures: u32,
    pub timeout_failures: u32,
    /// Whether the one-shot recovery hook has been asked for already.
    pub recovery_requested: bool,
}

/// A failure with no HTTP response.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum TransportFailure {
    /// Refused, reset, DNS, TLS: the network or the pool is at fault.
    Connection,
    /// The per-attempt timeout fired (the caller did NOT cancel).
    Timeout,
    /// The audio file the request streams from could not be read. Retrying
    /// cannot make it appear.
    LocalFile,
}

/// What one attempt produced.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum AttemptOutcome {
    /// Any HTTP response. `retry_after_secs` is the parsed integer
    /// `Retry-After` header, as the app read it (negative values are treated
    /// as `0`).
    Response {
        status: u16,
        body: String,
        retry_after_secs: Option<i64>,
    },
    Transport { failure: TransportFailure },
}

/// Why a sequence gave up. Log-only on every app today; nothing branches on it.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum GiveUpReason {
    /// The retry policy said stop: a terminal status, or the attempt ceiling.
    Policy,
    /// The policy would have retried, but the sleep would pass the budget.
    Budget,
    /// [`AttemptPolicy::max_connection_failures`] reached.
    ConnectionCap,
    /// [`AttemptPolicy::max_timeout_failures`] reached.
    TimeoutCap,
    /// [`TransportFailure::LocalFile`].
    LocalFile,
}

/// The failure the app surfaces when a sequence gives up.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum AttemptFailure {
    /// The last attempt got this HTTP status. The app runs its provider parser
    /// over the response for the typed error, as before; when that error is a
    /// rate limit with no retry-after of its own, it fills in
    /// `retry_after_secs`.
    Http {
        status: u16,
        retry_after_secs: Option<u64>,
    },
    /// No response. `timed_out` = the last failure was a per-attempt timeout.
    Network { timed_out: bool, failures: u32 },
    /// The audio file could not be read.
    AudioFileUnreadable,
}

/// What the app does next.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum AttemptAction {
    /// A 2xx: hand the response to the provider parser.
    Accept,
    /// Sleep `delay_ms` (jitter included, already capped at the budget), then
    /// send again. When `run_recovery_hook` is true, run the app's one-shot
    /// transport recovery (DNS / pool reset) BEFORE the sleep; an app without
    /// one ignores it.
    Retry {
        delay_ms: u64,
        run_recovery_hook: bool,
    },
    GiveUp {
        reason: GiveUpReason,
        failure: AttemptFailure,
    },
}

/// One step of the state machine: the outcome of the attempt just made, in;
/// the next action and the new state, out.
///
/// `jitter_unit` is clamped to `0.0..=1.0`; it scales a `Retry`'s delay by
/// `1 + unit * 0.3` before the budget cap. Pass a uniform random draw for the
/// macOS/Windows behaviour, `0.0` for none.
pub fn next_action(
    policy: &AttemptPolicy,
    state: &AttemptState,
    outcome: &AttemptOutcome,
    jitter_unit: f64,
) -> (AttemptAction, AttemptState) {
    let mut next = *state;
    next.attempt = state.attempt.saturating_add(1);
    let attempt = next.attempt;

    match outcome {
        AttemptOutcome::Response {
            status,
            body,
            retry_after_secs,
        } => {
            if (200..=299).contains(status) {
                return (AttemptAction::Accept, next);
            }
            let retry_after = retry_after_secs.map(|secs| secs.max(0) as u64);
            let failure = AttemptFailure::Http {
                status: *status,
                retry_after_secs: retry_after,
            };
            let decision = next_retry_within_budget(
                attempt,
                *status,
                body,
                retry_after,
                state.slept_ms,
                policy.budget_ms,
            );
            match decision {
                RetryDecision::Retry { delay_ms } => {
                    let admitted = admitted_sleep_ms(
                        delay_ms,
                        state.slept_ms,
                        policy.budget_ms,
                        jitter_unit,
                    );
                    next.slept_ms = state.slept_ms.saturating_add(admitted);
                    (
                        AttemptAction::Retry {
                            delay_ms: admitted,
                            run_recovery_hook: false,
                        },
                        next,
                    )
                }
                RetryDecision::GiveUp => {
                    let reason = give_up_reason(attempt, *status, body, retry_after);
                    (AttemptAction::GiveUp { reason, failure }, next)
                }
            }
        }
        AttemptOutcome::Transport {
            failure: TransportFailure::LocalFile,
        } => (
            AttemptAction::GiveUp {
                reason: GiveUpReason::LocalFile,
                failure: AttemptFailure::AudioFileUnreadable,
            },
            next,
        ),
        AttemptOutcome::Transport { failure: kind } => {
            let timed_out = *kind == TransportFailure::Timeout;
            let (failures, cap, cap_reason) = if timed_out {
                next.timeout_failures = state.timeout_failures.saturating_add(1);
                (
                    next.timeout_failures,
                    policy.max_timeout_failures,
                    GiveUpReason::TimeoutCap,
                )
            } else {
                next.connection_failures = state.connection_failures.saturating_add(1);
                (
                    next.connection_failures,
                    policy.max_connection_failures,
                    GiveUpReason::ConnectionCap,
                )
            };
            let failure = AttemptFailure::Network {
                timed_out,
                failures,
            };
            if cap != 0 && failures >= cap {
                return (
                    AttemptAction::GiveUp {
                        reason: cap_reason,
                        failure,
                    },
                    next,
                );
            }
            // No response: a retryable 503-equivalent, so the backoff schedule
            // stays the core's.
            match next_retry_within_budget(attempt, 503, "", None, state.slept_ms, policy.budget_ms)
            {
                RetryDecision::Retry { delay_ms } => {
                    let admitted = admitted_sleep_ms(
                        delay_ms,
                        state.slept_ms,
                        policy.budget_ms,
                        jitter_unit,
                    );
                    next.slept_ms = state.slept_ms.saturating_add(admitted);
                    let run_recovery_hook = !state.recovery_requested;
                    next.recovery_requested = true;
                    (
                        AttemptAction::Retry {
                            delay_ms: admitted,
                            run_recovery_hook,
                        },
                        next,
                    )
                }
                RetryDecision::GiveUp => (
                    AttemptAction::GiveUp {
                        reason: give_up_reason(attempt, 503, "", None),
                        failure,
                    },
                    next,
                ),
            }
        }
    }
}

/// Budget or policy: re-ask without the budget. If it would still retry, the
/// budget is what stopped the sequence.
fn give_up_reason(attempt: u32, status: u16, body: &str, retry_after: Option<u64>) -> GiveUpReason {
    match next_retry(attempt, status, body, retry_after) {
        RetryDecision::Retry { .. } => GiveUpReason::Budget,
        RetryDecision::GiveUp => GiveUpReason::Policy,
    }
}

/// The sleep actually admitted for a core delay: `delay * (1 + unit * 0.3)`
/// (truncated to whole ms), then capped at what is left of the budget.
/// `budget_ms == 0` = no cap. Was `admittedSleepMs` on macOS and
/// `AdmittedSleepMs` on Windows, two identical copies.
pub fn admitted_sleep_ms(core_delay_ms: u64, slept_ms: u64, budget_ms: u64, jitter_unit: f64) -> u64 {
    let unit = if jitter_unit.is_nan() {
        0.0
    } else {
        jitter_unit.clamp(0.0, 1.0)
    };
    let jittered = (core_delay_ms as f64 * (1.0 + unit * JITTER_FRACTION)) as u64;
    if budget_ms == 0 {
        return jittered;
    }
    jittered.min(budget_ms.saturating_sub(slept_ms))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn resp(status: u16) -> AttemptOutcome {
        AttemptOutcome::Response {
            status,
            body: String::new(),
            retry_after_secs: None,
        }
    }

    fn run(policy: &AttemptPolicy, outcomes: &[AttemptOutcome]) -> Vec<AttemptAction> {
        let mut state = AttemptState::default();
        outcomes
            .iter()
            .map(|o| {
                let (action, s) = next_action(policy, &state, o, 0.0);
                state = s;
                action
            })
            .collect()
    }

    #[test]
    fn success_is_accepted() {
        assert_eq!(run(&AttemptPolicy::default(), &[resp(200)]), vec![AttemptAction::Accept]);
    }

    #[test]
    fn terminal_status_gives_up_on_policy() {
        assert_eq!(
            run(&AttemptPolicy::default(), &[resp(401)]),
            vec![AttemptAction::GiveUp {
                reason: GiveUpReason::Policy,
                failure: AttemptFailure::Http {
                    status: 401,
                    retry_after_secs: None
                }
            }]
        );
    }

    #[test]
    fn five_hundreds_stop_on_the_budget() {
        let actions = run(&AttemptPolicy::default(), &[resp(503), resp(503), resp(503), resp(503), resp(503)]);
        let delays: Vec<_> = actions
            .iter()
            .filter_map(|a| match a {
                AttemptAction::Retry { delay_ms, .. } => Some(*delay_ms),
                _ => None,
            })
            .collect();
        assert_eq!(delays, vec![1_000, 2_000, 4_000, 8_000]);
        assert!(matches!(
            actions[4],
            AttemptAction::GiveUp {
                reason: GiveUpReason::Budget,
                ..
            }
        ));
    }

    #[test]
    fn connection_cap_and_one_shot_recovery() {
        let c = AttemptOutcome::Transport {
            failure: TransportFailure::Connection,
        };
        let actions = run(&AttemptPolicy::default(), &[c.clone(), c.clone(), c.clone(), c]);
        assert_eq!(
            actions[0],
            AttemptAction::Retry {
                delay_ms: 1_000,
                run_recovery_hook: true
            }
        );
        assert_eq!(
            actions[1],
            AttemptAction::Retry {
                delay_ms: 2_000,
                run_recovery_hook: false
            }
        );
        assert_eq!(
            actions[3],
            AttemptAction::GiveUp {
                reason: GiveUpReason::ConnectionCap,
                failure: AttemptFailure::Network {
                    timed_out: false,
                    failures: 4
                }
            }
        );
    }

    #[test]
    fn jitter_is_capped_at_the_remaining_budget() {
        assert_eq!(admitted_sleep_ms(1_000, 0, 30_000, 1.0), 1_300);
        assert_eq!(admitted_sleep_ms(8_000, 25_000, 30_000, 1.0), 5_000);
        assert_eq!(admitted_sleep_ms(8_000, 25_000, 0, 1.0), 10_400);
        assert_eq!(admitted_sleep_ms(1_000, 0, 0, f64::NAN), 1_000);
        assert_eq!(admitted_sleep_ms(1_000, 0, 0, 7.0), 1_300);
    }
}
