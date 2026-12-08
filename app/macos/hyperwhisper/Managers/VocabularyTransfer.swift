//
//  VocabularyTransfer.swift
//  hyperwhisper
//
//  Vocabulary import and export as CSV or TXT (issue #2409).
//
//  The format is shared by every head and pinned by
//  `shared-conformance/vocabulary-transfer-vectors.json`:
//
//  - CSV: UTF-8, RFC 4180, header `word,replacement`, CRLF rows. A field is
//    quoted only when it holds a comma, a double quote, CR or LF. The reader
//    accepts a BOM, LF or CRLF, no header, one column, extra columns (ignored)
//    and blank rows (ignored). The first row is the header when its first
//    field is `word` (any case).
//  - TXT: UTF-8, LF rows, one term per line, a replacement after the first
//    tab. In the replacement a backslash is written `\\` and a line break
//    `\n`; any other backslash reads as itself. A tab in a word is written as
//    a space.
//  - Both readers trim words and replacements, treat a blank replacement as
//    none, split a word that spans lines into one word per line with the same
//    replacement (#1777, via `PersistenceController.vocabularyWordLines`), skip
//    blank words, and skip (and count) words over
//    `PersistenceController.vocabularyMaxWordChars` characters (#2390).
//
//  Reading and writing are the shared Rust core's (`hw_text::vocab_transfer`
//  through the UniFFI binding), the same code Windows and Linux call. The
//  merge into the store lives in `PersistenceController+VocabularyTransfer.swift`.
//

import Foundation
import UniformTypeIdentifiers

/// One vocabulary term as it travels through a CSV or TXT file.
struct VocabularyTransferEntry: Equatable, Sendable {
    let word: String
    /// `nil` means the term has no replacement.
    let replacement: String?
}

/// The file formats the Vocabulary page reads and writes.
enum VocabularyTransferFormat: Sendable {
    case csv
    case txt

    /// The format for a file name's extension, or `nil` for anything else.
    init?(fileExtension: String) {
        switch fileExtension.lowercased() {
        case "csv": self = .csv
        case "txt": self = .txt
        default: return nil
        }
    }

    var fileExtension: String {
        switch self {
        case .csv: return "csv"
        case .txt: return "txt"
        }
    }

    var contentType: UTType {
        switch self {
        case .csv: return .commaSeparatedText
        case .txt: return .plainText
        }
    }
}

/// The parsed rows of a file, before the merge into the store.
struct VocabularyTransferParseResult: Equatable, Sendable {
    /// Rows in file order. A word that spans lines is already one row per line.
    let entries: [VocabularyTransferEntry]
    /// Words dropped for being longer than `vocabularyMaxWordChars`.
    let skipped: Int
}

/// Why a vocabulary file could not be read.
enum VocabularyTransferError: Error, Equatable {
    /// The bytes are not valid UTF-8.
    case notUTF8
}

enum VocabularyTransfer {

    /// Default file name the Export panel offers.
    static let defaultExportFileName = "HyperWhisper Vocabulary.csv"

    // MARK: - Writing
    //
    // The format itself is the shared Rust core's (`hw_text::vocab_transfer`),
    // the same code the Windows and Linux heads call. This file keeps the Swift
    // value types the Vocabulary page and the store merge already use.

    static func write(_ entries: [VocabularyTransferEntry], as format: VocabularyTransferFormat) -> String {
        vocabularyTransferWrite(
            format: format.rustFormat,
            entries: entries.map { HwVocabularyTransferEntry(word: $0.word, replacement: $0.replacement) }
        )
    }

    /// `word,replacement` header, then one CRLF row per entry.
    static func writeCSV(_ entries: [VocabularyTransferEntry]) -> String {
        write(entries, as: .csv)
    }

    /// One LF line per entry; a replacement follows a tab, with `\` and line
    /// breaks escaped.
    static func writeTXT(_ entries: [VocabularyTransferEntry]) -> String {
        write(entries, as: .txt)
    }

    // MARK: - Reading

    /// Decodes `data` as UTF-8 (dropping a leading BOM) and parses it.
    static func read(_ data: Data, as format: VocabularyTransferFormat) throws -> VocabularyTransferParseResult {
        parse(try decode(data), as: format)
    }

    /// Strict UTF-8 decode; a leading byte-order mark is dropped.
    static func decode(_ data: Data) throws -> String {
        do {
            return try vocabularyTransferDecode(bytes: data)
        } catch is HwVocabularyTransferError {
            throw VocabularyTransferError.notUTF8
        }
    }

    static func readCSV(_ text: String) -> VocabularyTransferParseResult {
        parse(text, as: .csv)
    }

    static func readTXT(_ text: String) -> VocabularyTransferParseResult {
        parse(text, as: .txt)
    }

    private static func parse(_ text: String, as format: VocabularyTransferFormat) -> VocabularyTransferParseResult {
        let result = vocabularyTransferRead(format: format.rustFormat, text: text)
        return VocabularyTransferParseResult(
            entries: result.entries.map { VocabularyTransferEntry(word: $0.word, replacement: $0.replacement) },
            skipped: Int(result.skipped)
        )
    }
}

private extension VocabularyTransferFormat {
    var rustFormat: HwVocabularyTransferFormat {
        switch self {
        case .csv: return .csv
        case .txt: return .txt
        }
    }
}
