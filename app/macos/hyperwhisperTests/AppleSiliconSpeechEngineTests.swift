//
//  AppleSiliconSpeechEngineTests.swift
//  hyperwhisperTests
//
//  Issue #3140: an Intel Mac was offered Parakeet and Nemotron downloads that
//  FluidAudio refuses to load there, and then a Re-download that could not help.
//

import Foundation
import Testing
@testable import HyperWhisper

@MainActor
struct AppleSiliconSpeechEngineTests {

    private static let gated = LibraryModelStatus.error("modelLibrary.local.requiresAppleSilicon".localized)

    private static func rows(_ capability: SystemCapability) -> [LibraryModel] {
        let library = ModelLibraryManager(capability: capability)
        return library.parakeetRows(from: ParakeetModelManager())
            + library.nemotronRows(from: NemotronModelManager())
    }

    @Test func intelRowsSayRequiresAppleSiliconAndOfferNoDownload() {
        let rows = Self.rows(.unsupported)
        #expect(rows.count == 4)
        for row in rows {
            #expect(row.status == Self.gated, "\(row.id) is \(row.status)")
            #expect(!row.needsRedownload)
        }
    }

    @Test(arguments: [SystemCapability.supported, .needsNativeRelaunch])
    func appleSiliconRowsAreUnchanged(capability: SystemCapability) {
        for row in Self.rows(capability) {
            #expect(row.status != Self.gated, "\(row.id) is gated on Apple Silicon")
        }
    }

    /// A broken or missing model is offered again on Apple Silicon only.
    @Test func aRowThatWantedADownloadIsGatedOnIntel() {
        #expect(AppleSiliconSpeechEngine.rowStatus(.downloadable(progress: nil), capability: .unsupported) == Self.gated)
        #expect(AppleSiliconSpeechEngine.rowStatus(.enabled, capability: .unsupported) == Self.gated)
        #expect(AppleSiliconSpeechEngine.rowStatus(.downloadable(progress: 0.4), capability: .supported)
            == .downloadable(progress: 0.4))
    }

    @Test func modePickerExcludesDownloadedAppleSiliconEnginesOnlyOnIntel() {
        let other = ["base", Qwen3AsrModelManager.Constants.modelId, CohereTranscribeModels.nanoModelId]
        let downloaded = other + [ParakeetModelManager.Constants.v2ModelId, ParakeetModelManager.Constants.v3ModelId,
                                  NemotronModelManager.Constants.latinModelId, NemotronModelManager.Constants.multilingualModelId]
        let intel = downloaded.filter { ModeEditorDefaults.canSelectLocalModel($0, capability: .unsupported) }
        #expect(intel == other)
        for capability in [SystemCapability.supported, .needsNativeRelaunch] {
            #expect(downloaded.allSatisfy { ModeEditorDefaults.canSelectLocalModel($0, capability: capability) })
        }
        let stored = ParakeetModelManager.Constants.v3ModelId
        let edit = ModeEditorDefaults.editModelSelection(storedModel: stored, availableModelIds: intel)
        #expect(edit.model == stored)
        #expect(edit.missingLocalModelId == stored)
        #expect(!ModeEditorDefaults.canSelectLocalModel(edit.model, capability: .unsupported))
    }

    @Test(arguments: [LibraryProviderKey.parakeet, .nemotron])
    func installedIntelRowExplainsTheGateAndStillAllowsRemoval(provider: LibraryProviderKey) {
        let model = LibraryModel(
            id: "installed", displayName: "Installed", providerKey: provider, kind: .voice,
            location: .offline(sizeDescription: "1 GB", installed: true, downloadProgress: nil),
            speed: 5, accuracy: 3, tag: nil,
            status: AppleSiliconSpeechEngine.rowStatus(.enabled, capability: .unsupported),
            supportsCustomVocabulary: false, availableViaHyperWhisperCloud: false
        )
        let row = ModelRow(model: model, onLockTap: {}, onCloudTap: {})
        #expect(row.installedSpeechError == "modelLibrary.local.requiresAppleSilicon".localized)
        #expect(model.allowsOfflineRemoval)
        #expect(!model.needsRedownload)
    }

    @Test func onboardingOffersIntelOnlyWhisper() {
        let whisper = WhisperModelManager()
        let parakeet = ParakeetModelManager()
        let intel = OnboardingModelSelection.curated(whisper: whisper, parakeet: parakeet, capability: .unsupported)
        #expect(intel.map(\.id) == ["base", "large-v3_turbo"])
        let arm = OnboardingModelSelection.curated(whisper: whisper, parakeet: parakeet, capability: .supported)
        #expect(arm.count == 4)
        #expect(arm.first?.isRecommended == true)
    }

    /// Preparing or using Nemotron on Intel fails with the reason, before the
    /// disk is read, and does not mark the files broken.
    @Test func nemotronOnIntelThrowsTheReasonWithoutFlaggingTheModel() async {
        let manager = NemotronModelManager()
        let provider = NemotronProvider(capability: .unsupported)
        provider.modelManager = manager
        let id = NemotronModelManager.Constants.latinModelId

        await Self.expectUnsupported(provider: "Nemotron") {
            try await provider.prepareIfNeeded(language: nil, modelId: id)
        }
        #expect(!manager.isVariantBroken(id))
    }

    @Test func parakeetOnIntelThrowsTheReasonWithoutFlaggingTheModel() async {
        let manager = ParakeetModelManager()
        let provider = ParakeetProvider(capability: .unsupported)
        provider.modelManager = manager
        let id = ParakeetModelManager.Constants.v3ModelId

        await Self.expectUnsupported(provider: "Parakeet") {
            try await provider.prepareIfNeeded(language: nil, modelId: id)
        }
        // No mode means Parakeet V3; the check comes before the file is opened.
        await Self.expectUnsupported(provider: "Parakeet") {
            _ = try await provider.transcribe(
                audioURL: URL(fileURLWithPath: "/nonexistent.wav"), language: nil, mode: nil, vocabulary: [])
        }
        #expect(!manager.isModelBroken(id))
    }

    /// The pipeline sends no event for it; every other failure still counts.
    @Test func onlyThisReasonIsTreatedAsExpected() throws {
        #expect(!AppleSiliconSpeechEngine.isUnsupported(
            TranscriptionError.providerNotAvailable(provider: "Nemotron", reason: "Failed to load Nemotron runtime")))
        #expect(!AppleSiliconSpeechEngine.isUnsupported(CancellationError()))
        let decision = try ProductionSource.slice(
            of: "app/macos/hyperwhisper/Managers/Transcription/Pipeline/TranscriptionPipeline+ErrorClassification.swift",
            from: "func shouldCaptureTranscriptionErrorInSentry(",
            to: "private static func isParakeetFailureReportedAtSource("
        )
        #expect(decision.contains("AppleSiliconSpeechEngine.isUnsupported(transcriptionError)"))
    }

    private static func expectUnsupported(provider: String, _ run: () async throws -> Void) async {
        do {
            try await run()
            Issue.record("\(provider) did not refuse to run on Intel")
        } catch {
            guard case .providerNotAvailable(let given, _)? = error as? TranscriptionError else {
                Issue.record("unexpected error \(error)")
                return
            }
            #expect(given == provider)
            #expect(AppleSiliconSpeechEngine.isUnsupported(error))
        }
    }
}
