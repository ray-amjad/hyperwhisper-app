//! The signed-in user's own directories and bare account name, rewritten to
//! fixed tokens (`%USERPROFILE%`, `$HOME`, `%USER%`, …) everywhere in a string.
//!
//! The Windows (`SentryService.Redaction.cs`, #932/#934) and Linux
//! (`LinuxSentryEventSanitizer.cs`) heads carried the same engine; this is it.
//! The host reads the identifiers from its own OS and names the tokens; the
//! matching is decided here.
//!
//! # The algorithm
//!
//! ONE left-to-right scan over the input. At each position the longest rule
//! that matches wins, its token is emitted, and the cursor jumps past the
//! match; emitted tokens are never re-read, so an account named `User` cannot
//! rewrite the `%USERPROFILE%` that just replaced it. Matching is
//! case-insensitive. A directory must END a path segment (the next character is
//! `\`, `/` or the end), so `/home/bob` does not half-rewrite `/home/bobby`. A
//! bare account name must be a whole word: neither neighbour may be a letter or
//! a decimal digit (.NET `char.IsLetterOrDigit`), so account `ed` leaves
//! `SharedCore` alone but account `bob` is caught in `\bob.docx`,
//! `bob@corp.com` and `(Bob's AirPods)`.
//!
//! # Drifts settled (see `redaction-vectors.json`)
//!
//! * Separators: Windows accepted `\` and `/`, Linux only `/`. Both now (Linux
//!   redacts more).
//! * Ignored directories: Windows dropped anything of three characters or fewer
//!   once trimmed (meant for `C:\`), Linux only `/`. Now only a blank value, a
//!   bare root and a bare drive (`C:`) are ignored (Windows redacts a short
//!   non-root directory it used to skip).
//! * Order: Windows sorted the account name in with the directories by length,
//!   Linux put it last. Longest-first for all (Windows); the two can only
//!   differ when a name and a longer-than-name directory start at one position,
//!   and then the longer match removes more.

use std::sync::OnceLock;

/// One directory the host read from its OS, and the token it becomes.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct DirectoryIdentifier {
    pub path: String,
    pub token: String,
}

/// Everything identifying the signed-in user that the host wants rewritten.
#[derive(Debug, Clone, PartialEq, Eq, Default)]
pub struct UserIdentifiers {
    /// In the host's preferred order; equal-length directories keep it.
    pub directories: Vec<DirectoryIdentifier>,
    /// The bare account name. `None` or blank means no account-name rule.
    pub user_name: Option<String>,
    /// The token the account name becomes (`%USER%`, `$USER`).
    pub user_token: String,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum Boundary {
    DirectorySegment,
    WholeWord,
}

#[derive(Debug, Clone)]
struct Rule {
    identifier: Vec<char>,
    token: String,
    boundary: Boundary,
    utf16_len: usize,
}

/// The compiled rules for one set of identifiers. Build once per event and
/// reuse it for every field.
#[derive(Debug, Clone, Default)]
pub struct IdentifierRules {
    rules: Vec<Rule>,
}

impl IdentifierRules {
    /// The rules for `identifiers`: blank values, bare roots and bare drives
    /// dropped, trailing separators trimmed, longest identifier first.
    pub fn new(identifiers: &UserIdentifiers) -> Self {
        let mut rules = Vec::new();
        for directory in &identifiers.directories {
            if directory.path.trim().is_empty() {
                continue;
            }
            let trimmed = directory.path.trim_end_matches(is_separator);
            if trimmed.trim().is_empty() || is_bare_drive(trimmed) {
                continue;
            }
            rules.push(Rule::new(
                trimmed,
                &directory.token,
                Boundary::DirectorySegment,
            ));
        }
        if let Some(name) = identifiers.user_name.as_deref() {
            if !name.trim().is_empty() {
                rules.push(Rule::new(name, &identifiers.user_token, Boundary::WholeWord));
            }
        }
        // Stable: equal lengths keep insertion order (directories, then name).
        // UTF-16 length, as both .NET heads sorted.
        rules.sort_by(|a, b| b.utf16_len.cmp(&a.utf16_len));
        IdentifierRules { rules }
    }

    /// True when there is nothing to rewrite.
    pub fn is_empty(&self) -> bool {
        self.rules.is_empty()
    }

    /// `text` with every bounded, case-insensitive occurrence of an identifier
    /// replaced by its token. Total: never panics, for any input.
    pub fn redact(&self, text: &str) -> String {
        if text.is_empty() || self.rules.is_empty() {
            return text.to_string();
        }
        let chars: Vec<char> = text.chars().collect();
        let mut out = String::with_capacity(text.len());
        let mut index = 0;
        while let Some(&current) = chars.get(index) {
            match self.match_at(&chars, index) {
                Some((length, token)) => {
                    out.push_str(token);
                    index += length;
                }
                None => {
                    out.push(current);
                    index += 1;
                }
            }
        }
        out
    }

    fn match_at(&self, chars: &[char], index: usize) -> Option<(usize, &str)> {
        self.rules.iter().find_map(|rule| {
            let length = rule.identifier.len();
            let end = index.checked_add(length)?;
            let candidate = chars.get(index..end)?;
            let equal = candidate
                .iter()
                .zip(&rule.identifier)
                .all(|(&a, &b)| chars_equal_ignore_case(a, b));
            (equal && is_bounded(chars, index, end, rule.boundary))
                .then_some((length, rule.token.as_str()))
        })
    }
}

impl Rule {
    fn new(identifier: &str, token: &str, boundary: Boundary) -> Self {
        Rule {
            identifier: identifier.chars().collect(),
            token: token.to_string(),
            boundary,
            utf16_len: identifier.encode_utf16().count(),
        }
    }
}

/// One-shot form of [`IdentifierRules::redact`].
pub fn redact_user_identifiers(text: &str, identifiers: &UserIdentifiers) -> String {
    IdentifierRules::new(identifiers).redact(text)
}

fn is_separator(c: char) -> bool {
    c == '\\' || c == '/'
}

/// `C:` (what `C:\` and `D:/` trim to): replacing it would mangle every path
/// on the drive for no privacy gain.
fn is_bare_drive(trimmed: &str) -> bool {
    let mut chars = trimmed.chars();
    matches!(
        (chars.next(), chars.next(), chars.next()),
        (Some(letter), Some(':'), None) if letter.is_ascii_alphabetic()
    )
}

fn is_bounded(chars: &[char], start: usize, end: usize, boundary: Boundary) -> bool {
    let after_ok = |test: fn(char) -> bool| chars.get(end).is_none_or(|&c| test(c));
    match boundary {
        Boundary::DirectorySegment => after_ok(is_separator),
        Boundary::WholeWord => {
            let before_ok = start
                .checked_sub(1)
                .and_then(|i| chars.get(i))
                .is_none_or(|&c| is_word_boundary(c));
            before_ok && after_ok(is_word_boundary)
        }
    }
}

/// A character an account name cannot run across: anything .NET's
/// `char.IsLetterOrDigit` says no to (Unicode letters `L*` and decimal digits
/// `Nd`). A character outside the BMP is two UTF-16 surrogates in .NET, and a
/// surrogate is neither, so it is a boundary here too.
fn is_word_boundary(c: char) -> bool {
    !is_letter_or_digit(c)
}

fn is_letter_or_digit(c: char) -> bool {
    if c.is_ascii() {
        return c.is_ascii_alphanumeric();
    }
    if u32::from(c) > 0xFFFF {
        return false;
    }
    static LETTER_OR_DIGIT: OnceLock<Option<regex::Regex>> = OnceLock::new();
    match LETTER_OR_DIGIT.get_or_init(|| regex::Regex::new(r"^[\p{L}\p{Nd}]$").ok()) {
        Some(regex) => {
            let mut buffer = [0u8; 4];
            regex.is_match(c.encode_utf8(&mut buffer))
        }
        // Never: the pattern is a constant. The fallback treats every
        // non-ASCII character as a boundary, which only ever redacts more.
        None => false,
    }
}

/// .NET `OrdinalIgnoreCase` on one character: simple (one-to-one) upper-case
/// mapping, so `ß` stays `ß`. Rust only exposes the FULL mappings, which keep
/// a character whose upper case is two characters (`ᾀ` → `ἈΙ`) where .NET maps
/// it to one (`ᾈ`); the lower-case comparison catches those pairs.
fn chars_equal_ignore_case(a: char, b: char) -> bool {
    a == b || simple_upper(a) == simple_upper(b) || simple_lower(a) == simple_lower(b)
}

fn simple_lower(c: char) -> char {
    if c.is_ascii() {
        return c.to_ascii_lowercase();
    }
    let mut lower = c.to_lowercase();
    match (lower.next(), lower.next()) {
        (Some(single), None) => single,
        _ => c,
    }
}

fn simple_upper(c: char) -> char {
    if c.is_ascii() {
        return c.to_ascii_uppercase();
    }
    let mut upper = c.to_uppercase();
    match (upper.next(), upper.next()) {
        (Some(single), None) => single,
        _ => c,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn windows(text: &str, user: &str) -> String {
        redact_user_identifiers(
            text,
            &UserIdentifiers {
                directories: vec![
                    DirectoryIdentifier {
                        path: r"C:\Users\bob".into(),
                        token: "%USERPROFILE%".into(),
                    },
                    DirectoryIdentifier {
                        path: r"C:\Users\bob\AppData\Local".into(),
                        token: "%LOCALAPPDATA%".into(),
                    },
                ],
                user_name: Some(user.into()),
                user_token: "%USER%".into(),
            },
        )
    }

    #[test]
    fn longest_directory_wins_and_segments_bound() {
        assert_eq!(
            windows(r"C:\Users\bob\AppData\Local\Programs\x.dll", "bob"),
            r"%LOCALAPPDATA%\Programs\x.dll"
        );
        assert_eq!(
            windows(r"C:\Users\bob\AppData\LocalLow\x.log", "bob"),
            r"%USERPROFILE%\AppData\LocalLow\x.log"
        );
        assert_eq!(windows(r"C:\Users\bobby\x", "bob"), r"C:\Users\bobby\x");
    }

    #[test]
    fn whole_word_keeps_diagnosis() {
        assert_eq!(
            windows("HyperWhisper.SharedCore.dll (0x800711C7)", "ed"),
            "HyperWhisper.SharedCore.dll (0x800711C7)"
        );
        assert_eq!(windows("Headset (Bob's AirPods)", "bob"), "Headset (%USER%'s AirPods)");
        assert_eq!(windows("bob²", "bob"), "%USER%²");
    }

    #[test]
    fn greek_iota_subscript_pairs_match_like_ordinal_ignore_case() {
        assert_eq!(windows("user \u{1F88}bc here", "\u{1F80}bc"), "user %USER% here");
    }

    #[test]
    fn bare_drive_and_blank_are_not_rules() {
        let rules = IdentifierRules::new(&UserIdentifiers {
            directories: vec![DirectoryIdentifier {
                path: r"C:\".into(),
                token: "%USERPROFILE%".into(),
            }],
            user_name: Some("  ".into()),
            user_token: "%USER%".into(),
        });
        assert!(rules.is_empty());
    }
}
