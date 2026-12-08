//! `hw-diag` — the rules that scrub user data out of telemetry and log lines
//! before they leave the machine, once.
//!
//! Three copies existed, each covering a different slice:
//!
//! * **Windows** (`SentryService.Redaction.cs`) and **Linux**
//!   (`LinuxSentryEventSanitizer.cs`) rewrote the signed-in user's own
//!   directories and bare account name out of every event field, with the same
//!   forward-scan algorithm and three small drifts. That engine is
//!   [`identifiers`].
//! * **macOS** (`SentryRedaction.swift`) scrubbed credentials: sensitively named
//!   headers, query parameters and data keys, URL user-info, and key-shaped
//!   tokens anywhere in text. That is [`credentials`].
//! * **macOS** (`AppLogger.sanitizeLogLine`) scrubbed the recent-log lines that
//!   ride along with an error report: home paths, IPv4 addresses, transcript-
//!   shaped content and email addresses. That is [`log_line`].
//! * **Linux** (`SentryTelemetryBackend.IsSensitiveExtra`) named the extra keys
//!   whose value is content. That is [`extras`].
//!
//! Every drift has a `decision` row in
//! `shared-conformance/redaction-vectors.json`; where two copies disagreed the
//! stricter rule won.
//!
//! # What stays native
//!
//! Walking a Sentry event, span, breadcrumb or log (the SDK types differ per
//! platform), reading the user's directories from the OS, and each head's
//! extra-key ALLOW-list, which documents that head's own call sites.
//!
//! # Total by construction
//!
//! These run inside `beforeSend`. A throw there makes sentry-dotnet send the
//! ORIGINAL event, and a panic aborts the app (`panic = "abort"`), so every
//! function here is total: `indexing_slicing`, `unwrap_used` and `expect_used`
//! are denied for this package.

#![cfg_attr(
    test,
    allow(clippy::indexing_slicing, clippy::unwrap_used, clippy::expect_used)
)]

pub mod credentials;
pub mod extras;
pub mod identifiers;
pub mod log_line;

/// The value a redacted credential, data key or extra becomes.
pub const REDACTED: &str = "[redacted]";

/// Replace every non-overlapping match of `regex` in `text` with the output of
/// `replace`, scanning left to right the way ICU and .NET do when a candidate
/// is REJECTED: the search resumes one character after the rejected start, not
/// after its end. `replace` returns `None` to reject a candidate; it is how the
/// lookarounds that the `regex` crate does not support are expressed.
pub(crate) fn replace_checked<F>(regex: &regex::Regex, text: &str, mut replace: F) -> String
where
    F: FnMut(&regex::Captures<'_>, &str) -> Option<(usize, String)>,
{
    let mut out = String::with_capacity(text.len());
    let mut copied = 0;
    let mut search = 0;
    while search <= text.len() {
        let Some(caps) = regex.captures_at(text, search) else {
            break;
        };
        let Some(whole) = caps.get(0) else { break };
        match replace(&caps, text) {
            Some((end, replacement)) if end >= whole.start() => {
                out.push_str(text.get(copied..whole.start()).unwrap_or(""));
                out.push_str(&replacement);
                copied = end;
                search = if end > whole.start() {
                    end
                } else {
                    next_char_boundary(text, end)
                };
            }
            _ => {
                search = next_char_boundary(text, whole.start());
            }
        }
    }
    out.push_str(text.get(copied..).unwrap_or(""));
    out
}

/// The byte index of the character after the one at `index` (or one past the
/// end of `text`, which stops [`replace_checked`]).
fn next_char_boundary(text: &str, index: usize) -> usize {
    text.get(index..)
        .and_then(|rest| rest.chars().next())
        .map_or(text.len() + 1, |c| index + c.len_utf8())
}
