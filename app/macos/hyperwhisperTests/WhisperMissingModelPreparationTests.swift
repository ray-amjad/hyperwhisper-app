//
//  WhisperMissingModelPreparationTests.swift
//  hyperwhisperTests
//
//  Pins issue #1985 — a mode whose on-device Whisper model is not on disk
//  failed preparation as a crash: `loadWhisperModel` let
//  `TranscriptionError.modelNotDownloaded` fall into its generic `catch`, so
//  the status bar showed "Failed to load tiny.en." and every preparation sent a
//  "Model switch failed" Sentry event (HYPERWHISPER-110). The Parakeet path
//  maps the same error to `.unavailable(name:)`, which `ModelStatusBar` draws
//  with a Download button into Model Library.
//
//  The race test switches mode during preload. The source checks below also
//  pin the logging and reporting decisions for a current preparation.
//

import CoreData
import Foundation
import Testing
@testable import HyperWhisper

struct WhisperMissingModelPreparationTests {
    private final class SwitchingProvider: LibWhisperProvider {
        var switchMode: @MainActor () async throws -> Void = {}

        override func preloadExclusively(_ model: WhisperModel, language: String?, preferEnglishOptimized: Bool) async throws {
            try await switchMode()
        }
    }

    @MainActor
    @Test func aLateWhisperResultCannotReplaceTheNewerCloudSelection() async {
        let persistence = PersistenceController(inMemory: true)
        let mode = Mode(context: persistence.container.viewContext)
        mode.model = "base"
        let manager = TranscriptionModelManager()
        let provider = SwitchingProvider(modelManager: WhisperModelManager())
        manager.setDependencies(
            localProvider: provider, parakeetModelManager: nil, parakeetProvider: nil,
            qwen3AsrModelManager: nil, qwen3AsrProvider: nil,
            nemotronModelManager: nil, nemotronProvider: nil,
            speechAnalyzerProvider: nil, appState: nil
        )
        let failures: [TranscriptionError?] = [nil, .modelNotDownloaded(), .invalidAudioFormat]
        for failure in failures {
            var switched = false
            var staleCallbacks = 0
            manager.onStateChange = { _ in if switched { staleCallbacks += 1 } }
            provider.switchMode = {
                await manager.prepareModel(for: nil, currentState: .idle, cancelTranscription: {})
                switched = true
                if let failure { throw failure }
            }
            await manager.prepareModel(for: mode, currentState: .idle, cancelTranscription: {})
            #expect(switched)
            #expect(manager.modelReadyState == .ready(name: "Cloud"))
            #expect(staleCallbacks == 0)
        }
    }

    @MainActor
    @Test func refusedPreparationLeavesTheCurrentLoadInCharge() async {
        let persistence = PersistenceController(inMemory: true)
        let mode = Mode(context: persistence.container.viewContext)
        mode.model = "base"
        let manager = TranscriptionModelManager()
        let provider = SwitchingProvider(modelManager: WhisperModelManager())
        manager.setDependencies(
            localProvider: provider, parakeetModelManager: nil, parakeetProvider: nil,
            qwen3AsrModelManager: nil, qwen3AsrProvider: nil,
            nemotronModelManager: nil, nemotronProvider: nil,
            speechAnalyzerProvider: nil, appState: nil
        )
        var attempted = false
        provider.switchMode = {
            attempted = true
            await manager.prepareModel(for: nil, currentState: .transcribing(provider: "local", progress: 0)) {
                Issue.record("Refused preparation cancelled transcription")
            }
        }
        await manager.prepareModel(for: mode, currentState: .idle, cancelTranscription: {})
        withExtendedLifetime(provider) {}
        #expect(attempted)
        guard case .ready = manager.modelReadyState else {
            Issue.record("The original load could not publish readiness")
            return
        }
    }

    private static let file =
        "app/macos/hyperwhisper/Managers/Transcription/Coordinators/TranscriptionModelManager.swift"

    private static func loadWhisperModelBody() throws -> String {
        try ProductionSource.slice(
            of: file,
            from: "private func loadWhisperModel(_ target: WhisperModel, mode: Mode?, generation: UInt) async {",
            to: "private func extractLanguage(from mode: Mode?) -> String? {"
        )
    }

    @Test func missingWhisperModelShowsTheDownloadPromptAndSendsNoEvent() throws {
        let body = try Self.loadWhisperModelBody()
        let start = try #require(body.range(of: "} catch TranscriptionError.modelNotDownloaded {"))
        let rest = body[start.upperBound...]
        let end = try #require(rest.range(of: "} catch {"))
        let arm = rest[..<end.lowerBound]
        #expect(body.contains("catch TranscriptionError.modelNotDownloaded"))
        #expect(arm.contains("modelReadyState = .unavailable(name: target.name)"))
        #expect(!arm.contains("SentryService"))
        #expect(!arm.contains(".error("))
        #expect(!arm.contains("modelReadyState = .none"))
    }

    @Test func theMissingModelArmComesBeforeTheGenericCatch() throws {
        let body = try Self.loadWhisperModelBody()
        let specific = try #require(body.range(of: "catch TranscriptionError.modelNotDownloaded"))
        let generic = try #require(body.range(of: "} catch {"))
        #expect(specific.lowerBound < generic.lowerBound)
    }

    @Test func aRealLoadFailureStillReportsModelSwitchFailed() throws {
        let body = try Self.loadWhisperModelBody()
        let generic = try #require(body.range(of: "} catch {"))
        let rest = body[generic.upperBound...]
        #expect(rest.contains("modelReadyState = .none"))
        #expect(rest.contains("SentryService.capture(error: error, message: \"Model switch failed\""))
    }
}
