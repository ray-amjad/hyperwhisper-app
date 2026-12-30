//
//  RetryWithFailedRowTests.swift
//  hyperwhisperTests
//
//  A "Retry with" that fails must replace its row's "Processing
//  transcription..." placeholder (#1457), the way a failed file import does
//  (#1392), not only set the status and reason.
//

import CoreData
import Foundation
import Testing
@testable import HyperWhisper

@MainActor
@Suite("Retry with resolves its failed History row text")
struct RetryWithFailedRowTests {

    private func reload(_ id: NSManagedObjectID, in persistence: PersistenceController) throws -> Transcript {
        let context = persistence.container.viewContext
        context.refreshAllObjects()
        return try #require(try context.existingObject(with: id) as? Transcript)
    }

    @Test func failedRetryReplacesProcessingText() async throws {
        struct ConversionFailed: LocalizedError {
            var errorDescription: String? { "Nemotron is not available: Audio conversion failed" }
        }
        let persistence = PersistenceController(inMemory: true)
        let row = persistence.createProcessingTranscript(duration: 3, mode: "LocNemo", audioFilePath: "/test/retry.mp3")
        let placeholder = row.text

        await TranscriptActionHandler.markRetryWithFailed(row.objectID, after: ConversionFailed(), persistence: persistence)

        let saved = try reload(row.objectID, in: persistence)
        #expect(saved.value(forKey: "status") as? String == "failed")
        #expect(saved.value(forKey: "failedReason") as? String == "Nemotron is not available: Audio conversion failed")
        #expect(saved.text == "Transcription failed: Nemotron is not available: Audio conversion failed")
        #expect(saved.text != placeholder)
        #expect(saved.audioFilePath == "/test/retry.mp3")
    }

    @Test func cancelledRetryReadsCancelled() async throws {
        let persistence = PersistenceController(inMemory: true)
        let row = persistence.createProcessingTranscript(duration: 3, mode: "LocQwen", audioFilePath: "/test/retry2.mp3")

        await TranscriptActionHandler.markRetryWithFailed(row.objectID, after: CancellationError(), persistence: persistence)

        let saved = try reload(row.objectID, in: persistence)
        #expect(saved.value(forKey: "status") as? String == "failed")
        #expect(saved.value(forKey: "failedReason") as? String == "cancelled")
        #expect(saved.text == "Transcription cancelled")
    }

    // MARK: - A missing model names the mode and the engine (#2189)

    private static let whisper = WhisperModel.largeV2

    private func expectNamesModeModelAndEngine(_ row: Transcript) throws {
        let reason = try #require(row.value(forKey: "failedReason") as? String)
        #expect(reason == TranscriptionError.modelNotDownloaded(model: Self.whisper.name, mode: "W2189").localizedDescription)
        #expect(row.value(forKey: "transcriptionProvider") as? String == Self.whisper.name)
    }

    /// History's Retry, through the real pipeline, with a model that is not on disk.
    @Test(.enabled(if: !FileManager.default.fileExists(
        atPath: URL.applicationSupportDirectory.appending(path: "HyperWhisper/models/ggml-large-v2.bin").path
    )))
    func aPlainRetryNamesTheModeAndTheEngine() async throws {
        let audio = try ToneWAVFixture.write(prefix: "RetryWithFailedRowTests", sampleRate: 16000, frames: 16000)
        defer { try? FileManager.default.removeItem(at: audio) }
        let persistence = PersistenceController(inMemory: true)
        let mode = Mode(context: persistence.container.viewContext)
        mode.id = UUID()
        mode.name = "W2189"
        mode.model = Self.whisper.rawValue
        mode.createdDate = Date()
        mode.modifiedDate = Date()
        let row = persistence.createProcessingTranscript(duration: 1, mode: "W2189", audioFilePath: audio.path)
        row.modeRelationship = mode
        row.setValue("failed", forKey: "status")
        persistence.save()

        let pipeline = TranscriptionPipeline()
        pipeline.setModelManager(WhisperModelManager())
        let controller = TranscriptionRetryController(transcriptionPipeline: pipeline, persistence: persistence)
        await #expect(throws: TranscriptionError.self) {
            _ = try await controller.retryTranscription(for: row)
        }

        #expect(row.value(forKey: "status") as? String == "failed")
        try expectNamesModeModelAndEngine(row)
    }

    @Test func aRetryWithNamesTheModeAndTheEngine() async throws {
        let persistence = PersistenceController(inMemory: true)
        let row = persistence.createProcessingTranscript(duration: 1, mode: "W2189", audioFilePath: "/test/2189.wav")

        await TranscriptActionHandler.markRetryWithFailed(
            row.objectID,
            after: TranscriptionError.modelNotDownloaded(model: Self.whisper.name),
            modeName: "W2189",
            modelId: Self.whisper.rawValue,
            persistence: persistence
        )

        try expectNamesModeModelAndEngine(try reload(row.objectID, in: persistence))
    }

    /// The alert names the mode; the log line must not, a mode name is user text.
    @Test func theRetryHandlerNamesTheModeInTheAlertOnly() throws {
        let body = try ProductionSource.slice(
            of: "app/macos/hyperwhisper/Managers/Transcription/Support/TranscriptActionHandler.swift",
            from: "func retryTranscriptionOutcome(",
            to: "func retryTranscription(_ transcript: Transcript, with mode: Mode)"
        )
        #expect(body.contains("TranscriptionError.attachingMode("))
        #expect(!body.contains("\\(errorMessage, privacy: .public)"))
    }

    @Test func retryWithPassesItsModeToTheFailedRow() throws {
        let body = try ProductionSource.slice(
            of: "app/macos/hyperwhisper/Managers/Transcription/Support/TranscriptActionHandler.swift",
            from: "Retry with new mode failed",
            to: "static func markRetryWithFailed("
        )
        #expect(body.contains("modeName: modeName"))
        #expect(body.contains("modelId: modelId"))
    }
}
