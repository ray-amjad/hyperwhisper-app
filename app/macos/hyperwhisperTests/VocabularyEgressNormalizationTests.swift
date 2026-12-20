//
//  VocabularyEgressNormalizationTests.swift
//  hyperwhisperTests
//
//  The vocabulary-egress rule — sanitize, drop empties, de-duplicate
//  case-insensitively, then cap — now lives in the shared Rust core
//  (`hw-net::helpers::keyword_boost_terms`, exported as
//  `normalizeVocabularyTerms`). macOS's caller is
//  `RustCoreMapping.boostVocabularyTerms` (batch egress) — UNCAPPED, no join.
//
//  Every test below drives that PRODUCTION method, not the bare FFI, so the
//  replacement-pair filter and the sanitizing are covered: deleting either
//  fails a test here. It runs the real FFI underneath, so together with
//  HyperWhisper.SharedCore.Tests it is a cross-platform parity check.
//
//  `boostVocabularyTerms` takes Core Data `Vocabulary` rows, so those tests use
//  an in-memory `PersistenceController` — the same approach as
//  `AutoDeleteCleanupServiceTests`, and the reason this suite is `@MainActor`.
//

import CoreData
import Testing
@testable import HyperWhisper

@MainActor
struct VocabularyEgressNormalizationTests {
    private let messy = [
        "  API  ",
        "api",
        "Rust<script>",
        "multi\n  word",
        "   ",
        "",
    ]

    // MARK: - Batch egress: RustCoreMapping.boostVocabularyTerms

    @Test func batchBuilderSanitizesDropsEmptiesAndDedupesCaseInsensitively() {
        let persistence = PersistenceController(inMemory: true)
        let context = persistence.container.viewContext

        let terms = RustCoreMapping.boostVocabularyTerms(
            from: messy.map { insert(word: $0, replacement: nil, into: context) })

        #expect(terms == ["API", "Rustscript", "multi word"])
    }

    @Test func batchBuilderExcludesReplacementPairs() {
        let persistence = PersistenceController(inMemory: true)
        let context = persistence.container.viewContext

        let terms = RustCoreMapping.boostVocabularyTerms(from: [
            insert(word: "Klawd", replacement: "Claude", into: context),
            insert(word: "Kubernetes", replacement: nil, into: context),
            insert(word: "UniFFI", replacement: "", into: context),
        ])

        #expect(terms == ["Kubernetes", "UniFFI"])
    }

    /// The batch path is UNCAPPED on purpose: each provider request builder in
    /// the core applies its own cap afterwards. Capping here would spend the
    /// budget before the provider that owns it ever sees the list.
    @Test func batchBuilderIsUncapped() {
        let persistence = PersistenceController(inMemory: true)
        let context = persistence.container.viewContext
        let entries = (0..<150).map { insert(word: "term\($0)", replacement: nil, into: context) }

        let terms = RustCoreMapping.boostVocabularyTerms(from: entries)

        #expect(terms.count == 150)
        #expect(terms.last == "term149")
    }

    @Test func batchBuilderReturnsNoTermsWhenNothingSurvives() {
        let persistence = PersistenceController(inMemory: true)
        let context = persistence.container.viewContext

        #expect(RustCoreMapping.boostVocabularyTerms(from: []).isEmpty)
        #expect(RustCoreMapping.boostVocabularyTerms(from: [
            insert(word: "<>", replacement: nil, into: context),
            insert(word: "Klawd", replacement: "Claude", into: context),
        ]).isEmpty)
    }

    // MARK: - Helpers

    /// An unsaved in-memory `Vocabulary` row. `boostVocabularyTerms` only reads
    /// `word` / `replacement`, so there is nothing to persist.
    private func insert(
        word: String,
        replacement: String?,
        into context: NSManagedObjectContext
    ) -> Vocabulary {
        let item = Vocabulary(context: context)
        item.id = UUID()
        item.word = word
        item.replacement = replacement
        return item
    }
}
