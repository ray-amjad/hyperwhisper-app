//
//  ModeEditorSeedTests.swift
//  hyperwhisperTests
//
//  First direct cover for the EDIT branch of the mode editor's seeding
//  (issue #730). `ModeEditorView.init` used to work these values out in place,
//  where no test could reach them; `ModeEditorSeed.make` is the same logic as
//  a pure function, so each migration it performs is asserted here by calling
//  it on a real Core Data `Mode`.
//
//  `Mode`'s Core Data attribute defaults are hostile (`cloudProvider` is
//  "openai", `cloudTranscriptionModel` is "whisper-1", `postProcessingProvider`
//  is "openai"), so every test sets the fields its case depends on explicitly,
//  including the ones it needs to be nil.
//

import CoreData
import Foundation
import Testing

@testable import HyperWhisper

@MainActor
@Suite("Mode editor EDIT seed")
struct ModeEditorSeedTests {

    // The controller is a PARAMETER and every caller holds it for the length of
    // the test: a store dropped inside this helper deallocates on return, the
    // Mode faults, and every attribute reads back as its zero value.
    private func makeMode(in persistence: PersistenceController) -> Mode {
        let mode = Mode(context: persistence.container.viewContext)
        mode.id = UUID()
        mode.name = "Work"
        mode.preset = "hyper"
        mode.model = "cloud"
        mode.postProcessingMode = PostProcessingMode.cloud.rawValue
        mode.postProcessingProvider = nil
        mode.cloudProvider = CloudProvider.openai.rawValue
        mode.cloudTranscriptionModel = "whisper-1"
        mode.cloudAccuracyTier = CloudAccuracyTier.deepgramNova3.rawValue
        return mode
    }

    // MARK: - Legacy voiceToText preset

    @Test func theLegacyVoiceToTextPresetOpensAsHyperWithPostProcessingOff() {
        let persistence = PersistenceController(inMemory: true)
        let mode = makeMode(in: persistence)
        mode.preset = "voiceToText"
        mode.postProcessingMode = PostProcessingMode.cloud.rawValue

        let seed = ModeEditorSeed.make(mode: mode, availableModelIds: [])

        #expect(seed.preset == "hyper")
        #expect(seed.postProcessingMode == .off)
    }

    @Test func anyOtherPresetAndItsPostProcessingModeAreKept() {
        let persistence = PersistenceController(inMemory: true)
        let mode = makeMode(in: persistence)
        mode.preset = "email"
        mode.postProcessingMode = PostProcessingMode.local.rawValue

        let seed = ModeEditorSeed.make(mode: mode, availableModelIds: [])

        #expect(seed.preset == "email")
        #expect(seed.postProcessingMode == .local)
    }

    // MARK: - No saved transcription model

    /// A backup restore or a Local API PATCH can leave a mode with a provider
    /// and no model. It opens on THAT provider's default, not "whisper-1".
    @Test func noSavedModelFallsBackToTheSavedProvidersDefault() {
        let persistence = PersistenceController(inMemory: true)
        let mode = makeMode(in: persistence)
        mode.cloudProvider = CloudProvider.deepgram.rawValue

        for stored: String? in [nil, "", "   "] {
            mode.cloudTranscriptionModel = stored
            let seed = ModeEditorSeed.make(mode: mode, availableModelIds: [])
            #expect(seed.cloudTranscriptionModel == CloudTranscriptionModels.defaultModel(for: .deepgram))
            #expect(seed.cloudTranscriptionModel != "whisper-1")
            #expect(seed.cloudProvider == CloudProvider.deepgram.rawValue)
        }
    }

    @Test func noSavedModelOnAnUnknownProviderFallsBackToWhisper1() {
        let persistence = PersistenceController(inMemory: true)
        let mode = makeMode(in: persistence)
        mode.cloudProvider = "not-a-provider"
        mode.cloudTranscriptionModel = nil

        let seed = ModeEditorSeed.make(mode: mode, availableModelIds: [])

        // The OpenAI default, never the retired "whisper-1" (Ray's 2026-12-15
        // model review).
        #expect(seed.cloudTranscriptionModel == CloudTranscriptionModels.defaultModelId)
        #expect(seed.cloudTranscriptionModel == "gpt-transcribe")
    }

    @Test func aSavedModelIsKept() {
        let persistence = PersistenceController(inMemory: true)
        let mode = makeMode(in: persistence)
        mode.cloudProvider = CloudProvider.openai.rawValue
        mode.cloudTranscriptionModel = "gpt-transcribe"

        let seed = ModeEditorSeed.make(mode: mode, availableModelIds: [])

        #expect(seed.cloudTranscriptionModel == "gpt-transcribe")
    }

    /// Ray's 2026-12-15 model review removed these speech rows. A mode saved on
    /// one opens on its successor, so the Model picker shows a live row instead
    /// of a blank menu button.
    @Test func aSavedRetiredModelOpensOnItsSuccessor() {
        let persistence = PersistenceController(inMemory: true)
        let mode = makeMode(in: persistence)
        let cases: [(CloudProvider, String, String)] = [
            (.openai, "whisper-1", "gpt-transcribe"),
            (.openai, "gpt-4o-transcribe", "gpt-transcribe"),
            (.openai, "gpt-4o-mini-transcribe", "gpt-transcribe"),
            (.openai, "gpt-4o-mini-transcribe-2025-12-15", "gpt-transcribe"),
            (.gemini, "gemini-2.5-flash-lite", "gemini-3.5-flash-lite"),
            (.gemini, "gemini-3.1-flash-lite", "gemini-3.5-flash-lite"),
            (.gemini, "gemini-3.6-flash", "gemini-3.8-flash"),
            (.gemini, "gemini-3.1-pro-preview", "gemini-3.8-flash"),
            (.geminiTranscribe, "gemini-3.5-transcribe", "gemini-transcribe-1"),
        ]
        for (provider, stored, successor) in cases {
            mode.cloudProvider = provider.rawValue
            mode.cloudTranscriptionModel = stored
            let seed = ModeEditorSeed.make(mode: mode, availableModelIds: [])
            #expect(seed.cloudTranscriptionModel == successor, "\(provider.rawValue)/\(stored)")
        }
    }

    // MARK: - Cloud provider spelling

    /// Windows and Linux back up `cloudProvider` in camelCase. The provider
    /// picker tags its rows with the lowercase raw value, so the seed must
    /// canonicalise it or the menu renders blank.
    @Test func aWindowsCamelCaseProviderIsCanonicalised() {
        let persistence = PersistenceController(inMemory: true)
        let mode = makeMode(in: persistence)
        mode.cloudProvider = "geminiTranscribe"
        mode.cloudTranscriptionModel = "gemini-transcribe-1"

        let seed = ModeEditorSeed.make(mode: mode, availableModelIds: [])

        #expect(seed.cloudProvider == CloudProvider.geminiTranscribe.rawValue)
        #expect(seed.cloudProvider == "geminitranscribe")
        // Not a legacy standalone provider, so the stored tier is untouched.
        #expect(seed.cloudAccuracyTier == CloudAccuracyTier.deepgramNova3.rawValue)
    }

    // MARK: - Legacy Azure / Google providers

    /// Azure MAI and Google Chirp were once standalone providers. They now
    /// live under HyperWhisper Cloud as accuracy tiers, and a Cloud
    /// post-processing mode with no stored provider gets HyperWhisper Cloud's.
    @Test func aLegacyAzureProviderFoldsIntoTheHyperWhisperCloudTier() {
        let persistence = PersistenceController(inMemory: true)
        let mode = makeMode(in: persistence)
        mode.cloudProvider = "microsoftAzureSpeech"
        mode.postProcessingProvider = nil

        let seed = ModeEditorSeed.make(mode: mode, availableModelIds: [])

        #expect(seed.cloudProvider == CloudProvider.hyperwhisper.rawValue)
        #expect(seed.cloudAccuracyTier == CloudAccuracyTier.azureMaiTranscribe.rawValue)
        #expect(seed.postProcessingProvider == PostProcessingProvider.hyperwhisper.storageValue)
    }

    @Test func aLegacyGoogleProviderFoldsIntoTheHyperWhisperCloudTier() {
        let persistence = PersistenceController(inMemory: true)
        let mode = makeMode(in: persistence)
        mode.cloudProvider = "googlespeech"

        let seed = ModeEditorSeed.make(mode: mode, availableModelIds: [])

        #expect(seed.cloudProvider == CloudProvider.hyperwhisper.rawValue)
        #expect(seed.cloudAccuracyTier == CloudAccuracyTier.geminiTranscribe.rawValue)
    }

    @Test func aStoredPostProcessingProviderIsKeptOnALegacyProvider() {
        let persistence = PersistenceController(inMemory: true)
        let mode = makeMode(in: persistence)
        mode.cloudProvider = "microsoftAzureSpeech"
        mode.postProcessingProvider = PostProcessingProvider.anthropic.rawValue

        let seed = ModeEditorSeed.make(mode: mode, availableModelIds: [])

        #expect(seed.postProcessingProvider == PostProcessingProvider.anthropic.rawValue)
    }

    // MARK: - Stored local model (issue #1434)

    @Test func aStoredLocalModelThatIsNotInstalledIsKeptAndReportedMissing() {
        let persistence = PersistenceController(inMemory: true)
        let mode = makeMode(in: persistence)
        mode.model = "large-v3"

        let seed = ModeEditorSeed.make(mode: mode, availableModelIds: ["base"])

        #expect(seed.provider == .local)
        #expect(seed.model == "large-v3")
        #expect(seed.missingLocalModelId == "large-v3")
    }

    // MARK: - Removed ids (15 Dec 2026 lineup review, Codex review on #3217)

    /// A HyperWhisper Cloud mode saved with a removed id opens on its successor, so
    /// opening and saving it cannot drop medical (`nova-2-medical` used to fall to
    /// the tier default `nova-3-general`). Live Cloud rows are never rewritten.
    @Test func aCloudModeOnARemovedIdOpensOnItsSuccessor() {
        let persistence = PersistenceController(inMemory: true)
        let cases: [(saved: String, tier: CloudAccuracyTier, expected: String)] = [
            ("nova-2-medical", .deepgramNova3, "nova-3-medical"),
            ("nova-2-general", .deepgramNova3, "nova-3-general"),
            ("universal-3-5-pro", .assemblyAI, "assemblyai-stt-3-7"),
            ("mai-transcribe-1.5", .azureMaiTranscribe, "mai-transcribe-2"),
            ("voxtral-mini-latest", .mistralVoxtral, "voxtral-mini-transcribe-3-0"),
            // #3216 retired whisper-1 on Cloud too; the live row stays put.
            ("whisper-1", .openaiWhisper, "gpt-transcribe"),
            ("gpt-transcribe", .openaiWhisper, "gpt-transcribe"),
        ]
        for c in cases {
            let mode = makeMode(in: persistence)
            mode.cloudProvider = CloudProvider.hyperwhisper.rawValue
            mode.cloudAccuracyTier = c.tier.rawValue
            mode.cloudTranscriptionModel = c.saved
            let seed = ModeEditorSeed.make(mode: mode, availableModelIds: [])
            #expect(seed.cloudTranscriptionModel == c.expected, "\(c.saved)")
        }
    }

    /// An alias never moves a Cloud mode to a sibling tier (Codex review round 2,
    /// #3217): `gemini-2.0-flash` aliases to `gemini-3.8-flash`, a row of tier
    /// `gemini`, not of the saved `geminiTranscribe`, so the seed keeps the saved
    /// id, the tier stays put, and the tier picker shows the tier default that the
    /// send path runs.
    @Test func aCloudAliasIntoASiblingTierIsRejected() {
        let persistence = PersistenceController(inMemory: true)
        let mode = makeMode(in: persistence)
        mode.cloudProvider = CloudProvider.hyperwhisper.rawValue
        mode.cloudAccuracyTier = CloudAccuracyTier.geminiTranscribe.rawValue
        mode.cloudTranscriptionModel = "gemini-2.0-flash"
        let seed = ModeEditorSeed.make(mode: mode, availableModelIds: [])
        #expect(seed.cloudTranscriptionModel == "gemini-2.0-flash")
        #expect(seed.cloudAccuracyTier == CloudAccuracyTier.geminiTranscribe.rawValue)
        #expect(CloudTranscriptionModels.cloudTierModelId(
            forSaved: "gemini-2.0-flash", tierId: CloudAccuracyTier.geminiTranscribe.rawValue) == nil)
        #expect(CloudTranscriptionModels.cloudTierModelId(
            forSaved: "nova-2-medical", tierId: CloudAccuracyTier.deepgramNova3.rawValue) == "nova-3-medical")
    }

    /// The same for an own-key mode, scoped by its provider.
    @Test func anOwnKeyModeOnARemovedIdOpensOnItsSuccessor() {
        let persistence = PersistenceController(inMemory: true)
        let cases: [(saved: String, provider: CloudProvider, expected: String)] = [
            ("nova-2-medical", .deepgram, "nova-3-medical"),
            ("nova-2-general", .deepgram, "nova-3-general"),
            ("universal-3-5-pro", .assemblyAI, "assemblyai-stt-3-7"),
            ("universal-3-5-pro-medical", .assemblyAI, "assemblyai-stt-3-7-medical"),
            ("voxtral-mini-latest", .mistral, "voxtral-mini-transcribe-3-0"),
        ]
        for c in cases {
            let mode = makeMode(in: persistence)
            mode.cloudProvider = c.provider.rawValue
            mode.cloudTranscriptionModel = c.saved
            let seed = ModeEditorSeed.make(mode: mode, availableModelIds: [])
            #expect(seed.cloudTranscriptionModel == c.expected, "\(c.saved)")
        }
    }
}
