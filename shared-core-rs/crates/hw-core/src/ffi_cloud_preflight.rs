//! UniFFI surface for the cloud transcription preflight and the final error
//! mapping (`hw_net::preflight`, Rust-unification piece 11 part 2).
//!
//! Same shape as `ffi_cloud_attempt`: the leaf crate's types are mirrored as
//! `Hw`-prefixed records and enums with `From` impls, so `hw-net` stays a
//! plain crate with no UniFFI in it.
//!
//! The apps gather the facts (stored key, account, health status, online)
//! and keep their own error wording; Rust decides which check blocks and
//! which error kind a failure becomes.

// Re-exported so `tests/cloud_preflight_vectors.rs` can build the inputs.
pub use crate::ffi_net::{HwProvider, HwTranscriptionError};
use hw_net::contract as c;
use hw_net::preflight as pf;

/// What a provider authenticates with. Mirrors `hw_net::preflight::Credential`.
#[derive(uniffi::Enum, Clone, Copy, Debug, PartialEq, Eq)]
pub enum HwCloudCredential {
    ApiKey,
    Account,
}

impl From<pf::Credential> for HwCloudCredential {
    fn from(c: pf::Credential) -> Self {
        match c {
            pf::Credential::ApiKey => HwCloudCredential::ApiKey,
            pf::Credential::Account => HwCloudCredential::Account,
        }
    }
}

/// The provider health an app read. Mirrors `hw_net::preflight::Health`.
#[derive(uniffi::Enum, Clone, Copy, Debug, PartialEq, Eq)]
pub enum HwCloudPreflightHealth {
    NotChecked,
    Unknown,
    Checking,
    Configured,
    Healthy,
    Unauthorized,
    Unreachable,
    NotInstalled,
}

impl From<HwCloudPreflightHealth> for pf::Health {
    fn from(h: HwCloudPreflightHealth) -> Self {
        match h {
            HwCloudPreflightHealth::NotChecked => pf::Health::NotChecked,
            HwCloudPreflightHealth::Unknown => pf::Health::Unknown,
            HwCloudPreflightHealth::Checking => pf::Health::Checking,
            HwCloudPreflightHealth::Configured => pf::Health::Configured,
            HwCloudPreflightHealth::Healthy => pf::Health::Healthy,
            HwCloudPreflightHealth::Unauthorized => pf::Health::Unauthorized,
            HwCloudPreflightHealth::Unreachable => pf::Health::Unreachable,
            HwCloudPreflightHealth::NotInstalled => pf::Health::NotInstalled,
        }
    }
}

/// The facts one preflight decides from. `None` / `NotChecked` = not
/// gathered; it never blocks. Mirrors `hw_net::preflight::Facts`.
#[derive(uniffi::Record)]
pub struct HwCloudPreflightFacts {
    /// `None` when the app could not parse the mode's stored provider id.
    pub provider: Option<HwProvider>,
    pub api_key_present: bool,
    /// `None`: this app does not gate on the HyperWhisper account here.
    pub account_present: Option<bool>,
    pub health: HwCloudPreflightHealth,
    /// The native provider instance is ready. `None`: not checked.
    pub provider_ready: Option<bool>,
    /// `None`: not checked.
    pub online: Option<bool>,
}

impl From<HwCloudPreflightFacts> for pf::Facts {
    fn from(f: HwCloudPreflightFacts) -> Self {
        pf::Facts {
            provider: f.provider.map(Into::into),
            api_key_present: f.api_key_present,
            account_present: f.account_present,
            health: f.health.into(),
            provider_ready: f.provider_ready,
            online: f.online,
        }
    }
}

/// Why a cloud transcription may not start. Mirrors
/// `hw_net::preflight::BlockReason`.
#[derive(uniffi::Enum, Clone, Copy, Debug, PartialEq, Eq)]
pub enum HwCloudBlockReason {
    UnknownProvider,
    ApiKeyMissing,
    AccountRequired,
    Unauthorized,
    Unreachable,
    NotInstalled,
    HealthUnknown,
    ProviderNotReady,
    Offline,
}

impl From<pf::BlockReason> for HwCloudBlockReason {
    fn from(r: pf::BlockReason) -> Self {
        match r {
            pf::BlockReason::UnknownProvider => HwCloudBlockReason::UnknownProvider,
            pf::BlockReason::ApiKeyMissing => HwCloudBlockReason::ApiKeyMissing,
            pf::BlockReason::AccountRequired => HwCloudBlockReason::AccountRequired,
            pf::BlockReason::Unauthorized => HwCloudBlockReason::Unauthorized,
            pf::BlockReason::Unreachable => HwCloudBlockReason::Unreachable,
            pf::BlockReason::NotInstalled => HwCloudBlockReason::NotInstalled,
            pf::BlockReason::HealthUnknown => HwCloudBlockReason::HealthUnknown,
            pf::BlockReason::ProviderNotReady => HwCloudBlockReason::ProviderNotReady,
            pf::BlockReason::Offline => HwCloudBlockReason::Offline,
        }
    }
}

/// The preflight verdict. Mirrors `hw_net::preflight::Plan`.
#[derive(uniffi::Enum)]
pub enum HwCloudPreflight {
    Ready {
        provider: HwProvider,
        credential: HwCloudCredential,
    },
    Blocked {
        provider: Option<HwProvider>,
        reason: HwCloudBlockReason,
    },
}

impl From<pf::Plan> for HwCloudPreflight {
    fn from(p: pf::Plan) -> Self {
        match p {
            pf::Plan::Ready {
                provider,
                credential,
            } => HwCloudPreflight::Ready {
                provider: provider.into(),
                credential: credential.into(),
            },
            pf::Plan::Blocked { provider, reason } => HwCloudPreflight::Blocked {
                provider: provider.map(Into::into),
                reason: reason.into(),
            },
        }
    }
}

/// The user-facing kind of a final transcription error. Mirrors
/// `hw_net::preflight::ErrorKind`.
#[derive(uniffi::Enum, Clone, Copy, Debug, PartialEq, Eq)]
pub enum HwCloudErrorKind {
    Unauthorized,
    QuotaExceeded,
    InsufficientCredits,
    FileTooLarge,
    RateLimited,
    ProviderUnavailable,
    NoSpeech,
    InvalidRequest,
    InvalidResponse,
}

impl From<pf::ErrorKind> for HwCloudErrorKind {
    fn from(k: pf::ErrorKind) -> Self {
        match k {
            pf::ErrorKind::Unauthorized => HwCloudErrorKind::Unauthorized,
            pf::ErrorKind::QuotaExceeded => HwCloudErrorKind::QuotaExceeded,
            pf::ErrorKind::InsufficientCredits => HwCloudErrorKind::InsufficientCredits,
            pf::ErrorKind::FileTooLarge => HwCloudErrorKind::FileTooLarge,
            pf::ErrorKind::RateLimited => HwCloudErrorKind::RateLimited,
            pf::ErrorKind::ProviderUnavailable => HwCloudErrorKind::ProviderUnavailable,
            pf::ErrorKind::NoSpeech => HwCloudErrorKind::NoSpeech,
            pf::ErrorKind::InvalidRequest => HwCloudErrorKind::InvalidRequest,
            pf::ErrorKind::InvalidResponse => HwCloudErrorKind::InvalidResponse,
        }
    }
}

/// [`cloud_error_map`]'s answer. Mirrors `hw_net::preflight::ErrorMapping`.
#[derive(uniffi::Record, Clone, Debug, PartialEq, Eq)]
pub struct HwCloudErrorMapping {
    pub kind: HwCloudErrorKind,
    pub status: Option<u16>,
    /// Saturated at `i32::MAX`.
    pub retry_after_secs: Option<u32>,
    /// The provider's message (bad request / parse); `None` when empty.
    pub detail: Option<String>,
}

impl From<pf::ErrorMapping> for HwCloudErrorMapping {
    fn from(m: pf::ErrorMapping) -> Self {
        HwCloudErrorMapping {
            kind: m.kind.into(),
            status: m.status,
            retry_after_secs: m.retry_after_secs,
            detail: m.detail,
        }
    }
}

fn leaf_error(e: &HwTranscriptionError) -> c::TranscriptionError {
    match e {
        HwTranscriptionError::Unauthorized => c::TranscriptionError::Unauthorized,
        HwTranscriptionError::QuotaExceeded => c::TranscriptionError::QuotaExceeded,
        HwTranscriptionError::FileTooLarge => c::TranscriptionError::FileTooLarge,
        HwTranscriptionError::RateLimited { retry_after_secs } => {
            c::TranscriptionError::RateLimited {
                retry_after_secs: *retry_after_secs,
            }
        }
        HwTranscriptionError::ProviderUnavailable { status } => {
            c::TranscriptionError::ProviderUnavailable { status: *status }
        }
        HwTranscriptionError::NoSpeech => c::TranscriptionError::NoSpeech,
        HwTranscriptionError::ChargedNoSpeech { credits } => {
            c::TranscriptionError::ChargedNoSpeech { credits: *credits }
        }
        HwTranscriptionError::BadRequest { status, message } => {
            c::TranscriptionError::BadRequest {
                status: *status,
                message: message.clone(),
            }
        }
        HwTranscriptionError::Parse { message } => c::TranscriptionError::Parse {
            message: message.clone(),
        },
    }
}

/// The credential `provider` authenticates with.
#[uniffi::export]
pub fn cloud_credential_for(provider: HwProvider) -> HwCloudCredential {
    pf::credential_for(provider.into()).into()
}

/// Decide whether a cloud transcription may start. See
/// `hw_net::preflight::plan` for the check order.
#[uniffi::export]
pub fn cloud_preflight_plan(facts: HwCloudPreflightFacts) -> HwCloudPreflight {
    pf::plan(&pf::Facts::from(facts)).into()
}

/// The user-facing error kind (plus status, Retry-After and detail) a final
/// transcription error becomes. See `hw_net::preflight::map_error`.
#[uniffi::export]
pub fn cloud_error_map(
    error: HwTranscriptionError,
    http_status: Option<u16>,
    insufficient_credits: bool,
) -> HwCloudErrorMapping {
    pf::map_error(&leaf_error(&error), http_status, insufficient_credits).into()
}
