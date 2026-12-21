//! Vocabulary import and export as CSV and TXT (issue #2409), in one place.
//!
//! Until this module, the format lived twice: `VocabularyTransfer.swift` on
//! macOS and `VocabularyTransfer.cs` in `app/shared-dotnet` (Windows and
//! Linux). Both were pinned by `shared-conformance/vocabulary-transfer-vectors.json`
//! and both now call these functions through `hw-core`. The vector file stays
//! the contract; `hw-core/tests/vocabulary_transfer_vectors.rs` drives it here,
//! and the Swift and C# vector tests still drive it through the bindings.
//!
//! # The format
//!
//! * CSV is UTF-8 RFC 4180, header `word,replacement`, CRLF rows; a field is
//!   quoted only when it holds a comma, a double quote, CR or LF. The reader
//!   accepts a BOM, LF, CRLF or a lone CR, no header, one column, extra columns
//!   (ignored) and blank rows (ignored). The first non-blank row is the header
//!   when its first field is `word` (any case).
//! * TXT is UTF-8, LF rows, one term per line, a replacement after the first
//!   tab. In the replacement a backslash is written `\\` and a line break `\n`;
//!   any other backslash reads as itself. A tab inside a word is written as a
//!   space.
//! * Both readers trim words and replacements, treat a blank replacement as
//!   none, split a word that spans lines into one word per line with the same
//!   replacement (#1777), skip blank words, and skip (and count) words longer
//!   than [`MAX_WORD_CHARS`] UTF-16 code units (#2390).
//!
//! # What is deliberately NOT here
//!
//! The merge into the store (Core Data on macOS, EF Core on Windows and Linux),
//! file pickers and file I/O. Those are per-head; the decision of what a file
//! *says* is not.
//!
//! # Whitespace and line breaks
//!
//! `str::trim` trims the Unicode `White_Space` property, which is the set .NET's
//! `string.Trim()` and Foundation's `.whitespacesAndNewlines` both trim for every
//! character a vocabulary file can realistically hold. [`LINE_BREAKS`] is
//! Foundation's `CharacterSet.newlines`, which `VocabularyWords.SplitLines` and
//! `PersistenceController.vocabularyWordLines` already shared.

/// The longest word a vocabulary row may hold, in UTF-16 code units — the unit
/// .NET's `string.Length` counts and macOS counts with `utf16.count`, so every
/// head skips the same words (#2390).
pub const MAX_WORD_CHARS: usize = 1000;

/// Foundation's `CharacterSet.newlines`: the characters that split one typed or
/// imported word into several (#1777).
pub const LINE_BREAKS: [char; 7] = [
    '\n', '\u{000B}', '\u{000C}', '\r', '\u{0085}', '\u{2028}', '\u{2029}',
];

const BOM: char = '\u{FEFF}';

/// The two file formats. The head picks one from the file extension.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum TransferFormat {
    Csv,
    Txt,
}

/// One vocabulary term as a transfer file holds it. `None` means no replacement.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct TransferEntry {
    pub word: String,
    pub replacement: Option<String>,
}

/// The rows a file holds, in file order, and how many over-long words were dropped.
#[derive(Debug, Clone, PartialEq, Eq, Default)]
pub struct TransferParse {
    pub entries: Vec<TransferEntry>,
    pub skipped: u32,
}

/// The bytes are not UTF-8 text.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct NotUtf8;

/// One trimmed word per non-empty line. Blank input gives no words.
pub fn split_word_lines(text: &str) -> Vec<String> {
    text.split(|c| LINE_BREAKS.contains(&c))
        .map(str::trim)
        .filter(|line| !line.is_empty())
        .map(str::to_owned)
        .collect()
}

/// Strict UTF-8 decode; one leading byte-order mark is dropped.
pub fn decode(bytes: &[u8]) -> Result<String, NotUtf8> {
    let text = std::str::from_utf8(bytes).map_err(|_| NotUtf8)?;
    Ok(strip_bom(text).to_owned())
}

pub fn write(format: TransferFormat, entries: &[TransferEntry]) -> String {
    match format {
        TransferFormat::Csv => write_csv(entries),
        TransferFormat::Txt => write_txt(entries),
    }
}

pub fn read(format: TransferFormat, text: &str) -> TransferParse {
    match format {
        TransferFormat::Csv => read_csv(text),
        TransferFormat::Txt => read_txt(text),
    }
}

/// `word,replacement` header, then one CRLF row per entry.
pub fn write_csv(entries: &[TransferEntry]) -> String {
    let mut out = String::from("word,replacement\r\n");
    for entry in entries {
        push_csv_field(&mut out, &entry.word);
        out.push(',');
        push_csv_field(&mut out, entry.replacement.as_deref().unwrap_or(""));
        out.push_str("\r\n");
    }
    out
}

/// One LF line per entry; a replacement follows a tab, with `\` and line breaks escaped.
pub fn write_txt(entries: &[TransferEntry]) -> String {
    let mut out = String::new();
    for entry in entries {
        // A word is one line already (#1777); a tab would split it from itself on the way back.
        out.extend(entry.word.chars().map(|c| if c == '\t' { ' ' } else { c }));
        if let Some(replacement) = entry.replacement.as_deref().filter(|r| !r.is_empty()) {
            out.push('\t');
            let mut chars = replacement.chars().peekable();
            while let Some(c) = chars.next() {
                match c {
                    '\\' => out.push_str("\\\\"),
                    // CRLF and a lone CR are one line break: the format has one escape.
                    '\r' => {
                        if chars.peek() == Some(&'\n') {
                            chars.next();
                        }
                        out.push_str("\\n");
                    }
                    '\n' => out.push_str("\\n"),
                    other => out.push(other),
                }
            }
        }
        out.push('\n');
    }
    out
}

pub fn read_csv(text: &str) -> TransferParse {
    // Blank rows go first, so a blank line above the header still finds the header.
    let rows: Vec<Vec<String>> = csv_rows(strip_bom(text))
        .into_iter()
        .filter(|fields| !fields.iter().all(|field| field.trim().is_empty()))
        .collect();
    let mut builder = EntryBuilder::default();
    for (index, fields) in rows.iter().enumerate() {
        if index == 0 && fields[0].trim().to_lowercase() == "word" {
            continue;
        }
        builder.add(&fields[0], fields.get(1).map(String::as_str));
    }
    builder.finish()
}

pub fn read_txt(text: &str) -> TransferParse {
    let mut builder = EntryBuilder::default();
    for line in txt_lines(strip_bom(text)) {
        match line.split_once('\t') {
            Some((word, rest)) => builder.add(word, Some(&unescape_txt(rest))),
            None => builder.add(line, None),
        }
    }
    builder.finish()
}

fn strip_bom(text: &str) -> &str {
    text.strip_prefix(BOM).unwrap_or(text)
}

fn push_csv_field(out: &mut String, value: &str) {
    if value.contains([',', '"', '\r', '\n']) {
        out.push('"');
        out.push_str(&value.replace('"', "\"\""));
        out.push('"');
    } else {
        out.push_str(value);
    }
}

/// Splits on CRLF, LF or a lone CR. A trailing empty line is not a line.
fn txt_lines(text: &str) -> Vec<&str> {
    let mut lines = Vec::new();
    let mut start = 0;
    let bytes = text.as_bytes();
    let mut index = 0;
    while index < bytes.len() {
        match bytes[index] {
            b'\r' => {
                lines.push(&text[start..index]);
                if bytes.get(index + 1) == Some(&b'\n') {
                    index += 1;
                }
                start = index + 1;
            }
            b'\n' => {
                lines.push(&text[start..index]);
                start = index + 1;
            }
            _ => {}
        }
        index += 1;
    }
    if start < text.len() {
        lines.push(&text[start..]);
    }
    lines
}

/// `\\` is a backslash, `\n` a line break, read left to right; any other backslash is itself.
fn unescape_txt(value: &str) -> String {
    let mut out = String::with_capacity(value.len());
    let mut chars = value.chars().peekable();
    while let Some(c) = chars.next() {
        if c != '\\' {
            out.push(c);
            continue;
        }
        match chars.peek() {
            Some('\\') => {
                chars.next();
                out.push('\\');
            }
            Some('n') => {
                chars.next();
                out.push('\n');
            }
            _ => out.push('\\'),
        }
    }
    out
}

/// RFC 4180 records. LF, CRLF and a lone CR end a record outside quotes. Lenient
/// where the RFC is not: a quote inside an unquoted field is kept as text, text
/// after a closing quote joins the field, and an unclosed quote runs to the end.
fn csv_rows(text: &str) -> Vec<Vec<String>> {
    let mut rows = Vec::new();
    let mut row: Vec<String> = Vec::new();
    let mut field = String::new();
    let mut in_quotes = false;
    let mut field_started = false;
    let mut chars = text.chars().peekable();
    while let Some(c) = chars.next() {
        if in_quotes {
            if c != '"' {
                field.push(c);
            } else if chars.peek() == Some(&'"') {
                chars.next();
                field.push('"');
            } else {
                in_quotes = false;
            }
            continue;
        }
        match c {
            '"' if !field_started => {
                in_quotes = true;
                field_started = true;
            }
            ',' => {
                row.push(std::mem::take(&mut field));
                field_started = false;
            }
            '\r' | '\n' => {
                if c == '\r' && chars.peek() == Some(&'\n') {
                    chars.next();
                }
                row.push(std::mem::take(&mut field));
                rows.push(std::mem::take(&mut row));
                field_started = false;
            }
            other => {
                field.push(other);
                field_started = true;
            }
        }
    }
    if field_started || !field.is_empty() || !row.is_empty() {
        row.push(field);
        rows.push(row);
    }
    rows
}

#[derive(Default)]
struct EntryBuilder {
    entries: Vec<TransferEntry>,
    skipped: u32,
}

impl EntryBuilder {
    fn add(&mut self, word: &str, replacement: Option<&str>) {
        let replacement = replacement
            .map(str::trim)
            .filter(|r| !r.is_empty())
            .map(str::to_owned);
        for line in split_word_lines(word) {
            if line.encode_utf16().count() > MAX_WORD_CHARS {
                self.skipped += 1;
            } else {
                self.entries.push(TransferEntry {
                    word: line,
                    replacement: replacement.clone(),
                });
            }
        }
    }

    fn finish(self) -> TransferParse {
        TransferParse {
            entries: self.entries,
            skipped: self.skipped,
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn entry(word: &str, replacement: Option<&str>) -> TransferEntry {
        TransferEntry {
            word: word.into(),
            replacement: replacement.map(Into::into),
        }
    }

    #[test]
    fn decode_rejects_invalid_utf8_and_drops_one_bom() {
        assert_eq!(decode(&[0xff, 0xfe, 0x41]), Err(NotUtf8));
        assert_eq!(decode("\u{FEFF}a".as_bytes()).unwrap(), "a");
        assert_eq!(decode(b"").unwrap(), "");
    }

    #[test]
    fn over_long_words_are_counted_in_utf16_units() {
        // 500 rockets are 1000 UTF-16 units (kept); 501 are 1002 (skipped).
        let kept = "\u{1F680}".repeat(500);
        let dropped = "\u{1F680}".repeat(501);
        let parse = read_txt(&format!("{kept}\n{dropped}\n"));
        assert_eq!(parse.entries, vec![entry(&kept, None)]);
        assert_eq!(parse.skipped, 1);
    }

    #[test]
    fn split_word_lines_uses_foundation_newlines() {
        assert_eq!(
            split_word_lines(" a \u{2028}b\u{85}\u{0B}c\r\n"),
            vec!["a", "b", "c"]
        );
        assert!(split_word_lines("  ").is_empty());
    }

    #[test]
    fn unclosed_quote_runs_to_end_of_file() {
        let parse = read_csv("\"a,b\nc");
        assert_eq!(parse.entries, vec![entry("a,b", None), entry("c", None)]);
    }

    #[test]
    fn txt_lone_cr_in_replacement_is_written_as_one_escape() {
        assert_eq!(write_txt(&[entry("w", Some("a\r\nb\rc"))]), "w\ta\\nb\\nc\n");
    }
}
