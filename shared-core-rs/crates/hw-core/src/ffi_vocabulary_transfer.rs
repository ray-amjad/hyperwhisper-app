//! UniFFI surface for vocabulary import and export as CSV and TXT
//! (`hw_text::vocab_transfer`, issue #2409).
//!
//! Follows the `ffi_phonetic` / `ffi_stats` shape: the leaf crate's types are
//! mirrored here as owned `uniffi::Record`s with `From` impls, so `hw-text`
//! stays a plain crate with no UniFFI in it.
//!
//! The whole file crosses the boundary at once: one call to read a file, one
//! to write one. The merge into the store stays per-head (Core Data on macOS,
//! EF Core on Windows and Linux), because it runs inside each head's own
//! transaction.
//!
//! # The `Hw` prefix is not cosmetic
//!
//! `VocabularyTransferEntry` is the name of the Swift struct and the C# record
//! the heads already pass around. `Hw` keeps the FFI record visibly distinct at
//! every call site, and `HwVocabularyEntry` is taken by `ffi_phonetic`.

use hw_text::vocab_transfer as vt;

/// The two file formats. The head picks one from the file extension.
#[derive(uniffi::Enum, Clone, Copy)]
pub enum HwVocabularyTransferFormat {
    Csv,
    Txt,
}

impl From<HwVocabularyTransferFormat> for vt::TransferFormat {
    fn from(format: HwVocabularyTransferFormat) -> Self {
        match format {
            HwVocabularyTransferFormat::Csv => vt::TransferFormat::Csv,
            HwVocabularyTransferFormat::Txt => vt::TransferFormat::Txt,
        }
    }
}

/// One vocabulary term as a transfer file holds it. `None` means no replacement.
#[derive(uniffi::Record, Clone, Debug, PartialEq)]
pub struct HwVocabularyTransferEntry {
    pub word: String,
    pub replacement: Option<String>,
}

impl From<&HwVocabularyTransferEntry> for vt::TransferEntry {
    fn from(entry: &HwVocabularyTransferEntry) -> Self {
        vt::TransferEntry {
            word: entry.word.clone(),
            replacement: entry.replacement.clone(),
        }
    }
}

impl From<vt::TransferEntry> for HwVocabularyTransferEntry {
    fn from(entry: vt::TransferEntry) -> Self {
        HwVocabularyTransferEntry {
            word: entry.word,
            replacement: entry.replacement,
        }
    }
}

/// The rows a file holds, in file order, and how many words were dropped for
/// being longer than [`vocabulary_max_word_chars`].
#[derive(uniffi::Record, Debug, PartialEq)]
pub struct HwVocabularyTransferParse {
    pub entries: Vec<HwVocabularyTransferEntry>,
    pub skipped: u32,
}

/// Why a vocabulary file could not be read.
#[derive(uniffi::Error, Debug, PartialEq)]
pub enum HwVocabularyTransferError {
    /// The bytes are not valid UTF-8.
    NotUtf8,
}

impl std::fmt::Display for HwVocabularyTransferError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            HwVocabularyTransferError::NotUtf8 => f.write_str("The file is not UTF-8 text."),
        }
    }
}

/// The file's text for `entries`, in `format`. The host encodes it as UTF-8
/// without a byte-order mark.
#[uniffi::export]
pub fn vocabulary_transfer_write(
    format: HwVocabularyTransferFormat,
    entries: Vec<HwVocabularyTransferEntry>,
) -> String {
    let entries: Vec<vt::TransferEntry> = entries.iter().map(Into::into).collect();
    vt::write(format.into(), &entries)
}

/// The rows `text` holds, in file order, before the merge into the store.
#[uniffi::export]
pub fn vocabulary_transfer_read(
    format: HwVocabularyTransferFormat,
    text: String,
) -> HwVocabularyTransferParse {
    let parse = vt::read(format.into(), &text);
    HwVocabularyTransferParse {
        entries: parse.entries.into_iter().map(Into::into).collect(),
        skipped: parse.skipped,
    }
}

/// A file's bytes as text: strict UTF-8, one leading byte-order mark dropped.
#[uniffi::export]
pub fn vocabulary_transfer_decode(bytes: Vec<u8>) -> Result<String, HwVocabularyTransferError> {
    vt::decode(&bytes).map_err(|_| HwVocabularyTransferError::NotUtf8)
}

/// The longest word a vocabulary row may hold, in UTF-16 code units (#2390).
#[uniffi::export]
pub fn vocabulary_max_word_chars() -> u32 {
    vt::MAX_WORD_CHARS as u32
}
