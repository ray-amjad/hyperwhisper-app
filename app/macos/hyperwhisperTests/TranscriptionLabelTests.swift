//
//  TranscriptionLabelTests.swift
//  hyperwhisperTests
//
//  Option A model label: the maker's logo + model name + route badge. The
//  Windows/Linux counterpart is HyperWhisper.Application.Tests/TranscriptionLabelTests.cs.
//

import CoreData
import Foundation
import Testing
@testable import HyperWhisper

struct TranscriptionLabelTests {
    @Test("Route phrases are catalogued in every locale; the company fills the own-key slot")
    func routePhrasesAreLocalized() throws {
        let locales = try ProductionSource.localeDirectories()
        #expect(locales.count == 40)
        for locale in locales {
            let lines = try ProductionSource.localizableLines(of: locale)
            let name = locale.lastPathComponent
            if let cloud = ProductionSource.onlyLine(forKey: "model.label.route.hyperwhisperCloud", in: lines, locale: locale) {
                #expect(cloud.contains("HyperWhisper Cloud"), "\(name): \(cloud)")
            }
            if let ownKey = ProductionSource.onlyLine(forKey: "model.label.route.ownKey", in: lines, locale: locale) {
                #expect(ownKey.components(separatedBy: "%@").count == 2, "\(name): \(ownKey)")
            }
            _ = ProductionSource.onlyLine(forKey: "model.label.route.thisMac", in: lines, locale: locale)
        }
    }

    @Test("HyperWhisper Cloud names the tier's model and the catalog vendor")
    func hyperWhisperCloudGrok() {
        let label = TranscriptionLabel.forMode(
            model: "cloud",
            cloudProvider: "hyperwhisper",
            cloudAccuracyTier: "grokStt",
            cloudTranscriptionModel: "grok-voice-transcribe-2.0",
            localDisplayName: nil
        )
        #expect(label.route == .hyperwhisperCloud)
        #expect(label.vendorName == "SpaceXAI")
        #expect(label.modelName == "Grok Voice Transcribe 2")
        #expect(label.logoAssetName == "providerGrok")
        #expect(label.tooltip == "Grok Voice Transcribe 2 · SpaceXAI · via HyperWhisper Cloud")
    }

    @Test("A blank cloud provider is HyperWhisper Cloud, and an unoffered model falls back to the tier default")
    func blankProviderAndTierDefault() {
        let label = TranscriptionLabel.forMode(
            model: "cloud",
            cloudProvider: nil,
            cloudAccuracyTier: "grokStt",
            cloudTranscriptionModel: "whisper-1",
            localDisplayName: nil
        )
        #expect(label.route == .hyperwhisperCloud)
        #expect(label.modelId == "grok-voice-transcribe-2.0")
    }

    @Test("Own key uses the catalog vendor name, not the provider enum's")
    func ownKeyGrok() {
        let label = TranscriptionLabel.forMode(
            model: "cloud",
            cloudProvider: "grok",
            cloudAccuracyTier: nil,
            cloudTranscriptionModel: "",
            localDisplayName: nil
        )
        #expect(label.route == .ownKey)
        #expect(label.vendorName == "SpaceXAI")
        #expect(label.modelName == "Grok Voice Transcribe 2")
        #expect(label.tooltip == "Grok Voice Transcribe 2 · SpaceXAI · your SpaceXAI key")
    }

    @Test("A mode on a removed id is labelled with the successor it sends (#3217)")
    func removedIdsLabelTheSentSuccessor() {
        // HyperWhisper Cloud: the tier-scoped successor, never the tier default
        // (Nova 3 General would hide that medical still runs).
        let cloud = TranscriptionLabel.forMode(
            model: "cloud",
            cloudProvider: "hyperwhisper",
            cloudAccuracyTier: "deepgramNova3",
            cloudTranscriptionModel: "nova-2-medical",
            localDisplayName: nil
        )
        #expect(cloud.modelId == "nova-3-medical")
        #expect(cloud.modelName == "Nova 3 Medical")

        // Own key: the History row records the id the core's request builder sends.
        for (provider, stored, sent) in [
            ("deepgram", "nova-2-general", "nova-3-general"),
            ("deepgram", "nova-2-medical", "nova-3-medical"),
            ("assemblyai", "universal-3-5-pro", "assemblyai-stt-3-7"),
            ("mistral", "voxtral-mini-latest", "voxtral-mini-transcribe-3-0"),
        ] {
            let label = TranscriptionLabel.forMode(
                model: "cloud",
                cloudProvider: provider,
                cloudAccuracyTier: nil,
                cloudTranscriptionModel: stored,
                localDisplayName: nil
            )
            #expect(label.route == .ownKey)
            #expect(label.modelId == sent, "\(provider) \(stored)")
            #expect(CloudTranscriptionModels.byokWireModelId(stored, provider: CloudProvider.parse(provider)) == sent)
        }
        // A provider whose request sends the stored id verbatim keeps it.
        #expect(CloudTranscriptionModels.byokWireModelId("whisper-large-v3-turbo", provider: .groq) == "whisper-large-v3-turbo")
    }

    @Test("byokWireModelId follows each request path's case and padding rule (#3217 review)")
    func byokWireModelIdMatchesEachBuilder() {
        let grokDefault = CloudTranscriptionModels.defaultModel(for: .grok)
        for (provider, raw, sent) in [
            // Deepgram / Mistral: trim, then case-insensitive alias.
            (CloudProvider.deepgram, "NOVA-2-General", "nova-3-general"),
            (.deepgram, " Nova-2-Medical ", "nova-3-medical"),
            (.mistral, " Voxtral-Mini-Latest ", "voxtral-mini-transcribe-3-0"),
            // AssemblyAI: case-insensitive on the id as passed, never trimmed.
            (.assemblyAI, "Universal-3-5-Pro", "assemblyai-stt-3-7"),
            (.assemblyAI, " universal-3-5-pro ", " universal-3-5-pro "),
            // Soniox: trim, then only the exact lowercase retired ids.
            (.soniox, "stt-async-v5", "stt-async-v6"),
            (.soniox, " stt-async-v4 ", "stt-async-v6"),
            (.soniox, "STT-ASYNC-V5", "STT-ASYNC-V5"),
            // OpenAI / Gemini / Gemini Transcribe (#3216): trim, then case-insensitive alias.
            (.openai, " Whisper-1 ", "gpt-transcribe"),
            (.gemini, "Gemini-2.5-Flash-Lite", "gemini-3.5-flash-lite"),
            (.geminiTranscribe, " gemini-3.5-transcribe ", "gemini-transcribe-1"),
            // Grok: GrokSTTProvider passes no model, so the core sends the default.
            (.grok, "Grok-Voice-Transcribe-1.0", grokDefault),
            // Blank is each provider's default.
            (.deepgram, "  ", CloudTranscriptionModels.defaultModel(for: .deepgram)),
        ] {
            #expect(CloudTranscriptionModels.byokWireModelId(raw, provider: provider) == sent,
                    "\(provider.rawValue) '\(raw)'")
        }
        // The History label takes the RAW stored id, as the provider hands it to the core.
        let soniox = TranscriptionLabel.forMode(
            model: "cloud",
            cloudProvider: "soniox",
            cloudAccuracyTier: nil,
            cloudTranscriptionModel: "STT-ASYNC-V5",
            localDisplayName: nil
        )
        #expect(soniox.modelId == "STT-ASYNC-V5")
    }

    @Test("A retired id labels the successor the router sends, on Cloud and own key")
    func retiredIdsLabelTheirSuccessor() {
        // Codex review of #3216: the send paths resolve aliases first, so the
        // label and the History stamp must not fall to the tier default (Cloud)
        // or keep the stored id (own key).
        let cloudCases: [(tier: String, stored: String, sent: String)] = [
            ("gemini", "gemini-2.5-flash-lite", "gemini-3.5-flash-lite"),
            ("gemini", "gemini-3.1-pro-preview", "gemini-3.8-flash"),
            ("openaiWhisper", "whisper-1", "gpt-transcribe"),
            ("geminiTranscribe", "gemini-3.5-transcribe", "gemini-transcribe-1"),
        ]
        for c in cloudCases {
            let label = TranscriptionLabel.forMode(
                model: "cloud", cloudProvider: "hyperwhisper", cloudAccuracyTier: c.tier,
                cloudTranscriptionModel: c.stored, localDisplayName: nil
            )
            #expect(label.route == .hyperwhisperCloud)
            #expect(label.modelId == c.sent, "Cloud \(c.tier) on \(c.stored)")
        }
        let ownCases: [(provider: String, stored: String, sent: String)] = [
            ("openai", "whisper-1", "gpt-transcribe"),
            ("openai", "gpt-4o-mini-transcribe-2025-12-15", "gpt-transcribe"),
            ("gemini", "gemini-2.5-flash-lite", "gemini-3.5-flash-lite"),
            ("gemini", "gemini-3.1-flash-lite", "gemini-3.5-flash-lite"),
            (CloudProvider.geminiTranscribe.rawValue, "gemini-3.5-transcribe", "gemini-transcribe-1"),
        ]
        for c in ownCases {
            let label = TranscriptionLabel.forMode(
                model: "cloud", cloudProvider: c.provider, cloudAccuracyTier: nil,
                cloudTranscriptionModel: c.stored, localDisplayName: nil
            )
            #expect(label.route == .ownKey)
            #expect(label.modelId == c.sent, "own key \(c.provider) on \(c.stored)")
            // The provider's own send path resolves through the Swift table.
            #expect(label.modelId == CloudTranscriptionModels.resolveModelAlias(
                c.stored, provider: CloudProvider.parse(c.provider)))
        }
    }

    @Test("On-device models name their maker")
    func onDevice() {
        let parakeet = TranscriptionLabel.forMode(
            model: "parakeet-tdt-0.6b-v2", cloudProvider: nil, cloudAccuracyTier: nil,
            cloudTranscriptionModel: nil, localDisplayName: "Parakeet V2 (English)"
        )
        #expect(parakeet.route == .onDevice)
        #expect(parakeet.vendorName == "NVIDIA")
        #expect(parakeet.logoAssetName == "providerNvidia")
        #expect(parakeet.tooltip == "Parakeet V2 (English) · NVIDIA · on this Mac")

        let whisper = TranscriptionLabel.forLocalModel("base")
        #expect(whisper.vendorName == "OpenAI")
        #expect(whisper.modelName == "base")
    }

    @Test("History: a stored label round-trips; a legacy row has none")
    func history() {
        let stored = TranscriptionLabel.fromStored(
            route: "hyperwhisperCloud", vendorKey: "xai",
            modelId: "grok-voice-transcribe-2.0", modelName: "Grok Voice Transcribe 2"
        )
        #expect(stored?.route == .hyperwhisperCloud)
        #expect(stored?.vendorName == "SpaceXAI")
        #expect(stored?.modelName == "Grok Voice Transcribe 2")

        #expect(TranscriptionLabel.fromStored(route: nil, vendorKey: nil, modelId: nil, modelName: nil) == nil)
        #expect(TranscriptionLabel.fromStored(route: "ownKey", vendorKey: "xai", modelId: "", modelName: nil) == nil)
        #expect(TranscriptionRoute(rawValue: "onDevice") == .onDevice)
    }

    @Test("Cloud vs on-device follows the router: a nil or blank model is a cloud mode")
    func blankModelIsCloud() {
        for model in [nil, "", "  ", "Cloud"] as [String?] {
            let label = TranscriptionLabel.forMode(
                model: model, cloudProvider: nil, cloudAccuracyTier: "grokStt",
                cloudTranscriptionModel: nil, localDisplayName: nil
            )
            #expect(label.route == .hyperwhisperCloud, "model \(String(describing: model))")
        }
        let local = TranscriptionLabel.forMode(
            model: "base", cloudProvider: "hyperwhisper", cloudAccuracyTier: "grokStt",
            cloudTranscriptionModel: nil, localDisplayName: nil
        )
        #expect(local.route == .onDevice)
    }

    @Test("The label of a HyperWhisper Cloud call is the tier and model it reports it sent")
    func sentCloudModelLabel() {
        let label = TranscriptionLabel.forSentCloudModel(accuracyTier: "grokStt", modelId: "grok-voice-transcribe-2.0")
        #expect(label?.route == .hyperwhisperCloud)
        #expect(label?.modelName == "Grok Voice Transcribe 2")
        #expect(TranscriptionLabel.forSentCloudModel(accuracyTier: nil, modelId: nil) == nil)
    }

    // MARK: - Completing a recording saves the model (review round 1)

    private struct StampedRow: Sendable {
        let route: String?
        let vendor: String?
        let modelId: String?
        let modelName: String?
    }

    private func stampedRow(_ id: NSManagedObjectID, in persistence: PersistenceController) async throws -> StampedRow {
        let context = persistence.container.newBackgroundContext()
        let row = await context.perform { () -> StampedRow? in
            guard let transcript = try? context.existingObject(with: id) as? Transcript else { return nil }
            return StampedRow(
                route: transcript.value(forKey: "transcriptionRoute") as? String,
                vendor: transcript.value(forKey: "transcriptionVendor") as? String,
                modelId: transcript.value(forKey: "transcriptionModelId") as? String,
                modelName: transcript.value(forKey: "transcriptionModelName") as? String
            )
        }
        return try #require(row)
    }

    @MainActor
    private func makeMode(_ name: String, model: String, in persistence: PersistenceController) throws -> Mode {
        let mode = Mode(context: persistence.container.viewContext)
        mode.id = UUID()
        mode.name = name
        mode.model = model
        mode.createdDate = Date()
        mode.modifiedDate = Date()
        if model == "cloud" {
            mode.cloudProvider = "hyperwhisper"
            mode.cloudAccuracyTier = "grokStt"
            mode.cloudTranscriptionModel = "grok-voice-transcribe-2.0"
        }
        try persistence.container.viewContext.save()
        return mode
    }

    @MainActor
    private func result(mode: Mode?, provider: String) -> TranscriptionResult {
        TranscriptionResult(
            text: "hello", rawText: "hello", timestamp: Date(), duration: 0,
            mode: mode, provider: provider, wasPostProcessed: false, postProcessingProvider: nil,
            // As the pipeline does: the label is taken when the provider is selected.
            modeLabel: mode.map { TranscriptionLabel.forMode($0, localDisplayName: provider) }
        )
    }

    /// The dictation save: the row stores only the mode's NAME (no
    /// `modeRelationship`), and the pipeline's label rides on the result.
    /// Review round 2: the mode is switched to on-device while the cloud
    /// request is in flight; the row keeps the cloud model that ran.
    @MainActor
    @Test("A completed dictation saves the model that ran, even if the mode was edited mid-request")
    func dictationSaveStampsTheModel() async throws {
        let persistence = PersistenceController(inMemory: true)
        let mode = try makeMode("Label Cloud Mode", model: "cloud", in: persistence)
        let created = await persistence.createProcessingTranscriptInBackground(
            duration: 2, mode: "Label Cloud Mode", audioFilePath: "/tmp/hw-3198-cloud.wav", trimmedAudioPath: nil
        )
        let id = try #require(created)

        let inFlight = result(mode: mode, provider: "HyperWhisper Cloud")
        mode.model = "parakeet-tdt-0.6b-v2"
        try persistence.container.viewContext.save()

        let saved = await RecordingTranscriptionFlow.saveBatchTranscript(
            inFlight, to: id, persistence: persistence
        )
        #expect(saved)

        let row = try await stampedRow(id, in: persistence)
        #expect(row.route == "hyperwhisperCloud")
        #expect(row.vendor == "xai")
        #expect(row.modelId == "grok-voice-transcribe-2.0")
        #expect(row.modelName == "Grok Voice Transcribe 2")
    }

    @Test("Live streaming names the streaming provider's model, from the values the client was built with")
    func streamingLabels() throws {
        // HyperWhisper Cloud live: the tier's streaming model; a tier with no
        // live route reads as the relay's Deepgram fallback.
        for tier in [nil, "deepgramNova3", "grokStt"] as [String?] {
            let cloud = try #require(TranscriptionLabel.forStreaming(provider: .hyperwhisperCloud, model: "nova-3-general", cloudTier: tier))
            #expect(cloud.route == .hyperwhisperCloud)
            #expect(cloud.vendorKey == "deepgram")
            #expect(cloud.modelId == "nova-3-general")
            #expect(cloud.modelName == "Nova 3 General")
        }
        let gemini = try #require(TranscriptionLabel.forStreaming(provider: .hyperwhisperCloud, model: nil, cloudTier: "geminiTranscribe"))
        #expect(gemini.modelId == "gemini-3.5-transcribe-live")

        // SpaceXAI's socket pins the grokStt default; the Deepgram model box
        // it is also handed is not its model.
        let grok = try #require(TranscriptionLabel.forStreaming(provider: .xai, model: "nova-3-general", cloudTier: nil))
        #expect(grok.route == .ownKey)
        #expect(grok.vendorName == "SpaceXAI")
        #expect(grok.modelName == "Grok Voice Transcribe 2")

        let deepgram = try #require(TranscriptionLabel.forStreaming(provider: .deepgram, model: "nova-3-medical", cloudTier: nil))
        #expect(deepgram.route == .ownKey)
        #expect(deepgram.modelName == "Nova 3 Medical")

        // ElevenLabs' live model has no catalog row: the company, never the batch Scribe v2.
        let eleven = try #require(TranscriptionLabel.forStreaming(provider: .elevenLabs, model: nil, cloudTier: nil))
        #expect(eleven.vendorName == "ElevenLabs")
        #expect(eleven.modelName == "ElevenLabs")
        #expect(eleven.modelId == "")

        let parakeet = try #require(TranscriptionLabel.forStreaming(
            provider: .parakeetLocal, model: "parakeet-tdt-0.6b-v2", cloudTier: nil, localDisplayName: "Parakeet V2 (English)"
        ))
        #expect(parakeet.route == .onDevice)
        #expect(parakeet.vendorName == "NVIDIA")
        #expect(parakeet.modelName == "Parakeet V2 (English)")
    }

    /// The streaming save passes the label captured at stream start; the row's
    /// mode (here on-device) did not run and must not label it.
    @MainActor
    @Test("A live-streaming save stamps the streaming model, not the mode's")
    func streamingSaveStampsTheStreamingModel() async throws {
        let persistence = PersistenceController(inMemory: true)
        _ = try makeMode("Label Streaming Mode", model: "parakeet-tdt-0.6b-v2", in: persistence)
        let created = await persistence.createProcessingTranscriptInBackground(
            duration: 0, mode: "Label Streaming Mode", audioFilePath: nil, trimmedAudioPath: nil
        )
        let id = try #require(created)
        let label = TranscriptionLabel.forStreaming(provider: .xai, model: nil, cloudTier: nil)

        let saved = await persistence.updateTranscriptWithTranscriptionInBackground(
            transcriptID: id,
            transcribedText: "streamed words",
            transcriptionProvider: "SpaceXAI (Streaming)",
            modeLabel: label,
            stampsModeLabel: label != nil
        )
        #expect(saved)

        let row = try await stampedRow(id, in: persistence)
        #expect(row.route == "ownKey")
        #expect(row.vendor == "xai")
        #expect(row.modelName == "Grok Voice Transcribe 2")
    }

    /// No mode on the result: the writer finds the row's mode by its stored name.
    @MainActor
    @Test("Without the mode, the save finds it by the row's mode name")
    func saveResolvesTheModeByName() async throws {
        let persistence = PersistenceController(inMemory: true)
        _ = try makeMode("Label Parakeet Mode", model: "parakeet-tdt-0.6b-v2", in: persistence)
        let created = await persistence.createProcessingTranscriptInBackground(
            duration: 2, mode: "Label Parakeet Mode", audioFilePath: "/tmp/hw-3198-local.wav", trimmedAudioPath: nil
        )
        let id = try #require(created)

        let saved = await RecordingTranscriptionFlow.saveBatchTranscript(
            result(mode: nil, provider: "Parakeet V2 (English)"), to: id, persistence: persistence
        )
        #expect(saved)

        let row = try await stampedRow(id, in: persistence)
        #expect(row.route == "onDevice")
        #expect(row.vendor == "nvidia")
        #expect(row.modelId == "parakeet-tdt-0.6b-v2")
        #expect(row.modelName == "Parakeet V2 (English)")
    }

    /// Mac verify: the History row said "Parakeet TDT" (the engine's provider
    /// string) while the card and status bar said Parakeet V2. The pipeline's
    /// label now takes the card's catalog name for the model id.
    @MainActor
    @Test("On-device History label uses the card's catalog name, not the engine string")
    func onDeviceHistoryNameMatchesTheCard() throws {
        let persistence = PersistenceController(inMemory: true)
        let mode = try makeMode("Label Parakeet Name", model: "parakeet-tdt-0.6b-v2", in: persistence)
        let whisper = WhisperModelManager()
        let parakeet = ParakeetModelManager()
        let pipeline = TranscriptionPipeline()
        pipeline.setModelManager(whisper)
        pipeline.setParakeetModelManager(parakeet)

        let cardName = TranscriptionModelCatalog(whisper: whisper, parakeet: parakeet)
            .displayName(for: "parakeet-tdt-0.6b-v2")
        #expect(cardName == "Parakeet V2 (English)")

        let label = pipeline.historyLabel(for: mode, providerName: "Parakeet TDT")
        #expect(label.route == .onDevice)
        #expect(label.modelId == "parakeet-tdt-0.6b-v2")
        #expect(label.modelName == cardName)
        #expect(pipeline.localModelDisplayName(for: "parakeet-tdt-0.6b-v2") == cardName)

        // Cloud keeps its own name; the local lookup does not touch it.
        mode.model = "cloud"
        mode.cloudProvider = "hyperwhisper"
        mode.cloudAccuracyTier = "grokStt"
        #expect(pipeline.historyLabel(for: mode, providerName: "HyperWhisper Cloud").route == .hyperwhisperCloud)
    }

    /// Codex on 385ea04b: a V2 -> V3 mode switch during a transcription defers
    /// preparation, so `modelReadyState` still says "Parakeet V2" while the
    /// mode says V3. `ModelStatusBar` takes the mode's catalog name, logo and
    /// badge only when the state's name is the one the coordinator gives the
    /// mode's own model.
    @MainActor
    @Test("Status bar follows the loaded model, not a mode whose preparation is deferred")
    func statusBarReadyNameMatchesOnlyTheLoadedModel() {
        let v2 = TranscriptionModelManager.readyName(for: "parakeet-tdt-0.6b-v2")
        let v3 = TranscriptionModelManager.readyName(for: "parakeet-tdt-0.6b-v3")
        #expect(v2 == "Parakeet V2")
        #expect(v3 == "Parakeet V3")
        #expect(v3 != v2)
        #expect(TranscriptionModelManager.readyName(for: "cloud") == "Cloud")
        #expect(TranscriptionModelManager.readyName(for: "") == "Cloud")
        #expect(TranscriptionModelManager.readyName(for: "apple-speech-analyzer") == "Apple Speech")
        #expect(TranscriptionModelManager.readyName(for: "parakeet-tdt-0.6b-v2") != "Cloud")
    }
}
