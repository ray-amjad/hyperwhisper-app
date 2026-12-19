//
//  CloudSttTierParityTests.swift
//  hyperwhisperTests
//
//  Guards the one seam where `shared-app-classification/cloud-stt-catalog.json`
//  stops being data-only: the Provider dropdown is built straight from the
//  catalog's `cloudTierEligible` entries, but the selection is PERSISTED and
//  routed through the hand-written `CloudAccuracyTier` enum. A catalog-only edge
//  (a 12th cloud-tier entry with no matching enum case) would therefore ship a
//  selectable row that silently resolves to `fromStorageValue`'s Deepgram
//  default — wrong X-STT-Provider, wrong credits, wrong vocabulary support.
//
//  The Windows counterpart lives in HyperWhisper.SmokeTests/Program.cs
//  ("Every cloudTierEligible catalog id has a CloudAccuracyTier case").
//

import Foundation
import Testing
@testable import HyperWhisper

struct CloudSttTierParityTests {
    @Test("AssemblyAI Dictation preserves the cloud model and explicit language contract")
    func assemblyAIDictation() throws {
        #expect(HyperWhisperCloudProvider.resolvedSTTModelId(tier: .assemblyAI, storedModelId: "dictation") == "dictation")
        #expect(HyperWhisperCloudProvider.resolvedSTTModelId(tier: .assemblyAI, storedModelId: nil) == "assemblyai-stt-3-7")
        let languages = STTCapabilities.languages(providerId: "assemblyai", modelId: "dictation")
        #expect(languages.count == 32)
        #expect(!languages.contains { $0.code == "auto" })
        #expect(languages.contains { $0.code == "ja" })
        try AssemblyAIDictationAudio.validateSelection(model: "dictation", language: "ja", domain: nil)
        #expect(throws: (any Error).self) { try AssemblyAIDictationAudio.validateSelection(model: "dictation", language: "auto", domain: nil) }
        #expect(throws: (any Error).self) { try AssemblyAIDictationAudio.validateSelection(model: "dictation", language: "en", domain: "medical") }
    }


    /// The catalog as the shared Rust core reads it. This used to decode the
    /// repo's JSON file directly through a second, macOS-only decoder — that
    /// decoder is gone (issue #280), and the core `include_str!`s the same file
    /// a catalog edit touches, so this still asserts against the source of
    /// truth and not against a stale bundled copy.
    private func repoCatalog() -> CloudSTTCatalog { CloudSTTCatalog.shared }

    @Test("Every cloudTierEligible catalog id has a CloudAccuracyTier case")
    func everyCloudTierIdHasAnEnumCase() throws {
        let entries = repoCatalog().cloudTierEntries
        #expect(!entries.isEmpty, "catalog exposed no cloudTierEligible providers")

        for entry in entries {
            #expect(
                CloudAccuracyTier(rawValue: entry.id) != nil,
                """
                catalog id '\(entry.id)' has no CloudAccuracyTier case, so its Provider row \
                would be visible but unselectable on macOS and would route as Deepgram on \
                Windows. Add the case to ModeModels.swift (and Models/CloudAccuracyTier.cs) \
                in the same change as the catalog entry.
                """
            )
        }
    }

    @Test("Every CloudAccuracyTier case resolves to a cloud-tier catalog entry")
    func everyEnumCaseHasACatalogEntry() throws {
        let catalog = repoCatalog()
        let ids = Set(catalog.cloudTierEntries.map(\.id))

        for tier in CloudAccuracyTier.allCases {
            #expect(
                ids.contains(tier.rawValue),
                """
                CloudAccuracyTier.\(tier.rawValue) has no cloudTierEligible catalog entry, so \
                the tier can be persisted but never offered — and its credits, models and \
                vocabulary flags all resolve to nothing.
                """
            )
        }
    }

    /// Grok's registry entry was stored under the empty id until xAI gave
    /// `/v1/stt` a `model` parameter on 2026-09-19. Every mode saved before that
    /// still carries the empty id, so it has to resolve through the
    /// provider-scoped lookup or the name, the description and the mode card all
    /// render blank. The Windows counterpart lives in HyperWhisper.SmokeTests
    /// ("Grok's empty model id resolves through a provider-scoped lookup").
    @Test("Grok's empty model id resolves through a provider-scoped lookup")
    func grokEmptyModelIdResolves() {
        let grok = CloudTranscriptionModels.model(withId: "", provider: .grok)
        #expect(grok != nil, "the Grok Model row would render blank")
        #expect(grok?.id == "grok-voice-transcribe-2.0")
        #expect(grok?.displayName == "Grok Voice Transcribe 2")
        #expect(
            CloudTranscriptionModels.displayName(for: "", provider: .grok)
                == "Grok Voice Transcribe 2")

        // Unscoped, "" stays ambiguous: it names no provider, so there is
        // nothing to default to.
        #expect(CloudTranscriptionModels.model(withId: "") == nil)
    }

    /// The empty id resolves to the provider's DEFAULT, not to whichever row is
    /// listed first — the two agree for Grok, so a provider with several models
    /// is what makes the rule testable.
    @Test("An empty model id resolves to the provider's default on every provider")
    func emptyModelIdResolvesToTheProviderDefault() {
        for provider in [CloudProvider.grok, .openai, .deepgram, .assemblyAI] {
            let resolved = CloudTranscriptionModels.model(withId: "", provider: provider)
            #expect(
                resolved?.id == CloudTranscriptionModels.defaultModel(for: provider),
                "\(provider) empty-id lookup did not land on its default model")
        }
    }

    @Test("Retired cloud model ids resolve to selectable canonical models")
    func retiredCloudModelIdsResolve() {
        var cases: [(String, CloudProvider, String)] = [
            // 15 Dec 2026 lineup review: every retired Pro id lands on STT-3.7 in
            // one hop, and a medical id keeps medical.
            ("slam-1", .assemblyAI, "assemblyai-stt-3-7"),
            ("universal-3-pro", .assemblyAI, "assemblyai-stt-3-7"),
            ("universal-3-5-pro", .assemblyAI, "assemblyai-stt-3-7"),
            ("universal-3-pro-medical", .assemblyAI, "assemblyai-stt-3-7-medical"),
            ("universal-3-5-pro-medical", .assemblyAI, "assemblyai-stt-3-7-medical"),
            // Deepgram: whole-id match, medical keeps medical (nova-2 is not a prefix rule).
            ("nova-2", .deepgram, "nova-3-general"),
            ("nova-2-general", .deepgram, "nova-3-general"),
            ("nova-2-medical", .deepgram, "nova-3-medical"),
            ("voxtral-mini-latest", .mistral, "voxtral-mini-transcribe-3-0"),
            ("mai-transcribe-1.5", .microsoftAzureSpeech, "mai-transcribe-2"),
            ("scribe_v1", .elevenLabs, "scribe_v2"),
            // Soniox removes v5 on 2026-12-15 (#3030): v4 and v5 both land on v6 in one hop.
            ("stt-async-v4", .soniox, "stt-async-v6"),
            ("stt-async-v5", .soniox, "stt-async-v6"),
            // Repointed from 2.5 Flash Lite when that row left (2026-12-15 review).
            ("gemini-3.1-flash-lite-preview", .gemini, "gemini-3.5-flash-lite"),
            ("gemini-2.0-flash", .gemini, "gemini-3.8-flash"),
            // Google auto-routes 2.5 Pro to 3.8 Flash from 2026-12-01 (#3009).
            ("gemini-2.5-pro", .gemini, "gemini-3.8-flash"),
            // 2.5 Flash follows it to 3.8 Flash at its existing price (#3009).
            ("gemini-2.5-flash", .gemini, "gemini-3.8-flash"),
            // xAI ended 1.0 on 2026-10-02 (#1908).
            ("grok-voice-transcribe-1.0", .grok, "grok-voice-transcribe-2.0"),
        ]
        cases += Self.lineupReview20261215

        for (oldId, provider, replacement) in cases {
            #expect(CloudTranscriptionModels.resolveModelAlias(oldId, provider: provider) == replacement)
            #expect(CloudTranscriptionModels.model(withId: replacement, provider: provider) != nil)
        }

        // A backup can carry the retired Grok id with no provider beside it.
        #expect(
            CloudTranscriptionModels.resolveModelAlias("grok-voice-transcribe-1.0", provider: nil)
                == "grok-voice-transcribe-2.0")
        // ...and the retired Gemini 2.5 Pro / 2.5 Flash / Soniox v5 ids (#3009, #3030).
        #expect(CloudTranscriptionModels.resolveModelAlias("gemini-2.5-pro", provider: nil) == "gemini-3.8-flash")
        #expect(CloudTranscriptionModels.resolveModelAlias("gemini-2.5-flash", provider: nil) == "gemini-3.8-flash")
        #expect(CloudTranscriptionModels.resolveModelAlias("stt-async-v5", provider: nil) == "stt-async-v6")
        // ...and the 15 Dec 2026 lineup-review ids.
        #expect(CloudTranscriptionModels.resolveModelAlias("universal-3-5-pro-medical", provider: nil) == "assemblyai-stt-3-7-medical")
        #expect(CloudTranscriptionModels.resolveModelAlias("nova-2-medical", provider: nil) == "nova-3-medical")
        #expect(CloudTranscriptionModels.resolveModelAlias("voxtral-mini-latest", provider: nil) == "voxtral-mini-transcribe-3-0")
        #expect(CloudTranscriptionModels.resolveModelAlias("mai-transcribe-1.5", provider: nil) == "mai-transcribe-2")
        // A HyperWhisper Cloud mode carries the routed model id.
        #expect(CloudTranscriptionModels.resolveModelAlias("mai-transcribe-1.5", provider: .hyperwhisper) == "mai-transcribe-2")
        // Prefix traps: live ids that share a prefix with a retired one pass through.
        for live in ["mai-transcribe-2", "mai-transcribe-2.5", "nova-3-general", "nova-3-medical",
                     "assemblyai-stt-3-7", "assemblyai-stt-3-7-medical", "voxtral-mini-transcribe-3-0"] {
            #expect(CloudTranscriptionModels.resolveModelAlias(live, provider: nil) == live)
        }
        // A Cloud mode pinned to a retired id keeps the matching live row, not the tier default.
        #expect(HyperWhisperCloudProvider.resolvedSTTModelId(tier: .deepgramNova3, storedModelId: "nova-2-medical") == "nova-3-medical")
        #expect(HyperWhisperCloudProvider.resolvedSTTModelId(tier: .azureMaiTranscribe, storedModelId: "mai-transcribe-1.5") == "mai-transcribe-2")
        // ...and every id Ray's 2026-12-15 model review retired.
        for (oldId, _, replacement) in Self.lineupReview20261215 {
            #expect(
                CloudTranscriptionModels.resolveModelAlias(oldId, provider: nil) == replacement,
                "\(oldId) with no provider must resolve to \(replacement)")
        }
        #expect(CloudTranscriptionModels.defaultModel(for: .soniox) == "stt-async-v6")
        #expect(
            CloudTranscriptionModels.availableModels.allSatisfy { $0.id != "grok-voice-transcribe-1.0" },
            "the retired Grok 1.0 row must not be selectable")

        // #796: a Gemini target the Cloud catalog does not sell is judged foreign
        // and swapped, so pin each target to the catalog entry's models.
        let sold = Set(CloudSTTCatalog.shared.models(forEntryId: "gemini").map(\.id))
        #expect(!sold.isEmpty)
        for oldId in [
            "gemini-3.1-flash-lite-preview", "gemini-2.0-flash", "gemini-3-flash-preview", "gemini-2.5-pro", "gemini-2.5-flash",
            "gemini-3.1-flash-lite", "gemini-2.5-flash-lite", "gemini-3.6-flash", "gemini-3.1-pro-preview",
        ] {
            let target = CloudTranscriptionModels.resolveModelAlias(oldId, provider: .gemini)
            #expect(sold.contains(target), "\(oldId) resolves to \(target), which the gemini catalog entry does not sell")
        }
    }

    /// The speech ids Ray's model review (2026-12-15, agreed 2026-12-17) removed,
    /// with the provider a saved mode names beside each and its successor.
    /// PARITY: hw-catalog OPENAI_ALIASES, GEMINI_ALIASES, GEMINI_TRANSCRIBE_ALIASES.
    static let lineupReview20261215: [(String, CloudProvider, String)] = [
        ("whisper-1", .openai, "gpt-transcribe"),
        ("gpt-4o-transcribe", .openai, "gpt-transcribe"),
        ("gpt-4o-mini-transcribe", .openai, "gpt-transcribe"),
        ("gpt-4o-mini-transcribe-2025-12-15", .openai, "gpt-transcribe"),
        ("gemini-3.1-flash-lite", .gemini, "gemini-3.5-flash-lite"),
        ("gemini-2.5-flash-lite", .gemini, "gemini-3.5-flash-lite"),
        ("gemini-3.6-flash", .gemini, "gemini-3.8-flash"),
        // NOT gemini-transcribe-1: a model-only alias cannot move a mode across
        // the gemini -> geminiTranscribe provider boundary.
        ("gemini-3.1-pro-preview", .gemini, "gemini-3.8-flash"),
        ("gemini-3.5-transcribe", .geminiTranscribe, "gemini-transcribe-1"),
    ]

    @Test("The 2026-12-15 lineup review: retired speech ids resolve, are not rows, and new rows exist")
    func lineupReview20261215RetiresAndAdds() {
        let selectable = Set(CloudTranscriptionModels.availableModels.map { $0.id })
        for (oldId, provider, replacement) in Self.lineupReview20261215 {
            #expect(CloudTranscriptionModels.resolveModelAlias(oldId, provider: provider) == replacement)
            #expect(CloudTranscriptionModels.resolveModelAlias(oldId, provider: nil) == replacement)
            #expect(!selectable.contains(oldId), "\(oldId) must not be a selectable row")
            // A saved mode on the retired id still opens on a live row.
            #expect(CloudTranscriptionModels.model(withId: oldId, provider: provider)?.id == replacement)
            #expect(CloudTranscriptionModels.model(withId: oldId)?.id == replacement)
            // No alias may land on a removed id.
            #expect(!Self.lineupReview20261215.contains { $0.0 == replacement }, "\(oldId) targets a retired id")
            // macOS keeps its own tables; they must answer what the shared core's
            // (hw-catalog `resolve_model_alias`) answers, scoped and unscoped.
            #expect(cloudSttResolveModelAlias(modelId: oldId, provider: provider.rawValue) == replacement)
            #expect(cloudSttResolveModelAlias(modelId: oldId, provider: nil) == replacement)
        }

        // The new rows: selectable, catalog-named, and on the Cloud tier.
        let flashLite = CloudTranscriptionModels.model(withId: "gemini-3.5-flash-lite", provider: .gemini)
        #expect(flashLite != nil)
        #expect(flashLite?.displayName != "gemini-3.5-flash-lite", "the row needs a models-catalog voice name")
        let transcribe1 = CloudTranscriptionModels.model(withId: "gemini-transcribe-1", provider: .geminiTranscribe)
        #expect(transcribe1 != nil)
        #expect(transcribe1?.displayName != "gemini-transcribe-1", "the row needs a models-catalog voice name")
        #expect(CloudSTTCatalog.shared.models(forEntryId: "gemini").contains { $0.id == "gemini-3.5-flash-lite" })
        #expect(CloudSTTCatalog.shared.models(forEntryId: "geminiTranscribe").contains { $0.id == "gemini-transcribe-1" })

        // Gemini Transcribe 1 is the geminiTranscribe default on BYOK and Cloud.
        #expect(CloudTranscriptionModels.defaultModel(for: .geminiTranscribe) == "gemini-transcribe-1")
        #expect(CloudAccuracyTier.geminiTranscribe.defaultModelId == "gemini-transcribe-1")
        #expect(CloudTranscriptionModels.defaultModel(for: .openai) == "gpt-transcribe")
        #expect(CloudTranscriptionModels.defaultModelId == "gpt-transcribe")

        // Exact-id matching: live ids, including ones that share a prefix or a
        // family with a retired id, pass through unchanged.
        let live: [(String, CloudProvider)] = [
            ("gemini-3.5-flash-lite", .gemini), ("gemini-3.8-flash", .gemini),
            ("gpt-transcribe", .openai), ("gemini-transcribe-1", .geminiTranscribe),
            ("gemini-3.5-transcribe-live", .geminiTranscribe),
        ]
        for (id, provider) in live {
            #expect(CloudTranscriptionModels.resolveModelAlias(id, provider: provider) == id)
            #expect(CloudTranscriptionModels.resolveModelAlias(id, provider: nil) == id)
        }
        // Groq's Whisper ids are not OpenAI's `whisper-1`.
        #expect(CloudTranscriptionModels.resolveModelAlias("whisper-large-v3-turbo", provider: nil) == "whisper-large-v3-turbo")
    }

    /// A HyperWhisper Cloud mode saved on a retired id lands on its successor in
    /// the SAME tier, not on the tier default: `resolvedSTTModelId` resolves the
    /// alias before the tier-membership test.
    @Test("A Cloud mode on a retired id sends its successor, not the tier default")
    func cloudTierSendsTheRetiredIdsSuccessor() {
        // The gemini tier default is 3.8 Flash, so 3.5 Flash Lite proves the
        // alias ran first rather than the default fallback.
        #expect(CloudAccuracyTier.gemini.defaultModelId != "gemini-3.5-flash-lite")
        for stored in ["gemini-2.5-flash-lite", "gemini-3.1-flash-lite", "gemini-3.1-flash-lite-preview", " gemini-2.5-flash-lite "] {
            #expect(
                HyperWhisperCloudProvider.resolvedSTTModelId(tier: .gemini, storedModelId: stored) == "gemini-3.5-flash-lite",
                "'\(stored)' must send its successor")
        }
        #expect(HyperWhisperCloudProvider.resolvedSTTModelId(tier: .gemini, storedModelId: "gemini-3.1-pro-preview") == "gemini-3.8-flash")
        #expect(HyperWhisperCloudProvider.resolvedSTTModelId(tier: .gemini, storedModelId: "gemini-3.5-flash-lite") == "gemini-3.5-flash-lite")
        #expect(HyperWhisperCloudProvider.resolvedSTTModelId(tier: .geminiTranscribe, storedModelId: "gemini-3.5-transcribe") == "gemini-transcribe-1")
        #expect(HyperWhisperCloudProvider.resolvedSTTModelId(tier: .openaiWhisper, storedModelId: "gpt-4o-mini-transcribe") == "gpt-transcribe")
        // A successor outside the mode's tier still falls back to that tier's default.
        #expect(
            HyperWhisperCloudProvider.resolvedSTTModelId(tier: .deepgramNova3, storedModelId: "whisper-1")
                == CloudAccuracyTier.deepgramNova3.defaultModelId)
    }

    /// AssemblyAI STT-3.7 (#3106) is the AssemblyAI default since the 15 Dec 2026
    /// lineup review: a selectable direct-AssemblyAI row with its own language
    /// sets, and a HyperWhisper Cloud row (the medical variant stays BYOK only).
    /// Its `-medical` variant splits to the base speech model + `domain:
    /// medical-v1`, and the core keeps the 1,000-term keyterm cap for it.
    @Test("AssemblyAI STT-3.7 is the default with the 1,000-term keyterm cap")
    func assemblyAISTT37IsByokOnly() throws {
        for id in ["assemblyai-stt-3-7", "assemblyai-stt-3-7-medical"] {
            #expect(CloudTranscriptionModels.model(withId: id, provider: .assemblyAI) != nil, "\(id) must be selectable on BYOK")
            #expect(!STTCapabilities.languages(providerId: "assemblyai", modelId: id).isEmpty, "\(id) needs a per-model language set")
            // Not a retired id: it passes through the alias dispatcher untouched.
            #expect(CloudTranscriptionModels.resolveModelAlias(id, provider: .assemblyAI) == id)
        }
        #expect(CloudTranscriptionModels.defaultModel(for: .assemblyAI) == "assemblyai-stt-3-7")
        #expect(CloudSTTCatalog.shared.models(forEntryId: "assemblyAI").contains { $0.id == "assemblyai-stt-3-7" })
        #expect(!CloudSTTCatalog.shared.models(forEntryId: "assemblyAI").contains { $0.id == "assemblyai-stt-3-7-medical" })
        #expect(STTCapabilities.languages(providerId: "assemblyai", modelId: "assemblyai-stt-3-7").contains { $0.code == "zu" })

        let medical = CloudTranscriptionModels.assemblyAIRequestParams(for: "assemblyai-stt-3-7-medical")
        #expect(medical.speechModel == "assemblyai-stt-3-7")
        #expect(medical.medical)

        let terms = (0..<1001).map { "t\($0)" }
        for (model, cap) in [
            ("assemblyai-stt-3-7", 1000), ("assemblyai-stt-3-7-medical", 1000),
            // A saved universal-3-5-pro runs STT-3.7 (core alias) with its cap.
            ("universal-3-5-pro", 1000), ("universal-2", 200),
        ] {
            let params = RustCoreMapping.transcribeParams(
                audioPath: "/tmp/rec.m4a", audioMime: "audio/mp4", language: nil,
                vocabulary: terms, apiKey: "k", model: model, shareAnonymousSpeedData: false
            )
            let request = try assemblyaiBuildCreateRequest(params: params, audioUrl: "https://example.invalid/u")
            guard case let .bytes(_, payload) = request.body,
                  let json = try JSONSerialization.jsonObject(with: payload) as? [String: Any] else {
                Issue.record("\(model): create body was not inline JSON")
                continue
            }
            #expect((json["keyterms_prompt"] as? [Any])?.count == cap, "\(model): keyterms_prompt cap")
            if model.hasPrefix("assemblyai-stt-3-7") || model == "universal-3-5-pro" {
                #expect(json["speech_models"] as? [String] == ["assemblyai-stt-3-7"], "\(model): speech_models")
            }
            if model.hasSuffix("-medical") {
                #expect(json["domain"] as? String == "medical-v1", "\(model): domain")
            }
        }
    }

    /// Gemini Transcribe (`geminiTranscribe`) is a separate provider from
    /// `gemini`: different API, different key slot, different default model.
    /// What needs pinning is that its default model id survives the alias
    /// dispatcher untouched (scoped AND unscoped) and that the WebSocket-only
    /// live model never leaks into the pre-recorded registry. Its one retired
    /// id (`gemini-3.5-transcribe`, 2026-12-15) is in `lineupReview20261215`.
    @Test("Gemini Transcribe 1's model id passes through the alias dispatcher")
    func geminiTranscribeModelIdPassesThrough() {
        let defaultId = CloudTranscriptionModels.defaultModel(for: .geminiTranscribe)
        #expect(defaultId == "gemini-transcribe-1")

        // The default must actually be selectable, or the Mode editor's model
        // dropdown is empty and the provider cannot be used.
        #expect(
            CloudTranscriptionModels.model(withId: defaultId, provider: .geminiTranscribe) != nil,
            "the default model must exist in availableModels"
        )
        #expect(
            CloudTranscriptionModels.resolveModelAlias(defaultId, provider: .geminiTranscribe) == defaultId)
        #expect(CloudTranscriptionModels.resolveModelAlias(defaultId, provider: nil) == defaultId)

        // `gemini-3.5-transcribe-live` speaks BidiGenerateContent over a
        // WebSocket; the core's REST builder rejects it with a 400. Offering it
        // as a pre-recorded model would ship a routable-but-unserved id.
        #expect(
            CloudTranscriptionModels.availableModels.allSatisfy { $0.id != "gemini-3.5-transcribe-live" },
            "the live model is WebSocket-only and must not be selectable for pre-recorded transcription"
        )
    }

    @Test("Meta Muse tier, provider, model, persistence, and capabilities stay aligned")
    func metaMuseTierParity() {
        let tier = CloudAccuracyTier.fromStorageValue("  METAMUSE  ")
        #expect(tier == .metaMuse)
        #expect(tier.rawValue == "metaMuse")
        #expect(tier.sttProvider == "meta")
        #expect(tier.defaultModelId == "muse-voice-transcribe-1.0")
        #expect(CloudAccuracyTier.defaultTier(forVendorKey: "meta") == .metaMuse)
        #expect(!CloudAccuracyTier.streamingEligibleTiers.contains(.metaMuse))

        #expect(CloudProvider.parse("meta") == .meta)
        #expect(CloudProvider.allCases.map(\.rawValue).contains("meta"))
        #expect(
            CloudTranscriptionModels.model(
                withId: "muse-voice-transcribe-1.0", provider: .meta
            )?.provider == .meta
        )
        #expect(HealthEndpoint.transcriptionProviders.map(\.rawValue).contains("meta"))

        let shared = SharedModelsCatalog.entry(
            provider: "meta", kind: .voice, id: "muse-voice-transcribe-1.0")
        #expect(shared?.availableViaHyperWhisperCloud == true)
        #expect(shared?.supportsCustomVocabulary == true)
        #expect(shared?.voiceCapabilities?.codeSwitching == true)
        #expect(shared?.voiceCapabilities?.turnTimestamps == true)
        #expect(shared?.voiceCapabilities?.wordTimestamps == false)
    }

    @MainActor
    @Test("Local API meta shorthand selects direct Meta BYOK")
    func localApiMetaShorthandSelectsDirectMuse() {
        let persistence = PersistenceController(inMemory: true)
        let mode = Mode(context: persistence.container.viewContext)

        TranscribeEndpoint.applyEngineModel(to: mode, engine: "meta", model: nil)

        #expect(mode.model == "cloud")
        #expect(mode.cloudProvider == CloudProvider.meta.rawValue)
        #expect(mode.cloudAccuracyTier == nil)
        #expect(mode.cloudTranscriptionModel == "muse-voice-transcribe-1.0")
    }

    /// Issue #356 item 3, review round 1. `localApiResolveEngineAlias` trims,
    /// but only the five LOCAL ids go through it — `cloud` and `meta` are
    /// literal comparisons in `applyEngineModel`, so an untrimmed value skipped
    /// the cloud half entirely and fell to the `nil` arm, which silently patches
    /// only `model`. `openapi.yaml` says the value is trimmed and
    /// case-insensitively matched on every platform, with no carve-out, and
    /// Windows and the portable head both route the padded body to Cloud.
    ///
    /// `/transcribe` trims `req.engine` before it reaches here
    /// (`TranscribeEndpoint.resolve`), so this is the contract of the function
    /// itself rather than a reachable endpoint bug — the two comments in it that
    /// promise trim-then-lowercase are now true of both halves.
    @MainActor
    @Test("Local API cloud shorthands are trimmed as well as lowercased")
    func localApiCloudShorthandsAreTrimmed() {
        let persistence = PersistenceController(inMemory: true)

        let padded = Mode(context: persistence.container.viewContext)
        TranscribeEndpoint.applyEngineModel(to: padded, engine: "  meta\n", model: nil)
        #expect(padded.model == "cloud")
        #expect(padded.cloudProvider == CloudProvider.meta.rawValue)
        #expect(padded.cloudAccuracyTier == nil)

        let cloud = Mode(context: persistence.container.viewContext)
        cloud.cloudAccuracyTier = "elevenLabsScribeV2"
        TranscribeEndpoint.applyEngineModel(to: cloud, engine: " cloud ", model: nil)
        #expect(cloud.model == "cloud")
        #expect(cloud.cloudProvider == CloudProvider.hyperwhisper.rawValue)

        // The local half was already trimmed by the shared resolver; this pins
        // that routing the padded string through the same variable did not
        // change it.
        let local = Mode(context: persistence.container.viewContext)
        TranscribeEndpoint.applyEngineModel(to: local, engine: " parakeet ", model: nil)
        #expect(local.model != "cloud")
    }

    @Test("Upload duration limits apply only to the active HyperWhisper Cloud tier")
    func uploadDurationLimitUsesActiveProvider() {
        let activeMuse = CloudSTTCatalog.shared.uploadDurationConstraint(
            model: "cloud",
            cloudProvider: "hyperwhisper",
            accuracyTier: "metaMuse"
        )
        #expect(activeMuse?.maximumSeconds == 600)
        #expect(activeMuse?.providerName == "Meta Muse Voice Transcribe")

        let staleTierOnOpenAI = CloudSTTCatalog.shared.uploadDurationConstraint(
            model: "cloud",
            cloudProvider: "openai",
            accuracyTier: "metaMuse"
        )
        #expect(staleTierOnOpenAI == nil)

        let nonMuseCloudTier = CloudSTTCatalog.shared.uploadDurationConstraint(
            model: "cloud",
            cloudProvider: "hyperwhisper",
            accuracyTier: "deepgramNova3"
        )
        #expect(nonMuseCloudTier == nil)
    }

    @Test("Muse validates the post-VAD upload duration")
    func museAcceptsSourceTrimmedBelowLimit() {
        let constraint = CloudSTTCatalog.shared.uploadDurationConstraint(
            model: "cloud",
            cloudProvider: "hyperwhisper",
            accuracyTier: "metaMuse"
        )

        #expect(constraint?.isExceeded(by: 12 * 60) == true)
        #expect(constraint?.isExceeded(by: 9 * 60) == false)
    }

    /// Catalog v8 retired `googleChirp3` and put `geminiTranscribe` in its array
    /// slot as Google's cloud tier. Every persisted Chirp value in the wild has
    /// to land there — and the failure mode is silent: `fromStorageValue`'s
    /// final `return` is `.deepgramNova3`, so a missing `migrateFrom` alias
    /// moves the user to a different vendor, at different credits, with no error
    /// and no UI change they'd notice until the bill.
    ///
    /// `PersistenceController.migrateGoogleChirp3TierIfNeeded` rewrites the
    /// stored rows once at launch, but this read path is what protects backups,
    /// Local API writes and any row the one-shot missed.
    @Test("A persisted googleChirp3 tier migrates onto geminiTranscribe, never Deepgram")
    func retiredChirpTierMigratesOntoGeminiTranscribe() {
        let legacy = [
            "googleChirp3", "googlechirp3", "GOOGLECHIRP3", " googleChirp3 ",
            "googlechirp", "google-chirp", "chirp", "chirp_3",
            "googlespeech", "googleSpeech",
        ]

        for value in legacy {
            let tier = CloudAccuracyTier.fromStorageValue(value)
            #expect(
                tier == .geminiTranscribe,
                """
                legacy tier '\(value)' resolved to .\(tier.rawValue). It must land on \
                .geminiTranscribe — .deepgramNova3 is fromStorageValue's silent fallback, \
                which would move every Chirp 3 user to a different vendor. Fix the \
                `migrateFrom` list on the geminiTranscribe entry in \
                shared-app-classification/cloud-stt-catalog.json.
                """
            )
        }

        // The old raw value must NOT come back as a case: the canonical loop at
        // the top of `fromStorageValue` runs before the catalog alias lookup, so
        // a re-added case would shadow the migration and strand the user on a
        // tier with no catalog entry.
        #expect(
            CloudAccuracyTier(rawValue: "googleChirp3") == nil,
            "re-adding the googleChirp3 case would shadow the catalog migration"
        )
        #expect(CloudSTTCatalog.shared.entry(byId: "googleChirp3") == nil)

        // And the tier the user lands on has to be usable, not just parseable.
        #expect(CloudAccuracyTier.geminiTranscribe.defaultModelId == "gemini-transcribe-1")
        #expect(CloudAccuracyTier.geminiTranscribe.sttProvider == "gemini-transcribe")
        #expect(
            CloudAccuracyTier.defaultTier(forVendorKey: "google")?.rawValue == "geminiTranscribe",
            """
            the merged Google Provider row defaults to its FIRST catalog entry, so \
            geminiTranscribe must keep Chirp's array index — otherwise picking "Google" \
            selects the BYOK `gemini` LLM tier.
            """
        )
    }

    @Test("The streaming cloud-tier picker offers exactly the routed vendors")
    func streamingEligibleTiersAreExactlyTheRoutedVendors() {
        // The guard that stops someone flipping a `models[].streaming` flag on a
        // vendor HyperWhisper Cloud serves no WebSocket route for and shipping a
        // 404 at dictation time. The STT catalog has no `enabled` gate to hide a
        // half-finished vendor behind, and the live session derives its route as
        // `/ws/streaming-{sttProvider}` with no allow-list of its own — so this
        // list IS the allow-list. Widen it only alongside the backend route.
        #expect(
            CloudAccuracyTier.streamingEligibleTiers.map(\.rawValue) == ["deepgramNova3", "geminiTranscribe"]
        )

        // Every offered tier must render a label and derive a route.
        for tier in CloudAccuracyTier.streamingEligibleTiers {
            #expect(!tier.sttProvider.isEmpty)
            #expect(CloudSTTCatalog.shared.entry(byId: tier.rawValue)?.access?.cloudTierEligible == true)
        }

        // Route derivation, including the fallback. deepgramNova3 must reproduce
        // the literal the strategy hard-coded before the picker existed, because
        // every already-installed client persists no tier at all.
        //
        // The socket itself is built by `hw_net::live::hw_cloud` since issue
        // #326, and its `stt_provider_for_tier` is `pub(super)` — so these are
        // macOS's reading of the SAME catalog file the core `include_str!`s,
        // asserted here because there is no exported function to ask. A catalog
        // edit that renames an `sttProvider` out from under the backend's route
        // table fails here first.
        #expect(StreamingCloudTier.resolveSttProvider("deepgramNova3") == "deepgram")
        #expect(StreamingCloudTier.resolveSttProvider("geminiTranscribe") == "gemini-transcribe")
        for bogus in [nil, "", "   ", "notATier", "groqWhisper"] as [String?] {
            #expect(StreamingCloudTier.resolveSttProvider(bogus) == "deepgram")
        }

        // The same clamp the settings Picker binds through. A value it cannot
        // render as a tag shows a BLANK row, and a backup restore or a Local API
        // write can both put one there, so the clamp has to hold on the id too
        // and not only on the derived route.
        #expect(StreamingCloudTier.normalizedCloudTier(" geminiTranscribe ") == "geminiTranscribe")
        #expect(StreamingCloudTier.normalizedCloudTier("GEMINITRANSCRIBE") == "geminiTranscribe")
        for bogus in [nil, "", "   ", "notATier", "groqWhisper"] as [String?] {
            #expect(StreamingCloudTier.normalizedCloudTier(bogus) == "deepgramNova3")
        }
        #expect(
            CloudAccuracyTier.streamingEligibleTiers.map(\.rawValue)
                .contains(StreamingCloudTier.defaultCloudTier),
            "the fallback must itself be offered, or the picker renders blank by default"
        )

        // The auto-detect vocabulary gate is Deepgram's constraint alone. This
        // one DOES cross the FFI — it is the core's own capability table, the
        // same one `hw_cloud::connect` consults before it puts `vocabulary=` on
        // the URL — so the settings warning cannot drift from the wire.
        #expect(StreamingCloudTier.tierRequiresLanguageForVocabulary("deepgramNova3"))
        #expect(!StreamingCloudTier.tierRequiresLanguageForVocabulary("geminiTranscribe"))
    }

    @Test("Retired cloud models are not selectable")
    func retiredCloudModelsAreNotSelectable() {
        let retired = Set([
            "universal-3-pro", "universal-3-pro-medical",
            "stt-async-v4", "stt-async-v5", "gemini-3.1-flash-lite-preview",
            "gemini-2.5-pro", "gemini-2.5-flash",
            // 15 Dec 2026 lineup review.
            "universal-3-5-pro", "universal-3-5-pro-medical", "nova-2-general", "nova-2-medical",
            "mai-transcribe-1.5", "voxtral-mini-latest", "scribe_v1",
        ]).union(Self.lineupReview20261215.map { $0.0 })
        #expect(CloudTranscriptionModels.availableModels.allSatisfy { !retired.contains($0.id) })
    }
}
