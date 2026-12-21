//! One recent-log line, scrubbed before it rides along with an error report:
//! the rules of the macOS `AppLogger.sanitizeLogLine`, moved here unchanged.
//!
//! Defence in depth: log lines should not hold personal data, but this catches
//! anything that slipped through. In order: macOS home paths, IPv4 addresses,
//! transcript-shaped content after a `text:` / `transcript=` style key, the two
//! retired preview formats, then email addresses.
//!
//! ICU's `.` stops at every line terminator (`\n`, `\v`, `\f`, `\r`, U+0085,
//! U+2028, U+2029); the `regex` crate's stops only at `\n`, so the two `.*`
//! patterns spell the class out. ICU folds case fully, so `(?i)message` also
//! matched `meßage`; that spelling is written out. A leading `\b` is checked by
//! `word_start_allowed`, which accepts ICU's boundary as well as the `regex`
//! crate's.

use std::sync::OnceLock;

use regex::Regex;

/// What a redacted content run becomes.
pub const CONTENT_REDACTED: &str = "[CONTENT_REDACTED]";

struct Rule {
    regex: Regex,
    template: &'static str,
    /// The ICU pattern began with `\b`; checked by `word_start_allowed`.
    word_start: bool,
}

fn rules() -> Option<&'static [Rule]> {
    static RULES: OnceLock<Option<Vec<Rule>>> = OnceLock::new();
    RULES
        .get_or_init(|| {
            let table: [(&str, &'static str, bool); 7] = [
                // `/Users/<name>/…` → `/Users/[REDACTED]/…`.
                (r"/Users/[^/\s]+/", "/Users/[REDACTED]/", false),
                (r"\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}\b", "[IP_REDACTED]", true),
                // Free-text messages use `key: value`; the app's own lines use
                // `key=value`. `message=` is left out of the `=` list on
                // purpose: error lines end in `message=<localizedDescription>`,
                // which is allowed metadata. The word boundary keeps
                // `context=` and `hasContext=` out of both.
                (
                    r"(?i)(text|transcript|content|prompt|me(?:ss|\u{DF})age)\b:\s*[^\n\r]{20,}",
                    CONTENT_REDACTED,
                    true,
                ),
                (
                    r"(?i)(text|transcript|content|prompt)\b=\s*[^\n\r]{20,}",
                    CONTENT_REDACTED,
                    true,
                ),
                (
                    "(?i)Full text:\\s*[^\\n\\x0B\\x0C\\r\\u{85}\\u{2028}\\u{2029}]*",
                    CONTENT_REDACTED,
                    false,
                ),
                (
                    "(?i)Text preview:\\s*[^\\n\\x0B\\x0C\\r\\u{85}\\u{2028}\\u{2029}]*",
                    CONTENT_REDACTED,
                    false,
                ),
                (
                    r"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}\b",
                    "[EMAIL_REDACTED]",
                    true,
                ),
            ];
            table
                .into_iter()
                .map(|(pattern, template, word_start)| {
                    Regex::new(pattern).ok().map(|regex| Rule {
                        regex,
                        template,
                        word_start,
                    })
                })
                .collect()
        })
        .as_deref()
}

/// `line` with home paths, IPv4 addresses, transcript-shaped content and email
/// addresses redacted. Total: never panics.
pub fn sanitize_log_line(line: &str) -> String {
    let Some(rules) = rules() else {
        // Never: the patterns are constants. Fail closed.
        return if line.is_empty() {
            String::new()
        } else {
            CONTENT_REDACTED.to_string()
        };
    };
    let mut result = line.to_string();
    for rule in rules {
        // The templates are literal text.
        result = if rule.word_start {
            crate::replace_at_word_start(&rule.regex, &result, rule.template)
        } else {
            rule.regex
                .replace_all(&result, regex::NoExpand(rule.template))
                .into_owned()
        };
    }
    result
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn keeps_message_metadata_but_not_transcripts() {
        assert_eq!(
            sanitize_log_line("failed message=The network connection was lost."),
            "failed message=The network connection was lost."
        );
        assert_eq!(
            sanitize_log_line("transcript=hello there this is a long dictation"),
            CONTENT_REDACTED
        );
    }

    #[test]
    fn icu_case_folding_and_boundaries() {
        assert_eq!(
            sanitize_log_line("me\u{DF}age: this is a long dictated sentence here"),
            CONTENT_REDACTED
        );
        assert_eq!(
            sanitize_log_line("ip \u{200D}192.168.1.10 end"),
            "ip \u{200D}[IP_REDACTED] end"
        );
        assert_eq!(
            sanitize_log_line("mail \u{301}bob@example.com end"),
            "mail \u{301}[EMAIL_REDACTED] end"
        );
        assert_eq!(sanitize_log_line("v1234.5.6.7"), "v1234.5.6.7");
    }
}
