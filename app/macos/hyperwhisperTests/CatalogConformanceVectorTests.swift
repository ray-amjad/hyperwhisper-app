//
//  CatalogConformanceVectorTests.swift
//  hyperwhisperTests
//
//  Runs `shared-conformance/catalog-vectors.json` against the Swift UniFFI
//  binding. Issue #280 deleted the native catalog decoders, so there is exactly
//  one implementation of the polymorphic decoding, the vendor grouping and the
//  picker-language folding; these vectors prove macOS reads that one
//  implementation's answer unchanged. Rust and C# run the same file:
//
//    shared-core-rs/crates/hw-core/tests/catalog_vectors.rs
//    app/shared-dotnet/HyperWhisper.CatalogConformance.Tests/Program.cs
//
//  Before #280 the three stacks had already drifted: `deepgramNova3` offered
//  `gu`/`th`/`zh` on Windows and not here.
//
//  Regenerate the vectors from Rust after an intended catalog change:
//    cd shared-core-rs && cargo test -p hw-core --test catalog_vectors -- --ignored regenerate
//

import CoreData
import Foundation
import Testing
@testable import HyperWhisper

struct CatalogConformanceVectorTests {

    // MARK: - Vector shapes

    struct Document: Decodable {
        let cloudSttEntries: [EntryVector]
        let vendorGroups: [VendorGroupVector]
        let pickerLanguageCodes: [PickerVector]
        let modelsEntries: [ModelsEntryVector]
        let effectiveModeCloudProvider: [EffectiveCloudProviderVector]
    }

    struct EffectiveCloudProviderVector: Decodable {
        let input: String?
        let expected: String
    }

    struct EntryVector: Decodable {
        let id: String
        let displayName: String
        let displayModel: String?
        let vendor: String
        let vendorDisplayName: String?
        let vendorLabel: String
        let sttProvider: String?
        let cloudTierEligible: Bool?
        let byokEligible: Bool?
        let cloudTierAccuracy: String?
        let cloudTierCreditsPerMinute: Double?
        let wordTimestamps: Bool
        let diarization: Bool
        let streaming: Bool
        let codeSwitching: Bool
        let endpointing: Bool
        let contextBias: Bool
        let languageBias: Bool
        let turnTimestamps: Bool
        /// "yes" / "no" / "unverified", or nil when the row carries no
        /// `customVocabulary` block at all.
        let customVocabularySupported: String?
        let customVocabularyFieldName: String?
        let languagesCount: Int?
        let languagesAutoDetect: Bool?
        let languagesCodeFormat: String?
        let languagesHasCodes: Bool
        let languagesRawCodeCount: Int
        let maxFileSizeMb: Double?
        let maxDurationMinutes: Int?
        let acceptedFormats: [String]
        let previewStatus: Bool?
        let migrateFrom: [String]
        let legacyCloudProviderAliases: [String]
        let defaultModelId: String?
        let models: [ModelVector]
    }

    struct ModelVector: Decodable {
        let id: String
        let displayName: String
        let creditsPerMinute: Double?
        let isDefault: Bool?
        let previewStatus: Bool?
        let supportsCustomVocabulary: Bool?
        let streaming: Bool?
    }

    struct VendorGroupVector: Decodable {
        let vendorKey: String
        let displayName: String
        let entryIds: [String]
        let models: [String]
    }

    struct PickerVector: Decodable {
        let id: String
        let codes: [String]?
    }

    struct ModelsEntryVector: Decodable {
        let provider: String
        let id: String
        let kind: String
        let supportsCustomVocabulary: Bool
        let availableViaHyperWhisperCloud: Bool
        let supportsAllLanguages: Bool
        let languageCodes: [String]
        let voiceCapabilities: VoiceCapabilitiesVector?
    }

    struct VoiceCapabilitiesVector: Decodable {
        let codeSwitching: Bool
        let endpointing: Bool
        let contextBias: Bool
        let languageBias: Bool
        let turnTimestamps: Bool
        let diarization: Bool
        let wordTimestamps: Bool
    }

    /// The vectors are repo data shared by three stacks, not a bundled app
    /// resource, so read them from the source tree the way
    /// `CloudSttTierParityTests` reads the catalog.
    private static func vectors() throws -> Document {
        let url = URL(fileURLWithPath: #filePath)
            .deletingLastPathComponent()
            .deletingLastPathComponent()
            .deletingLastPathComponent()
            .deletingLastPathComponent()
            .appendingPathComponent("shared-conformance/catalog-vectors.json")
        return try JSONDecoder().decode(Document.self, from: Data(contentsOf: url))
    }

    private static func vocabName(_ supported: VocabSupport?) -> String? {
        switch supported {
        case .yes: return "yes"
        case .no: return "no"
        case .unverified: return "unverified"
        case nil: return nil
        }
    }

    // MARK: - Tests

    @Test("Polymorphic catalog decoding matches the shared vectors")
    func cloudSttEntriesMatchTheVectors() throws {
        let expected = try Self.vectors().cloudSttEntries
        let actual = cloudSttEntries()
        #expect(actual.count == expected.count, "cloud-STT provider count changed")

        for (want, got) in zip(expected, actual) {
            #expect(got.id == want.id, "entry order changed")
            let id = want.id
            #expect(got.displayName == want.displayName, "\(id).displayName")
            #expect(got.displayModel == want.displayModel, "\(id).displayModel")
            #expect(got.vendor == want.vendor, "\(id).vendor")
            #expect(got.vendorDisplayName == want.vendorDisplayName, "\(id).vendorDisplayName")
            #expect(got.vendorLabel == want.vendorLabel, "\(id).vendorLabel")
            #expect(got.sttProvider == want.sttProvider, "\(id).sttProvider")

            #expect(got.access?.cloudTierEligible == want.cloudTierEligible, "\(id).access.cloudTierEligible")
            #expect(got.access?.byokEligible == want.byokEligible, "\(id).access.byokEligible")
            #expect(got.cloudTier?.accuracy == want.cloudTierAccuracy, "\(id).cloudTier.accuracy")
            #expect(got.cloudTier?.creditsPerMinute == want.cloudTierCreditsPerMinute, "\(id).cloudTier.credits")

            #expect(got.features.wordTimestamps == want.wordTimestamps, "\(id).features.wordTimestamps")
            #expect(got.features.diarization == want.diarization, "\(id).features.diarization")
            #expect(got.features.streaming == want.streaming, "\(id).features.streaming")
            #expect(got.features.codeSwitching == want.codeSwitching, "\(id).features.codeSwitching")
            #expect(got.features.endpointing == want.endpointing, "\(id).features.endpointing")
            #expect(got.features.contextBias == want.contextBias, "\(id).features.contextBias")
            #expect(got.features.languageBias == want.languageBias, "\(id).features.languageBias")
            #expect(got.features.turnTimestamps == want.turnTimestamps, "\(id).features.turnTimestamps")

            // The tri-state the bool-or-string field decodes to.
            #expect(
                Self.vocabName(got.customVocabulary?.supported) == want.customVocabularySupported,
                "\(id).customVocabulary.supported"
            )
            #expect(
                got.customVocabulary?.fieldName == want.customVocabularyFieldName,
                "\(id).customVocabulary.fieldName"
            )

            #expect(got.languages.count.map { Int($0) } == want.languagesCount, "\(id).languages.count")
            #expect(got.languages.autoDetect == want.languagesAutoDetect, "\(id).languages.autoDetect")
            #expect(got.languages.codeFormat == want.languagesCodeFormat, "\(id).languages.codeFormat")
            #expect(got.languages.hasCodes == want.languagesHasCodes, "\(id).languages.hasCodes")

            let rawCodes = cloudSttLanguageCodes(id: id)
            #expect((rawCodes?.count ?? 0) == want.languagesRawCodeCount, "\(id) raw language code count")
            #expect(
                (rawCodes != nil) == want.languagesHasCodes,
                "\(id): hasCodes must agree with whether the code accessor returns a list"
            )

            #expect(got.maxFileSizeMb == want.maxFileSizeMb, "\(id).maxFileSizeMb")
            #expect(got.maxDurationMinutes.map { Int($0) } == want.maxDurationMinutes, "\(id).maxDurationMinutes")
            #expect(got.acceptedFormats == want.acceptedFormats, "\(id).acceptedFormats")
            #expect(got.previewStatus == want.previewStatus, "\(id).previewStatus")
            #expect(got.migrateFrom == want.migrateFrom, "\(id).migrateFrom")
            #expect(
                got.legacyCloudProviderAliases == want.legacyCloudProviderAliases,
                "\(id).legacyCloudProviderAliases"
            )

            // "" is a real default model id; it must not collapse into nil,
            // which is what an unknown id returns. No shipped entry spells one
            // that way since Grok gained a model id on 2026-09-19.
            #expect(cloudSttDefaultModelId(id: id) == want.defaultModelId, "\(id).defaultModelId")

            #expect(got.models.count == want.models.count, "\(id).models count")
            for (wantModel, gotModel) in zip(want.models, got.models) {
                let label = "\(id)/\(wantModel.id)"
                #expect(gotModel.id == wantModel.id, "\(label).id (order)")
                #expect(gotModel.displayName == wantModel.displayName, "\(label).displayName")
                #expect(gotModel.creditsPerMinute == wantModel.creditsPerMinute, "\(label).creditsPerMinute")
                #expect(gotModel.isDefault == wantModel.isDefault, "\(label).isDefault")
                #expect(gotModel.previewStatus == wantModel.previewStatus, "\(label).previewStatus")
                #expect(
                    gotModel.supportsCustomVocabulary == wantModel.supportsCustomVocabulary,
                    "\(label).supportsCustomVocabulary"
                )
                #expect(gotModel.streaming == wantModel.streaming, "\(label).streaming")
            }
        }
    }

    @Test("Vendor grouping matches the shared vectors")
    func vendorGroupsMatchTheVectors() throws {
        let expected = try Self.vectors().vendorGroups
        let actual = cloudSttCloudTierVendorGroups()
        // Order IS the Provider dropdown's order, so it is part of the contract.
        #expect(actual.count == expected.count, "vendor group count changed")

        for (want, got) in zip(expected, actual) {
            #expect(got.vendorKey == want.vendorKey, "vendor group order changed")
            #expect(got.displayName == want.displayName, "\(want.vendorKey).displayName")
            #expect(got.entries.map(\.id) == want.entryIds, "\(want.vendorKey).entries")
            #expect(
                got.models.map { "\($0.entry.id)/\($0.model.id)" } == want.models,
                "\(want.vendorKey).models — each model must stay tagged with the tier that routes it"
            )
            // The same group must be reachable by its key and by any of its tiers.
            #expect(
                cloudSttVendorGroupForVendorKey(vendorKey: want.vendorKey)?.vendorKey == want.vendorKey,
                "\(want.vendorKey): lookup by vendor key"
            )
            for entryId in want.entryIds {
                #expect(
                    CloudSTTCatalog.shared.vendorGroup(forEntryId: entryId)?.vendorKey == want.vendorKey,
                    "\(want.vendorKey): lookup by member tier \(entryId)"
                )
            }
        }

        #expect(
            CloudSTTCatalog.shared.vendorGroup(forEntryId: "noSuchTier") == nil,
            "an unknown tier id must not resolve to a vendor group"
        )
    }

    @Test("Picker-language folding matches the shared vectors")
    func pickerLanguageCodesMatchTheVectors() throws {
        for want in try Self.vectors().pickerLanguageCodes {
            let got = CloudSTTCatalog.shared.pickerLanguageCodes(forEntryId: want.id)
            guard let expected = want.codes else {
                #expect(
                    got == nil,
                    "\(want.id): an unverified language set must fold to nil so the picker keeps its full list"
                )
                continue
            }
            #expect(got == expected, "\(want.id): picker language fold")
        }

        #expect(
            CloudSTTCatalog.shared.pickerLanguageCodes(forEntryId: "noSuchProvider") == nil,
            "an unknown provider must fold to nil"
        )
    }

    /// The codes the Mode editor's language picker offers for a HyperWhisper
    /// Cloud tier and model, built the way `ModeEditorView` builds them.
    private static func modeEditorPickerCodes(_ tier: CloudAccuracyTier, modelId: String) -> [String] {
        LanguageSelectionView.allowedLanguageInfos(
            provider: .cloud,
            model: modelId,
            cloudProviderId: tier.sttProvider,
            cloudModelId: modelId,
            cloudTierId: tier.rawValue
        ).map(\.code)
    }

    /// The picker rows a vector's codes keep, matched on primary subtag the
    /// way `LanguageSelectionView.catalogLanguageInfos` matches them.
    private static func tierRows(_ codes: [String]) -> Set<String> {
        let allowed = Set(codes.map { $0.lowercased() })
        return Set(LanguageData.allLanguages.map(\.code).filter {
            allowed.contains(LanguageSelectionView.primarySubtag(of: $0))
        })
    }

    @Test("The Mode editor picker never offers more than a HyperWhisper Cloud model supports (#831)")
    func modeEditorPickerFollowsTheTierVectors() throws {
        let auto = LanguageData.automaticCode
        var tierChecked = 0
        for want in try Self.vectors().pickerLanguageCodes {
            guard let codes = want.codes, let tier = CloudAccuracyTier(rawValue: want.id) else { continue }
            let rows = Self.tierRows(codes)
            for model in CloudSTTCatalog.shared.models(forEntryId: want.id) {
                let label = "\(want.id)/\(model.id)"
                let got = Set(Self.modeEditorPickerCodes(tier, modelId: model.id))
                let perModel = STTCapabilities.languages(providerId: tier.sttProvider, modelId: model.id)
                if perModel.isEmpty {
                    // No per-model row: the tier's catalog set, never the full list.
                    #expect(got == rows, "\(label): the picker must offer the tier's catalog set")
                    tierChecked += 1
                } else {
                    // A vendor-confirmed per-model set wins, even when narrower.
                    #expect(
                        got.subtracting([auto]) == Set(perModel.map(\.code)).subtracting([auto]),
                        "\(label): the picker must offer the model's own set"
                    )
                }
            }
        }
        #expect(tierChecked > 0, "no tier model without a per-model row was checked")

        // The issue's case: GPT Transcribe, the OpenAI tier's default, has no
        // STTCapabilities row and used to fall through to every language.
        let openai = try #require(try Self.vectors().pickerLanguageCodes.first { $0.id == "openaiWhisper" }?.codes)
        let gpt = Self.modeEditorPickerCodes(.openaiWhisper, modelId: "gpt-transcribe")
        #expect(STTCapabilities.languages(providerId: "openai", modelId: "gpt-transcribe").isEmpty)
        #expect(Set(gpt) == Self.tierRows(openai))
        #expect(gpt.count < LanguageData.allLanguages.count, "gpt-transcribe must not offer every language")
        #expect(gpt.first == LanguageData.automaticCode)
    }

    @Test("A per-model set narrower than its tier stays narrow on HyperWhisper Cloud")
    func modeEditorPickerKeepsPerModelSets() throws {
        let assembly = try #require(try Self.vectors().pickerLanguageCodes.first { $0.id == "assemblyAI" }?.codes)
        let stt37 = Set(Self.modeEditorPickerCodes(.assemblyAI, modelId: "assemblyai-stt-3-7"))
        let vendor = Set(STTCapabilities.languages(providerId: "assemblyai", modelId: "assemblyai-stt-3-7").map(\.code))
        #expect(!vendor.isEmpty)
        #expect(stt37.subtracting([LanguageData.automaticCode]) == vendor.subtracting([LanguageData.automaticCode]))
        #expect(stt37.count < Self.tierRows(assembly).count, "STT-3.7 must not widen to the AssemblyAI tier set")

        let medical = Set(Self.modeEditorPickerCodes(.assemblyAI, modelId: "assemblyai-stt-3-7-medical"))
        let medicalVendor = Set(STTCapabilities.languages(providerId: "assemblyai", modelId: "assemblyai-stt-3-7-medical").map(\.code))
        #expect(!medicalVendor.isEmpty)
        #expect(medical.subtracting([LanguageData.automaticCode]) == medicalVendor.subtracting([LanguageData.automaticCode]))
    }

    /// The codes the Mode editor's language picker offers for a BYOK
    /// provider and model, built the way `ModeEditorView` builds them.
    private static func byokPickerCodes(_ provider: CloudProvider, modelId: String) -> [String] {
        LanguageSelectionView.allowedLanguageInfos(
            provider: .cloud,
            model: modelId,
            cloudProviderId: provider.rawValue,
            cloudModelId: modelId,
            cloudTierId: ModeEditorView.languageFilterCatalogEntryId(
                cloudProvider: provider,
                cloudTier: .fromStorageValue(nil), // ignored off HyperWhisper Cloud
                modelId: modelId
            )
        ).map(\.code)
    }

    @Test("The BYOK Mode editor picker offers a catalogued model's catalog set, not every language (#1942)")
    func byokPickerFollowsTheCatalog() throws {
        let vectors = try Self.vectors().pickerLanguageCodes
        let all = Set(LanguageData.allLanguages.map(\.code))

        // The issue's model: no STTCapabilities row, and every language before.
        // (Its sibling, gpt-4o-mini-transcribe-2025-12-15, left the lineup in
        // Ray's 2026-12-15 model review.)
        let openai = try #require(vectors.first { $0.id == "openaiWhisper" }?.codes)
        for modelId in ["gpt-transcribe"] {
            #expect(STTCapabilities.languages(providerId: "openai", modelId: modelId).isEmpty)
            #expect(
                ModeEditorView.languageFilterCatalogEntryId(cloudProvider: .openai, cloudTier: .fromStorageValue(nil), modelId: modelId)
                    == "openaiWhisper"
            )
            let got = Self.byokPickerCodes(.openai, modelId: modelId)
            #expect(Set(got) == Self.tierRows(openai), "\(modelId): the picker must offer the catalog set")
            #expect(got.count < LanguageData.allLanguages.count, "\(modelId) must not offer every language")
            #expect(got.first == LanguageData.automaticCode)
        }

        // Every BYOK model the app lists: a per-model row wins; else a
        // catalogued model gets its entry's set; else (not catalogued, or the
        // catalog set is unverified) the full list, as before.
        var catalogChecked = 0
        for model in CloudTranscriptionModels.availableModels where model.provider != .hyperwhisper {
            let label = "\(model.provider.rawValue)/\(model.id)"
            let got = Set(Self.byokPickerCodes(model.provider, modelId: model.id))
            let perModel = STTCapabilities.languages(providerId: model.provider.rawValue, modelId: model.id)
            let entryId = CloudSTTCatalog.shared.byokEntryId(cloudProvider: model.provider.rawValue, modelId: model.id)
            let codes = entryId.flatMap { id in vectors.first { $0.id == id }?.codes }
            if !perModel.isEmpty {
                #expect(
                    got.subtracting([LanguageData.automaticCode])
                        == Set(perModel.map(\.code)).subtracting([LanguageData.automaticCode]),
                    "\(label): the picker must offer the model's own set"
                )
            } else if let codes {
                #expect(got == Self.tierRows(codes), "\(label): the picker must offer the catalog set")
                catalogChecked += 1
            } else {
                #expect(got == all, "\(label): an uncatalogued model keeps the full list")
            }
        }
        #expect(catalogChecked >= 2, "the BYOK catalog path checked only \(catalogChecked) models")
    }

    @Test("A BYOK provider resolves only the catalog entry that lists its model (#1942)")
    func byokEntryIdNeedsProviderAndModel() {
        let catalog = CloudSTTCatalog.shared
        #expect(catalog.byokEntryId(cloudProvider: "openai", modelId: "gpt-transcribe") == "openaiWhisper")
        #expect(catalog.byokEntryId(cloudProvider: "OpenAI", modelId: "GPT-Transcribe") == "openaiWhisper")
        // A model the catalog does not list for that provider resolves nothing.
        #expect(catalog.byokEntryId(cloudProvider: "openai", modelId: "not-a-model") == nil)
        #expect(catalog.byokEntryId(cloudProvider: "groq", modelId: "gpt-transcribe") == nil)
        #expect(catalog.byokEntryId(cloudProvider: "", modelId: "gpt-transcribe") == nil)
        // HyperWhisper Cloud keeps the selected tier.
        #expect(
            ModeEditorView.languageFilterCatalogEntryId(
                cloudProvider: .hyperwhisper, cloudTier: .openaiWhisper, modelId: "gpt-transcribe"
            ) == "openaiWhisper"
        )
    }

    @Test("models-catalog lookups match the shared vectors")
    func modelsEntriesMatchTheVectors() throws {
        let expected = try Self.vectors().modelsEntries
        let actual = SharedModelsCatalog.allEntries()
        #expect(actual.count == expected.count, "models-catalog row count changed")

        for (want, got) in zip(expected, actual) {
            let label = "\(want.provider)/\(want.kind)/\(want.id)"
            #expect(got.provider == want.provider, "\(label).provider (order)")
            #expect(got.id == want.id, "\(label).id")
            #expect(got.kind == want.kind, "\(label).kind")
            #expect(got.supportsCustomVocabulary == want.supportsCustomVocabulary, "\(label).supportsCustomVocabulary")
            #expect(
                got.availableViaHyperWhisperCloud == want.availableViaHyperWhisperCloud,
                "\(label).availableViaHyperWhisperCloud"
            )
            #expect(got.voiceCapabilities?.codeSwitching == want.voiceCapabilities?.codeSwitching, "\(label).voiceCapabilities.codeSwitching")
            #expect(got.voiceCapabilities?.endpointing == want.voiceCapabilities?.endpointing, "\(label).voiceCapabilities.endpointing")
            #expect(got.voiceCapabilities?.contextBias == want.voiceCapabilities?.contextBias, "\(label).voiceCapabilities.contextBias")
            #expect(got.voiceCapabilities?.languageBias == want.voiceCapabilities?.languageBias, "\(label).voiceCapabilities.languageBias")
            #expect(got.voiceCapabilities?.turnTimestamps == want.voiceCapabilities?.turnTimestamps, "\(label).voiceCapabilities.turnTimestamps")
            #expect(got.voiceCapabilities?.diarization == want.voiceCapabilities?.diarization, "\(label).voiceCapabilities.diarization")
            #expect(got.voiceCapabilities?.wordTimestamps == want.voiceCapabilities?.wordTimestamps, "\(label).voiceCapabilities.wordTimestamps")

            // Resolved support, not the raw column: this pins the wildcard
            // fallback and the "uncatalogued ⇒ every language" rule too.
            let kind: SharedModelsCatalog.Kind = got.kind == "text" ? .text : .voice
            let support = SharedModelsCatalog.languageSupport(provider: got.provider, kind: kind, id: got.id)
            #expect(support.supportsAll == want.supportsAllLanguages, "\(label).supportsAllLanguages")
            #expect(support.codes == Set(want.languageCodes), "\(label).languageCodes")
        }
    }

    @Test("A mode's effective cloud provider matches the shared vectors (#1709)")
    func effectiveModeCloudProviderMatchesTheVectors() throws {
        let vectors = try Self.vectors().effectiveModeCloudProvider
        #expect(vectors.contains { $0.input == nil }, "no vector covers a nil cloudProvider")
        for want in vectors {
            let label = want.input.map { "\"\($0)\"" } ?? "nil"
            #expect(
                cloudSttEffectiveModeCloudProvider(value: want.input) == want.expected,
                "\(label): shared core answer"
            )
            // This head takes the core's answer only for a blank value and
            // keeps a non-blank value as stored.
            let blank = want.input?.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty ?? true
            #expect(
                CloudProvider.effectiveModeStorageValue(want.input) == (blank ? Optional(want.expected) : want.input),
                "\(label): CloudProvider.effectiveModeStorageValue"
            )
        }
        #expect(CloudProvider.forMode(nil) == .hyperwhisper)
        #expect(CloudProvider.forMode("") == .hyperwhisper)
        #expect(CloudProvider.forMode("   ") == .hyperwhisper)
        #expect(CloudProvider.forMode("deepgram") == .deepgram)
        #expect(CloudProvider.effectiveModeStorageValue("") == CloudProvider.hyperwhisper.rawValue)
        #expect(CloudProvider.effectiveModeStorageValue(" \t") == CloudProvider.hyperwhisper.rawValue)
        // A non-blank id this build does not model passes through as stored.
        #expect(CloudProvider.effectiveModeStorageValue("someFutureVendor") == "someFutureVendor")
    }

    /// Every blank spelling reads as HyperWhisper Cloud in the mode readers too
    /// (card, snapshot, editor data), the same answer the router gives (#1709).
    @MainActor
    @Test("A blank stored cloudProvider reads as HyperWhisper Cloud in the mode readers (#1709)")
    func blankStoredCloudProviderReadsAsHyperWhisperInModeReaders() {
        let persistence = PersistenceController(inMemory: true)
        for stored in [nil, "", "   "] as [String?] {
            let mode = Mode(context: persistence.container.viewContext)
            mode.id = UUID()
            mode.model = "cloud"
            mode.cloudProvider = stored
            let label = stored.map { "\"\($0)\"" } ?? "nil"
            #expect(ModeSnapshot(mode).cloudProvider == CloudProvider.hyperwhisper.rawValue, "\(label): ModeSnapshot")
            #expect(ModeSnapshot(mode).rawCloudProvider == stored, "\(label): ModeSnapshot raw value")
            #expect(ModeData(from: mode).cloudProvider == CloudProvider.hyperwhisper.rawValue, "\(label): ModeData")
        }
        let byok = Mode(context: persistence.container.viewContext)
        byok.id = UUID()
        byok.model = "cloud"
        byok.cloudProvider = "deepgram"
        #expect(ModeSnapshot(byok).cloudProvider == "deepgram")
        #expect(ModeData(from: byok).cloudProvider == "deepgram")
    }

    @Test("The vectors cover every polymorphic branch")
    func vectorsCoverEveryBranch() throws {
        let doc = try Self.vectors()
        #expect(doc.cloudSttEntries.count >= 10, "expected the full provider list in the vectors")
        #expect(
            doc.cloudSttEntries.contains { !$0.languagesHasCodes },
            "no vector exercises the \"unverified\" languages.codes branch"
        )
        #expect(
            doc.cloudSttEntries.contains { $0.languagesHasCodes },
            "no vector exercises the enumerated languages.codes branch"
        )
        #expect(
            doc.cloudSttEntries.contains { $0.maxFileSizeMb == nil },
            "no vector exercises the \"unverified\" maxFileSizeMb branch"
        )
        #expect(
            doc.cloudSttEntries.contains { $0.maxDurationMinutes != nil },
            "no vector exercises the numeric maxDurationMinutes branch"
        )
        #expect(
            doc.vendorGroups.contains { $0.entryIds.count > 1 },
            "no company owns two tiers, so the vendor merge is untested"
        )
    }
}
