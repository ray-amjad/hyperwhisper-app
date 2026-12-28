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

use std::sync::OnceLock;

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

/// Every match of `regex` that starts where [`word_start_allowed`] holds,
/// replaced by the literal `template`.
pub(crate) fn replace_at_word_start(regex: &regex::Regex, text: &str, template: &str) -> String {
    replace_checked(regex, text, |caps, text| {
        let whole = caps.get(0)?;
        word_start_allowed(text, whole.start()).then(|| (whole.end(), template.to_string()))
    })
}

/// True when a pattern that began with `\b` may start at `index`: there is a
/// word boundary there by the `regex` crate's rule OR by ICU's (what
/// `NSRegularExpression` used on macOS). ICU looks back past combining marks
/// and format characters (U+0301, U+200D) to the character before them, so
/// `x <U+200D>sk-…` has a boundary before `sk` for ICU but not for `regex`.
/// Accepting either keeps every match the old macOS code made and every
/// match the plain `regex` pattern makes.
pub(crate) fn word_start_allowed(text: &str, index: usize) -> bool {
    let (Some(before), Some(rest)) = (text.get(..index), text.get(index..)) else {
        return false;
    };
    let current = rest.chars().next();
    let current_is_word = current.is_some_and(is_word_char);
    let regex_boundary = before.chars().next_back().is_some_and(is_word_char) != current_is_word;
    if regex_boundary {
        return true;
    }
    if current.is_some_and(is_extend_or_format) {
        return false;
    }
    let previous_is_word = before
        .chars()
        .rev()
        .find(|&c| !is_extend_or_format(c))
        .is_some_and(is_word_char);
    previous_is_word != current_is_word
}

fn char_matches(regex: &OnceLock<Option<regex::Regex>>, pattern: &str, c: char) -> bool {
    match regex.get_or_init(|| regex::Regex::new(pattern).ok()) {
        Some(regex) => {
            let mut buffer = [0u8; 4];
            regex.is_match(c.encode_utf8(&mut buffer))
        }
        None => false,
    }
}

/// `\w`: the same set in ICU and the `regex` crate (Alphabetic, marks, decimal
/// digits, connector punctuation, ZWNJ/ZWJ).
fn is_word_char(c: char) -> bool {
    if c.is_ascii() {
        return c.is_ascii_alphanumeric() || c == '_';
    }
    static WORD: OnceLock<Option<regex::Regex>> = OnceLock::new();
    char_matches(&WORD, r"\A\w\z", c)
}

/// True when `c` joins the grapheme before it, Swift `Character` semantics
/// (grapheme cluster break Extend, ZWJ or SpacingMark). A zero-width space,
/// soft hyphen, BOM or word joiner does NOT join: Swift split before them.
pub(crate) fn joins_previous_grapheme(c: char) -> bool {
    if c.is_ascii() {
        return false;
    }
    static JOINS: OnceLock<Option<regex::Regex>> = OnceLock::new();
    char_matches(&JOINS, r"\A[\p{gcb=Extend}\p{gcb=ZWJ}\p{gcb=SpacingMark}]\z", c)
}

/// The characters ICU's `\b` skips: Grapheme_Extend and format (`Cf`).
fn is_extend_or_format(c: char) -> bool {
    if c.is_ascii() {
        return false;
    }
    static EXTEND: OnceLock<Option<regex::Regex>> = OnceLock::new();
    char_matches(&EXTEND, r"\A[\p{Grapheme_Extend}\p{Cf}]\z", c)
}
