//! Conformance-vector tests for vocabulary import and export (#2409).
//!
//! `shared-conformance/vocabulary-transfer-vectors.json` is the cross-platform
//! contract. Until the format moved into `hw-text`, only the Swift and C#
//! copies read it; now the one implementation is checked here, through the same
//! functions the bindings export, and the Swift
//! (`VocabularyTransferVectorTests.swift`) and C# (`VocabularyTransferTests.cs`)
//! suites keep checking it through the bindings.

use std::path::PathBuf;

use hyperwhisper_core::ffi_vocabulary_transfer::{
    vocabulary_max_word_chars, vocabulary_transfer_decode, vocabulary_transfer_read,
    vocabulary_transfer_write, HwVocabularyTransferEntry, HwVocabularyTransferError,
    HwVocabularyTransferFormat as Format,
};
use serde::Deserialize;

#[derive(Deserialize)]
struct Entry {
    word: String,
    replacement: Option<String>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Vectors {
    round_trip: RoundTrip,
    csv_import: Vec<ImportCase>,
    txt_import: Vec<ImportCase>,
}

#[derive(Deserialize)]
struct RoundTrip {
    entries: Vec<Entry>,
    csv: String,
    txt: String,
}

#[derive(Deserialize)]
struct ImportCase {
    name: String,
    input: String,
    expected: Vec<Entry>,
    skipped: u32,
}

fn vectors() -> Vectors {
    let path = PathBuf::from(env!("CARGO_MANIFEST_DIR"))
        .join("../../../shared-conformance/vocabulary-transfer-vectors.json");
    let json = std::fs::read_to_string(&path).expect("read vocabulary-transfer-vectors.json");
    serde_json::from_str(&json).expect("parse vocabulary-transfer-vectors.json")
}

fn hw(entries: &[Entry]) -> Vec<HwVocabularyTransferEntry> {
    entries
        .iter()
        .map(|e| HwVocabularyTransferEntry {
            word: e.word.clone(),
            replacement: e.replacement.clone(),
        })
        .collect()
}

#[test]
fn writers_match_the_golden_files_byte_for_byte() {
    let v = vectors();
    let entries = hw(&v.round_trip.entries);
    assert_eq!(vocabulary_transfer_write(Format::Csv, entries.clone()), v.round_trip.csv);
    assert_eq!(vocabulary_transfer_write(Format::Txt, entries), v.round_trip.txt);
}

#[test]
fn readers_round_trip_the_golden_files() {
    let v = vectors();
    let expected = hw(&v.round_trip.entries);
    for (format, text) in [(Format::Csv, &v.round_trip.csv), (Format::Txt, &v.round_trip.txt)] {
        let parse = vocabulary_transfer_read(format, text.clone());
        assert_eq!(parse.entries, expected);
        assert_eq!(parse.skipped, 0);
    }
}

#[test]
fn import_cases_parse_as_expected() {
    let v = vectors();
    let cases = v
        .csv_import
        .iter()
        .map(|c| (Format::Csv, c))
        .chain(v.txt_import.iter().map(|c| (Format::Txt, c)));
    let mut count = 0;
    for (format, case) in cases {
        let parse = vocabulary_transfer_read(format, case.input.clone());
        assert_eq!(parse.entries, hw(&case.expected), "{}", case.name);
        assert_eq!(parse.skipped, case.skipped, "{}", case.name);
        count += 1;
    }
    assert!(count >= 14, "the vector file lost cases: {count}");
}

#[test]
fn decode_is_strict_utf8_and_drops_a_bom() {
    assert_eq!(
        vocabulary_transfer_decode(vec![0xC3, 0x28]),
        Err(HwVocabularyTransferError::NotUtf8)
    );
    assert_eq!(
        vocabulary_transfer_decode("\u{FEFF}word\n".as_bytes().to_vec()).as_deref(),
        Ok("word\n")
    );
    assert_eq!(vocabulary_max_word_chars(), 1000);
}
