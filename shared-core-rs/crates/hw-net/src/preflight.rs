//! Cloud speech-to-text preflight and final error mapping (Rust-unification
//! piece 11, part 2). Sans-IO: the apps gather the facts (is a key stored, is
//! the account signed in, what did the health check say, is the machine
//! online) and this module decides.
//!
//! Two decisions live here:
//!
//! 1. [`plan`]: may a cloud transcription start on this provider, and if not,
//!    which reason blocks it. The checks run in one fixed order (provider →
//!    credential → health → provider ready → online), the order macOS
//!    `selectProvider` has always used. A fact the app has not gathered (or
//!    never gathers) is passed as "not checked" and never blocks, so an app
//!    can call `plan` once with the cheap facts, act on a block, and call it
//!    again after the expensive ones.
//! 2. [`map_error`]: which user-facing error KIND a final
//!    [`TranscriptionError`] becomes, with the HTTP status and Retry-After the
//!    app should report. The wording stays native and localized; the kind
//!    decides which native error case is built.
//!
//! `shared-conformance/cloud-preflight-vectors.json` pins both.

use crate::contract::{Provider, TranscriptionError};

/// What a provider authenticates with.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Credential {
    /// The user's own API key for the vendor (BYOK).
    ApiKey,
    /// The HyperWhisper account (license key + device id). HyperWhisper Cloud
    /// and the two providers it proxies (Azure MAI, Google Chirp).
    Account,
}

/// The credential `provider` needs. Agreed on all three apps: the three
/// HyperWhisper-Cloud-routed providers use the account, every direct vendor a
/// key of its own.
pub fn credential_for(provider: Provider) -> Credential {
    match provider {
        Provider::HyperWhisperCloud | Provider::AzureMai | Provider::GoogleChirp => {
            Credential::Account
        }
        _ => Credential::ApiKey,
    }
}

/// The provider health an app read before the transcription. Mirrors macOS
/// `ProviderHealth`, plus `NotChecked` for an app with no health gate.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Health {
    NotChecked,
    Unknown,
    Checking,
    Configured,
    Healthy,
    Unauthorized,
    Unreachable,
    NotInstalled,
}

/// Everything [`plan`] decides from. `None` / [`Health::NotChecked`] means the
/// app did not gather that fact; it never blocks.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct Facts {
    /// The provider the mode resolved to; `None` when the app could not parse
    /// the stored provider id.
    pub provider: Option<Provider>,
    /// A non-empty API key is stored for the provider. Read only when the
    /// provider needs one.
    pub api_key_present: bool,
    /// The HyperWhisper account credential is present. `None`: this app does
    /// not gate on it before the request (macOS and Windows check it inside
    /// the HyperWhisper Cloud provider instead).
    pub account_present: Option<bool>,
    pub health: Health,
    /// The native provider instance reports itself ready (macOS
    /// `isAvailable`). `None`: not checked.
    pub provider_ready: Option<bool>,
    /// The network is reachable. `None`: not checked.
    pub online: Option<bool>,
}

impl Default for Facts {
    fn default() -> Self {
        Facts {
            provider: None,
            api_key_present: false,
            account_present: None,
            health: Health::NotChecked,
            provider_ready: None,
            online: None,
        }
    }
}

/// Why a cloud transcription may not start.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum BlockReason {
    /// The mode's provider id did not parse to a provider.
    UnknownProvider,
    /// A BYOK provider with no API key stored.
    ApiKeyMissing,
    /// An account-backed provider with no HyperWhisper account credential.
    AccountRequired,
    /// The health check says the credential is rejected.
    Unauthorized,
    /// The health check could not reach the provider.
    Unreachable,
    /// The health check says a required local component is not installed.
    NotInstalled,
    /// The health check is still running or has no answer.
    HealthUnknown,
    /// The native provider instance is not ready.
    ProviderNotReady,
    /// The machine is offline.
    Offline,
}

/// The preflight verdict.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Plan {
    Ready {
        provider: Provider,
        credential: Credential,
    },
    Blocked {
        provider: Option<Provider>,
        reason: BlockReason,
    },
}

/// Decide whether a cloud transcription may start. Checks in this order, the
/// first failing one wins:
///
/// 1. provider parsed, else [`BlockReason::UnknownProvider`];
/// 2. credential: a BYOK provider needs `api_key_present`
///    ([`BlockReason::ApiKeyMissing`]); an account provider needs
///    `account_present` when the app gates on it ([`BlockReason::AccountRequired`]);
/// 3. health: `Healthy`, `Configured` and `NotChecked` pass;
///    `Unauthorized`, `Unreachable`, `NotInstalled` block with their own
///    reason; `Unknown` and `Checking` block as [`BlockReason::HealthUnknown`];
/// 4. `provider_ready == Some(false)` → [`BlockReason::ProviderNotReady`];
/// 5. `online == Some(false)` → [`BlockReason::Offline`].
pub fn plan(facts: &Facts) -> Plan {
    let Some(provider) = facts.provider else {
        return Plan::Blocked {
            provider: None,
            reason: BlockReason::UnknownProvider,
        };
    };
    let blocked = |reason| Plan::Blocked {
        provider: Some(provider),
        reason,
    };
    let credential = credential_for(provider);
    match credential {
        Credential::ApiKey if !facts.api_key_present => {
            return blocked(BlockReason::ApiKeyMissing);
        }
        Credential::Account if facts.account_present == Some(false) => {
            return blocked(BlockReason::AccountRequired);
        }
        _ => {}
    }
    match facts.health {
        Health::NotChecked | Health::Healthy | Health::Configured => {}
        Health::Unauthorized => return blocked(BlockReason::Unauthorized),
        Health::Unreachable => return blocked(BlockReason::Unreachable),
        Health::NotInstalled => return blocked(BlockReason::NotInstalled),
        Health::Unknown | Health::Checking => return blocked(BlockReason::HealthUnknown),
    }
    if facts.provider_ready == Some(false) {
        return blocked(BlockReason::ProviderNotReady);
    }
    if facts.online == Some(false) {
        return blocked(BlockReason::Offline);
    }
    Plan::Ready {
        provider,
        credential,
    }
}

/// The user-facing error kind a final [`TranscriptionError`] becomes. Each
/// app maps the kind to its own error case and localized wording.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ErrorKind {
    Unauthorized,
    QuotaExceeded,
    /// A HyperWhisper Cloud 402 whose body carried the credit context.
    InsufficientCredits,
    FileTooLarge,
    RateLimited,
    ProviderUnavailable,
    NoSpeech,
    /// The provider rejected the request (a 4xx other than the cases above).
    InvalidRequest,
    /// The provider answered with a body that did not parse.
    InvalidResponse,
}

/// The result of [`map_error`].
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ErrorMapping {
    pub kind: ErrorKind,
    /// The HTTP status to report, if any (see [`map_error`]).
    pub status: Option<u16>,
    /// Seconds to wait before a retry (rate limit only), saturated at
    /// `i32::MAX` so every app can hold it in a signed 32-bit int.
    pub retry_after_secs: Option<u32>,
    /// The provider's own message (bad request / parse), `None` when empty.
    pub detail: Option<String>,
}

/// Map a final transcription error to its user-facing kind.
///
/// `http_status` is the status of the response the error came from, when the
/// app knows it. `insufficient_credits` is set when the app read a
/// HyperWhisper Cloud 402 body with the credit context; it turns
/// `QuotaExceeded` into [`ErrorKind::InsufficientCredits`].
///
/// Status: the variant's own status wins (`ProviderUnavailable`,
/// `BadRequest`); else `http_status`; else a default for the kinds that have
/// one (402 insufficient credits, 413 file too large, 429 rate limited).
pub fn map_error(
    error: &TranscriptionError,
    http_status: Option<u16>,
    insufficient_credits: bool,
) -> ErrorMapping {
    let plain = |kind, status| ErrorMapping {
        kind,
        status,
        retry_after_secs: None,
        detail: None,
    };
    let non_empty = |message: &str| (!message.is_empty()).then(|| message.to_string());
    match error {
        TranscriptionError::Unauthorized => plain(ErrorKind::Unauthorized, http_status),
        TranscriptionError::QuotaExceeded if insufficient_credits => {
            plain(ErrorKind::InsufficientCredits, http_status.or(Some(402)))
        }
        TranscriptionError::QuotaExceeded => plain(ErrorKind::QuotaExceeded, http_status),
        TranscriptionError::FileTooLarge => {
            plain(ErrorKind::FileTooLarge, http_status.or(Some(413)))
        }
        TranscriptionError::RateLimited { retry_after_secs } => ErrorMapping {
            kind: ErrorKind::RateLimited,
            status: http_status.or(Some(429)),
            retry_after_secs: retry_after_secs.map(|s| s.min(i32::MAX as u64) as u32),
            detail: None,
        },
        TranscriptionError::ProviderUnavailable { status } => {
            plain(ErrorKind::ProviderUnavailable, Some(*status))
        }
        TranscriptionError::NoSpeech | TranscriptionError::ChargedNoSpeech { .. } => {
            plain(ErrorKind::NoSpeech, http_status)
        }
        TranscriptionError::BadRequest { status, message } => ErrorMapping {
            kind: ErrorKind::InvalidRequest,
            status: Some(*status),
            retry_after_secs: None,
            detail: non_empty(message),
        },
        TranscriptionError::Parse { message } => ErrorMapping {
            kind: ErrorKind::InvalidResponse,
            status: http_status,
            retry_after_secs: None,
            detail: non_empty(message),
        },
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn facts(provider: Provider) -> Facts {
        Facts {
            provider: Some(provider),
            api_key_present: true,
            ..Facts::default()
        }
    }

    #[test]
    fn unknown_provider_blocks_first() {
        let f = Facts {
            online: Some(false),
            ..Facts::default()
        };
        assert_eq!(
            plan(&f),
            Plan::Blocked {
                provider: None,
                reason: BlockReason::UnknownProvider
            }
        );
    }

    #[test]
    fn byok_without_key_blocks_before_health() {
        let f = Facts {
            api_key_present: false,
            health: Health::Unreachable,
            ..facts(Provider::Deepgram)
        };
        assert_eq!(
            plan(&f),
            Plan::Blocked {
                provider: Some(Provider::Deepgram),
                reason: BlockReason::ApiKeyMissing
            }
        );
    }

    #[test]
    fn account_provider_ignores_missing_key() {
        for p in [
            Provider::HyperWhisperCloud,
            Provider::AzureMai,
            Provider::GoogleChirp,
        ] {
            let f = Facts {
                api_key_present: false,
                ..facts(p)
            };
            assert_eq!(
                plan(&f),
                Plan::Ready {
                    provider: p,
                    credential: Credential::Account
                }
            );
            let f = Facts {
                account_present: Some(false),
                ..f
            };
            assert_eq!(
                plan(&f),
                Plan::Blocked {
                    provider: Some(p),
                    reason: BlockReason::AccountRequired
                }
            );
        }
    }

    #[test]
    fn health_then_ready_then_online() {
        let f = Facts {
            health: Health::Checking,
            provider_ready: Some(false),
            online: Some(false),
            ..facts(Provider::Openai)
        };
        assert!(matches!(
            plan(&f),
            Plan::Blocked {
                reason: BlockReason::HealthUnknown,
                ..
            }
        ));
        let f = Facts {
            health: Health::Configured,
            ..f
        };
        assert!(matches!(
            plan(&f),
            Plan::Blocked {
                reason: BlockReason::ProviderNotReady,
                ..
            }
        ));
        let f = Facts {
            provider_ready: Some(true),
            ..f
        };
        assert!(matches!(
            plan(&f),
            Plan::Blocked {
                reason: BlockReason::Offline,
                ..
            }
        ));
    }

    #[test]
    fn error_status_defaults() {
        assert_eq!(
            map_error(&TranscriptionError::FileTooLarge, None, false).status,
            Some(413)
        );
        assert_eq!(
            map_error(&TranscriptionError::QuotaExceeded, None, true),
            ErrorMapping {
                kind: ErrorKind::InsufficientCredits,
                status: Some(402),
                retry_after_secs: None,
                detail: None
            }
        );
        let rl = map_error(
            &TranscriptionError::RateLimited {
                retry_after_secs: Some(u64::MAX),
            },
            None,
            false,
        );
        assert_eq!(rl.retry_after_secs, Some(i32::MAX as u32));
        assert_eq!(rl.status, Some(429));
        let bad = map_error(
            &TranscriptionError::BadRequest {
                status: 422,
                message: String::new(),
            },
            Some(400),
            false,
        );
        assert_eq!(bad.status, Some(422));
        assert_eq!(bad.detail, None);
    }
}
