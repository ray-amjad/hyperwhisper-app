//! Credentials in network requests and free text: the rules of the macOS
//! `SentryRedaction` (#1702 and follow-ups), moved here unchanged.
//!
//! `failedRequestTargets` makes the Sentry SDK report every 5xx from a remote
//! host with the request attached, and that request can carry the user's
//! Account Key and their own provider API keys: in `Authorization`, in an
//! `x-api-key` style header, or in the query (Gemini's `?key=`). These rules
//! decide what of a header, a URL, a query string, a data value or any free
//! text may leave the machine. Walking the SDK's types stays in the head.
//!
//! The ICU patterns used two lookarounds the `regex` crate does not support
//! (`Bearer` wanting a digit in the token, and the Account Key's trailing
//! `(?![A-Z0-9])`). Both are checked by hand after the match, with the search
//! resuming one character after a rejected start, which is what a backtracking
//! engine does.

use std::sync::OnceLock;

use regex::Regex;

use crate::{replace_at_word_start, replace_checked, word_start_allowed, REDACTED};

/// Substrings that mark a header, query parameter or data key as holding a
/// credential, matched case-insensitively. Over-matching (`author`, `monkey`)
/// only costs a redacted value, so the list is broad on purpose.
pub const SENSITIVE_NAME_FRAGMENTS: [&str; 12] = [
    "key",
    "token",
    "secret",
    "auth",
    "password",
    "passwd",
    "pwd",
    "signature",
    "credential",
    "session",
    "cookie",
    // `X-HyperWhisper-Recording-Id`: not a credential, but it must never be reported.
    "recordingid",
];

/// Short names that are credentials on their own but too short to match as a
/// substring without hitting every word that contains them.
pub const SENSITIVE_EXACT_NAMES: [&str; 4] = ["sig", "code", "jwt", "pass"];

/// Data keys that hold a whole URL (`url` from the SDK, the OTel spellings).
pub const URL_DATA_KEYS: [&str; 3] = ["url", "http.url", "url.full"];
/// Data keys that hold only a query string.
pub const QUERY_DATA_KEYS: [&str; 2] = ["http.query", "url.query"];
/// Data keys that hold only a fragment, which can carry an OAuth token.
pub const FRAGMENT_DATA_KEYS: [&str; 2] = ["http.fragment", "url.fragment"];

/// True for a header, query parameter or data key whose value must not leave
/// this machine. Case-insensitive; `-` and `_` are ignored, so `X-Api-Key`,
/// `xi-api-key`, `api_key` and `apiKey` all match.
pub fn is_sensitive_name(name: &str) -> bool {
    let lowered = name.to_lowercase();
    if SENSITIVE_EXACT_NAMES.contains(&lowered.as_str()) {
        return true;
    }
    let squashed: String = lowered.chars().filter(|&c| c != '-' && c != '_').collect();
    SENSITIVE_NAME_FRAGMENTS
        .iter()
        .any(|fragment| lowered.contains(fragment) || squashed.contains(fragment))
}

/// One header's value as it may leave: `[redacted]` when the NAME looks like a
/// credential (Authorization, Cookie, X-Api-Key, …), else the value with any
/// key-shaped substring redacted, so Content-Type and User-Agent still help.
pub fn scrub_header_value(name: &str, value: &str) -> String {
    if is_sensitive_name(name) {
        REDACTED.to_string()
    } else {
        scrub_free_text(value)
    }
}

/// A URL with its query, fragment and `user:password@` removed and any
/// key-shaped path segment redacted. For fields that name WHERE a request
/// went (`request.url`, span `url`): the query has its own field.
pub fn scrub_url(url: &str) -> String {
    let base = match url.find(['?', '#']) {
        Some(cut) => url.get(..cut).unwrap_or(url),
        None => url,
    };
    scrub_free_text(base)
}

/// A query string (`a=1&key=…`, with or without a leading `?`) with every
/// sensitively named parameter's value redacted and every other value passed
/// through [`scrub_free_text`]. Empty stays empty.
pub fn scrub_query_string(query: &str) -> String {
    if query.is_empty() {
        return String::new();
    }
    // Swift split the query on `?`, `&` and `=` CHARACTERS. One of those followed
    // by a combining mark or a joiner is a different Character, so it split
    // nothing there. Byte splitting gives the same pairs unless that happens;
    // when it does, Swift's grapheme split is used so nothing it redacted leaks.
    if has_joined_separator(query) {
        return scrub_query_string_by_grapheme(query);
    }
    let (prefix, body) = match query.strip_prefix('?') {
        Some(rest) => ("?", rest),
        None => ("", query),
    };
    let pairs: Vec<String> = body
        .split('&')
        .map(|pair| match pair.split_once('=') {
            // A bare value with no name: keep it only if nothing in it looks like a key.
            None => scrub_free_text(pair),
            Some((name, value)) => scrub_pair(name, value),
        })
        .collect();
    format!("{prefix}{}", pairs.join("&"))
}

fn scrub_pair(name: &str, value: &str) -> String {
    if is_sensitive_query_name(name) {
        format!("{name}={REDACTED}")
    } else {
        format!("{name}={}", scrub_free_text(value))
    }
}

/// True when a `?`, `&` or `=` in `query` is joined to the character after it.
fn has_joined_separator(query: &str) -> bool {
    let mut chars = query.chars().peekable();
    while let Some(c) = chars.next() {
        if matches!(c, '?' | '&' | '=')
            && chars.peek().is_some_and(|&next| crate::joins_previous_grapheme(next))
        {
            return true;
        }
    }
    false
}

/// The indices of every `separator` in `text` NOT joined to the character after it.
fn plain_separators(text: &str, separator: char) -> Vec<usize> {
    let mut found = Vec::new();
    let mut chars = text.char_indices().peekable();
    while let Some((index, c)) = chars.next() {
        if c == separator
            && !chars
                .peek()
                .is_some_and(|&(_, next)| crate::joins_previous_grapheme(next))
        {
            found.push(index);
        }
    }
    found
}

/// The old Swift `scrubQueryString`, Character for Character.
fn scrub_query_string_by_grapheme(query: &str) -> String {
    let (prefix, body) = if plain_separators(query, '?').first() == Some(&0) {
        ("?", query.get(1..).unwrap_or(""))
    } else {
        ("", query)
    };
    let mut pairs = Vec::new();
    let mut start = 0;
    for cut in plain_separators(body, '&').into_iter().chain([body.len()]) {
        let pair = body.get(start..cut).unwrap_or("");
        // A name that is sensitive by the byte split is honoured first, so this
        // mode never redacts less than the byte split would.
        let byte_name = pair.split_once('=').map(|(name, _)| name);
        pairs.push(match (byte_name, grapheme_split(pair)) {
            // The name is scrubbed too: Swift's longer name went through free
            // text whole, so a key-shaped token in it was redacted.
            (Some(name), _) if is_sensitive_query_name(name) => {
                format!("{}={REDACTED}", scrub_free_text(name))
            }
            (_, None) => scrub_free_text(pair),
            (_, Some((name, value))) => scrub_pair(name, value),
        });
        start = cut + 1;
    }
    format!("{prefix}{}", pairs.join("&"))
}

fn is_sensitive_query_name(name: &str) -> bool {
    let decoded = percent_decode(name);
    is_sensitive_name(decoded.as_deref().unwrap_or(name))
}

/// `pair` split at its first `=` that is not joined to the character after it
/// (a combining mark, a format character such as U+200D, or a spacing mark),
/// the split Swift's `firstIndex(of: "=")` made.
fn grapheme_split(pair: &str) -> Option<(&str, &str)> {
    let index = *plain_separators(pair, '=').first()?;
    Some((pair.get(..index)?, pair.get(index + 1..)?))
}

/// What a span, breadcrumb or event-context data key holds, which decides how
/// its value is scrubbed. Checked in this order; the URL and query keys are
/// never sensitive names, so the order is only for `headers`.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum DataKeyPolicy {
    /// `headers`: a dictionary the head scrubs with [`scrub_header_value`].
    Headers,
    /// A fragment key: the whole value goes, whatever its type.
    Fragment,
    /// A whole URL: [`scrub_url`].
    Url,
    /// A query string: [`scrub_query_string`].
    Query,
    /// A credential-shaped name: a String, array or dictionary value goes; a
    /// Bool or number stays.
    Sensitive,
    /// Anything else: Strings are scrubbed as free text, containers walked.
    Plain,
}

/// The policy for one data key. Case-insensitive.
pub fn data_key_policy(key: &str) -> DataKeyPolicy {
    let lowered = key.to_lowercase();
    let lowered = lowered.as_str();
    if lowered == "headers" {
        DataKeyPolicy::Headers
    } else if FRAGMENT_DATA_KEYS.contains(&lowered) {
        DataKeyPolicy::Fragment
    } else if URL_DATA_KEYS.contains(&lowered) {
        DataKeyPolicy::Url
    } else if QUERY_DATA_KEYS.contains(&lowered) {
        DataKeyPolicy::Query
    } else if is_sensitive_name(key) {
        DataKeyPolicy::Sensitive
    } else {
        DataKeyPolicy::Plain
    }
}

/// A String data value under `key`, as it may leave.
pub fn scrub_data_string(key: &str, value: &str) -> String {
    match data_key_policy(key) {
        DataKeyPolicy::Fragment | DataKeyPolicy::Sensitive => REDACTED.to_string(),
        DataKeyPolicy::Url => scrub_url(value),
        DataKeyPolicy::Query => scrub_query_string(value),
        DataKeyPolicy::Headers | DataKeyPolicy::Plain => scrub_free_text(value),
    }
}

struct Patterns {
    user_info: Regex,
    embedded_parameter: Regex,
    auth_scheme: Regex,
    openai_style: Regex,
    groq: Regex,
    google: Regex,
    account_key: Regex,
}

fn patterns() -> Option<&'static Patterns> {
    static PATTERNS: OnceLock<Option<Patterns>> = OnceLock::new();
    PATTERNS
        .get_or_init(|| {
            Some(Patterns {
                // The `user:password@` of any URL in text. The class stops at
                // `/`, `?`, `#` and whitespace, so an `@` later in a path, a
                // query or a following sentence is never mistaken for one.
                user_info: Regex::new(r"(://)[^/?#@\s]*@").ok()?,
                // `?name=value`, `&name=value`, `#name=value`, `;name=value`.
                embedded_parameter: Regex::new(r#"([?&#;])([^=&#;?\s"'<>]+)=([^&#;\s"'<>]*)"#)
                    .ok()?,
                // `Bearer …`, `Basic …`, `Token …` written into text; the
                // leading `\b` and the token itself are checked in
                // `scrub_auth_schemes`. The key patterns below also leave their
                // leading `\b` to `word_start_allowed` (ICU's rule or the
                // `regex` crate's, whichever matches).
                auth_scheme: Regex::new(r"(?i)(Bearer|Basic|Token)\s+").ok()?,
                // OpenAI / Anthropic (`sk-…`, `sk-ant-…`) and ElevenLabs (`sk_…`).
                openai_style: Regex::new(r"sk[-_][A-Za-z0-9_-]{8,}").ok()?,
                groq: Regex::new(r"gsk_[A-Za-z0-9]{8,}").ok()?,
                // Google API keys (Gemini `?key=`).
                google: Regex::new(r"AIza[0-9A-Za-z_-]{20,}").ok()?,
                // The HyperWhisper Account Key: `HW-` and four groups of four.
                // No leading `\b`: in a percent-encoded `%3DHW-` the `D` before
                // it is a word character. The trailing `(?![A-Z0-9])` is
                // checked in `scrub_account_keys`.
                account_key: Regex::new(r"(?i)HW-[A-Z0-9]{4}(?:-[A-Z0-9]{4}){3}").ok()?,
            })
        })
        .as_ref()
}

/// Text from an exception value, a message, a span description or a data
/// value, with every URL's `user:password@` removed and every sensitively
/// named URL parameter's value and key-shaped substring redacted. Everything
/// else is left byte for byte.
pub fn scrub_free_text(text: &str) -> String {
    let Some(p) = patterns() else {
        // Never: the patterns are constants. Fail closed.
        return if text.is_empty() {
            String::new()
        } else {
            REDACTED.to_string()
        };
    };
    // User-info FIRST. A password can hold `;`, `=` or `&`
    // (`alice:abc123;token=xyz@host`): the parameter pass would match
    // `;token=xyz@host/…`, eat the `@`, and leave `abc123` behind.
    let mut result = if text.contains('@') {
        p.user_info.replace_all(text, "$1").into_owned()
    } else {
        text.to_string()
    };
    if result.contains('=') {
        result = redact_embedded_parameters(&p.embedded_parameter, &result);
    }
    result = scrub_auth_schemes(&p.auth_scheme, &result);
    result = replace_at_word_start(&p.openai_style, &result, REDACTED);
    result = replace_at_word_start(&p.groq, &result, REDACTED);
    result = replace_at_word_start(&p.google, &result, REDACTED);
    scrub_account_keys(&p.account_key, &result)
}

fn redact_embedded_parameters(regex: &Regex, text: &str) -> String {
    let mut out = String::with_capacity(text.len());
    let mut cursor = 0;
    for caps in regex.captures_iter(text) {
        let (Some(name), Some(value)) = (caps.get(2), caps.get(3)) else {
            continue;
        };
        let decoded = percent_decode(name.as_str());
        if !is_sensitive_name(decoded.as_deref().unwrap_or(name.as_str())) {
            continue;
        }
        out.push_str(text.get(cursor..value.start()).unwrap_or(""));
        out.push_str(REDACTED);
        cursor = value.end();
    }
    out.push_str(text.get(cursor..).unwrap_or(""));
    out
}

/// ICU `[A-Za-z…]` under `(?i)` also matches the Kelvin sign and the long s.
fn is_ascii_letter_ci(c: char) -> bool {
    c.is_ascii_alphabetic() || c == '\u{212A}' || c == '\u{017F}'
}

fn is_auth_token_char(c: char) -> bool {
    is_ascii_letter_ci(c) || c.is_ascii_digit() || "._~+/=-".contains(c)
}

/// `(?i)\b(Bearer|Basic|Token)\s+(?=[A-Za-z._~+/=-]*[0-9])[A-Za-z0-9._~+/=-]{8,}`
/// → `$1 [redacted]`. The lookahead wants a digit in the token, so prose such
/// as "Basic settings" or "Token refreshing" is left alone.
fn scrub_auth_schemes(regex: &Regex, text: &str) -> String {
    replace_checked(regex, text, |caps, text| {
        let whole = caps.get(0)?;
        if !word_start_allowed(text, whole.start()) {
            return None;
        }
        let scheme = caps.get(1)?;
        let rest = text.get(whole.end()..)?;
        let token_len: usize = rest
            .chars()
            .take_while(|&c| is_auth_token_char(c))
            .map(char::len_utf8)
            .sum();
        let token = rest.get(..token_len)?;
        let has_digit = token.chars().any(|c| c.is_ascii_digit());
        (token.chars().count() >= 8 && has_digit).then(|| {
            (
                whole.end() + token_len,
                format!("{} {REDACTED}", scheme.as_str()),
            )
        })
    })
}

/// The Account Key pattern, with its `(?![A-Z0-9])` (case-insensitive).
fn scrub_account_keys(regex: &Regex, text: &str) -> String {
    replace_checked(regex, text, |caps, text| {
        let whole = caps.get(0)?;
        let next = text.get(whole.end()..)?.chars().next();
        let continues = next.is_some_and(|c| is_ascii_letter_ci(c) || c.is_ascii_digit());
        (!continues).then(|| (whole.end(), REDACTED.to_string()))
    })
}

/// Foundation's `removingPercentEncoding`: `None` when a `%` is not followed
/// by two hex digits or the bytes are not UTF-8.
pub(crate) fn percent_decode(text: &str) -> Option<String> {
    if !text.contains('%') {
        return Some(text.to_string());
    }
    let bytes = text.as_bytes();
    let mut out = Vec::with_capacity(bytes.len());
    let mut index = 0;
    while let Some(&byte) = bytes.get(index) {
        if byte == b'%' {
            let high = hex_value(*bytes.get(index + 1)?)?;
            let low = hex_value(*bytes.get(index + 2)?)?;
            out.push(high << 4 | low);
            index += 3;
        } else {
            out.push(byte);
            index += 1;
        }
    }
    String::from_utf8(out).ok()
}

fn hex_value(byte: u8) -> Option<u8> {
    match byte {
        b'0'..=b'9' => Some(byte - b'0'),
        b'a'..=b'f' => Some(byte - b'a' + 10),
        b'A'..=b'F' => Some(byte - b'A' + 10),
        _ => None,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn rejected_auth_candidate_does_not_hide_a_later_one() {
        assert_eq!(
            scrub_free_text("Token Bearer abc12345xyz"),
            "Token Bearer [redacted]"
        );
        assert_eq!(scrub_free_text("Basic settings"), "Basic settings");
    }

    #[test]
    fn account_key_needs_its_end() {
        assert_eq!(
            scrub_free_text("k=HW-ABCD-EFGH-IJKL-MNOP"),
            "k=[redacted]"
        );
        assert_eq!(
            scrub_free_text("x HW-ABCD-EFGH-IJKL-MNOPQ"),
            "x HW-ABCD-EFGH-IJKL-MNOPQ"
        );
    }

    #[test]
    fn icu_boundary_skips_marks_and_format_characters() {
        assert_eq!(
            scrub_free_text("key: \u{200D}sk-abcdefgh12345678"),
            "key: \u{200D}[redacted]"
        );
        assert_eq!(scrub_free_text("x \u{301}sk-abcdefgh12345678"), "x \u{301}[redacted]");
        assert_eq!(
            scrub_free_text("\u{200D}Bearer abc12345xyz"),
            "\u{200D}Bearer [redacted]"
        );
        assert_eq!(scrub_free_text("ask-abcdefgh12345678"), "ask-abcdefgh12345678");
    }

    #[test]
    fn query_name_runs_past_an_equals_sign_joined_to_a_mark() {
        assert_eq!(
            scrub_query_string("x=\u{301}password=hunter2abc&lang=en"),
            "x=\u{301}password=[redacted]&lang=en"
        );
        assert_eq!(scrub_query_string("a=b=c&lang=en"), "a=b=c&lang=en");
    }

    #[test]
    fn joined_separators_split_like_swift_characters() {
        assert_eq!(scrub_query_string("gsk_abcdefgh1234=\u{200D}"), "[redacted]=\u{200D}");
        assert_eq!(scrub_query_string("password=\u{200B}hunter2abc"), "password=[redacted]");
        assert_eq!(
            scrub_query_string("token=\u{AD}abc123xyz&lang=en"),
            "token=[redacted]&lang=en"
        );
        assert_eq!(scrub_query_string("key=\u{301}v"), "key=[redacted]");
        assert_eq!(
            scrub_query_string("gsk_abcdefgh1234auth=\u{301}"),
            "[redacted]=[redacted]"
        );
        assert_eq!(
            scrub_query_string("token=abc&\u{301}x=hunter2abc"),
            "token=[redacted]"
        );
    }

    #[test]
    fn percent_decode_matches_foundation() {
        assert_eq!(percent_decode("api%5Fkey").as_deref(), Some("api_key"));
        assert_eq!(percent_decode("a%zz"), None);
        assert_eq!(percent_decode("%FF"), None);
    }
}
