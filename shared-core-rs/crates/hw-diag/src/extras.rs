//! Which event-extra keys hold content.
//!
//! The Linux head's deny-list (`SentryTelemetryBackend.IsSensitiveExtra`),
//! moved here unchanged: a key whose lower-cased name contains `transcript`,
//! `text`, `prompt` or `path` is redacted whatever its value. The Windows and
//! macOS heads use an ALLOW-list of their own call sites' keys instead; those
//! lists stay with the call sites they document.

/// The substrings that mark an extra key as content.
pub const CONTENT_EXTRA_KEY_FRAGMENTS: [&str; 4] = ["transcript", "text", "prompt", "path"];

/// True when an extra under `key` may hold content and must be redacted.
pub fn is_content_extra_key(key: &str) -> bool {
    let lowered = key.to_lowercase();
    CONTENT_EXTRA_KEY_FRAGMENTS
        .iter()
        .any(|fragment| lowered.contains(fragment))
}
