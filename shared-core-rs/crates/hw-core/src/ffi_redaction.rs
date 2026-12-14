//! UniFFI surface for the telemetry and log redaction rules (`hw_diag`,
//! Rust-unification piece 8).
//!
//! Follows the `ffi_stats` / `ffi_vocabulary_transfer` shape: the leaf crate's
//! types are mirrored here as owned `uniffi::Record`s / `uniffi::Enum`s, so
//! `hw-diag` stays a plain crate with no UniFFI in it.
//!
//! Each head keeps walking its own Sentry types (event, span, breadcrumb, log)
//! and reading its own identifiers from the OS; every string decision is one
//! of these calls. `shared-conformance/redaction-vectors.json` pins them.

use hw_diag::{credentials, extras, identifiers, log_line};

/// One of the user's own directories and the token it becomes
/// (`%USERPROFILE%`, `$HOME`, `$XDG_DATA_HOME`, …).
#[derive(uniffi::Record, Clone, Debug, PartialEq, Eq)]
pub struct HwRedactionDirectory {
    pub path: String,
    pub token: String,
}

/// The signed-in user's identifiers. A blank `user_name` means no
/// account-name rule.
#[derive(uniffi::Record, Clone, Debug, PartialEq, Eq)]
pub struct HwUserIdentifiers {
    pub directories: Vec<HwRedactionDirectory>,
    pub user_name: Option<String>,
    pub user_token: String,
}

impl From<&HwUserIdentifiers> for identifiers::UserIdentifiers {
    fn from(value: &HwUserIdentifiers) -> Self {
        identifiers::UserIdentifiers {
            directories: value
                .directories
                .iter()
                .map(|d| identifiers::DirectoryIdentifier {
                    path: d.path.clone(),
                    token: d.token.clone(),
                })
                .collect(),
            user_name: value.user_name.clone(),
            user_token: value.user_token.clone(),
        }
    }
}

/// How a span, breadcrumb or context data key's value is scrubbed.
#[derive(uniffi::Enum, Clone, Copy, Debug, PartialEq, Eq)]
pub enum HwDataKeyPolicy {
    Headers,
    Fragment,
    Url,
    Query,
    Sensitive,
    Plain,
}

impl From<credentials::DataKeyPolicy> for HwDataKeyPolicy {
    fn from(value: credentials::DataKeyPolicy) -> Self {
        use credentials::DataKeyPolicy as P;
        match value {
            P::Headers => HwDataKeyPolicy::Headers,
            P::Fragment => HwDataKeyPolicy::Fragment,
            P::Url => HwDataKeyPolicy::Url,
            P::Query => HwDataKeyPolicy::Query,
            P::Sensitive => HwDataKeyPolicy::Sensitive,
            P::Plain => HwDataKeyPolicy::Plain,
        }
    }
}

/// `value` with the user's directories and bare account name rewritten to
/// their tokens. Every field of a Windows or Linux event goes through this.
#[uniffi::export]
pub fn redact_user_identifiers(value: String, identifiers: HwUserIdentifiers) -> String {
    identifiers::redact_user_identifiers(&value, &(&identifiers).into())
}

/// Every string in `values`, through [`redact_user_identifiers`] with the
/// rules built once. One crossing for a whole event's fields.
#[uniffi::export]
pub fn redact_user_identifiers_batch(
    values: Vec<String>,
    identifiers: HwUserIdentifiers,
) -> Vec<String> {
    let rules = identifiers::IdentifierRules::new(&(&identifiers).into());
    values.iter().map(|value| rules.redact(value)).collect()
}

/// Free text (an exception value, a message, a span description) with URL
/// user-info, sensitively named URL parameters and key-shaped tokens redacted.
#[uniffi::export]
pub fn redact_credentials(text: String) -> String {
    credentials::scrub_free_text(&text)
}

/// A URL without its query, fragment and user-info, key-shaped segments redacted.
#[uniffi::export]
pub fn redact_url(url: String) -> String {
    credentials::scrub_url(&url)
}

/// A query string with sensitively named parameters' values redacted.
#[uniffi::export]
pub fn redact_query_string(query: String) -> String {
    credentials::scrub_query_string(&query)
}

/// One header's value as it may leave.
#[uniffi::export]
pub fn redact_header_value(name: String, value: String) -> String {
    credentials::scrub_header_value(&name, &value)
}

/// One String data value under `key` as it may leave.
#[uniffi::export]
pub fn redact_data_string(key: String, value: String) -> String {
    credentials::scrub_data_string(&key, &value)
}

/// How a data key's value is scrubbed (case-insensitive).
#[uniffi::export]
pub fn redaction_data_key_policy(key: String) -> HwDataKeyPolicy {
    credentials::data_key_policy(&key).into()
}

/// True for a header, query parameter or data key that names a credential.
#[uniffi::export]
pub fn redaction_is_sensitive_name(name: String) -> bool {
    credentials::is_sensitive_name(&name)
}

/// One recent-log line with home paths, IPv4 addresses, transcript-shaped
/// content and email addresses redacted.
#[uniffi::export]
pub fn redact_log_line(line: String) -> String {
    log_line::sanitize_log_line(&line)
}

/// True when an event extra under `key` may hold content (the Linux deny-list).
#[uniffi::export]
pub fn redaction_is_content_extra_key(key: String) -> bool {
    extras::is_content_extra_key(&key)
}
