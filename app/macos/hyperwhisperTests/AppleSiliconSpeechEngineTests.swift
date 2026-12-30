//
//  AppleSiliconSpeechEngineTests.swift
//  hyperwhisperTests
//
//  Issue #3140: an Intel Mac was offered Parakeet and Nemotron downloads that
//  FluidAudio refuses to load there, and then a Re-download that could not help.
//

import CoreData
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
        await Self.expectUnsupported(provider: "Nemotron") {
            _ = try await provider.sharedModels(for: .latin)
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

    @Test func intelModesExplainTheHardwareRequirementEvenWithoutWeights() async {
        let persistence = PersistenceController(inMemory: true)
        let mode = Mode(context: persistence.container.viewContext)
        let parakeetModels = ParakeetModelManager()
        let nemotronModels = NemotronModelManager()
        let parakeet = ParakeetProvider(capability: .unsupported)
        let coordinator = TranscriptionModelManager(parakeetIsInstalled: { _, _ in false })
        coordinator.setDependencies(
            localProvider: nil, parakeetModelManager: parakeetModels, parakeetProvider: parakeet,
            qwen3AsrModelManager: nil, qwen3AsrProvider: nil,
            nemotronModelManager: nemotronModels, nemotronProvider: NemotronProvider(capability: .unsupported),
            speechAnalyzerProvider: nil, appState: nil
        )
        defer { withExtendedLifetime((parakeet, parakeetModels, nemotronModels)) {} }

        let reason = "modelLibrary.local.requiresAppleSilicon".localized
        for id in [ParakeetModelManager.Constants.v3ModelId, NemotronModelManager.Constants.latinModelId] {
            #expect(AppleSiliconSpeechEngine.modeNotice(for: id, capability: .unsupported) == reason)
            #expect(AppleSiliconSpeechEngine.modeNotice(for: id, capability: .supported) == nil)
            mode.model = id
            var message: String?
            coordinator.onStateChange = { if case .error(let text) = $0 { message = text } }
            await coordinator.prepareModel(for: mode, currentState: .idle, cancelTranscription: {})
            #expect(message?.contains(reason) == true)
            #expect(coordinator.modelReadyState == .none)
        }
        #expect(AppleSiliconSpeechEngine.modeNotice(for: "base", capability: .unsupported) == nil)
    }

    /// The pipeline sends no event for it; every other failure still counts.
    @Test func onlyThisReasonIsTreatedAsExpected() throws {
        #expect(!AppleSiliconSpeechEngine.isUnsupported(
            TranscriptionError.providerNotAvailable(provider: "Nemotron", reason: "Failed to load Nemotron runtime")))
        #expect(!AppleSiliconSpeechEngine.isUnsupported(
            TranscriptionError.providerNotAvailable(provider: "Other", reason: "modelLibrary.local.requiresAppleSilicon".localized)))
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
            guard case .providerNotAvailable(let given, let reason)? = error as? TranscriptionError else {
                Issue.record("unexpected error \(error)")
                return
            }
            #expect(given == provider)
            #expect(reason == "modelLibrary.local.requiresAppleSilicon".localized)
            #expect(AppleSiliconSpeechEngine.isUnsupported(error))
        }
    }
}
