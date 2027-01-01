//
//  PendingRetryHandledInHistoryTests.swift
//  hyperwhisperTests
//
//  Issue #1923: a recording whose file could not be read shows a "Ready to
//  retry" pill. Retrying or deleting its row in History left the pill on
//  screen, for a row that was already handled or gone.
//

import CoreData
import Foundation
import Testing
@testable import HyperWhisper

@MainActor
@Suite("History handles the pending file's row (#1923)", .serialized)
struct PendingRetryHandledInHistoryTests {

    private let persistence = PersistenceController(inMemory: true)

    private func makeFailedRow(mode modeName: String? = nil) throws -> (row: Transcript, audio: URL) {
        let audio = FileManager.default.temporaryDirectory.appendingPathComponent("1923-\(UUID().uuidString).wav")
        try Data(repeating: 0, count: 64).write(to: audio)
        let row = persistence.createProcessingTranscript(duration: 1, mode: modeName, audioFilePath: audio.path)
        row.setValue("failed", forKey: "status")
        if let modeName {
            let mode = Mode(context: persistence.container.viewContext)
            mode.id = UUID()
            mode.name = modeName
            mode.model = "nemotron-asr-3.5-latin"
            mode.createdDate = Date()
            mode.modifiedDate = Date()
            row.modeRelationship = mode
        }
        persistence.save()
        return (row, audio)
    }

    /// The state a stop leaves when it could not read its file.
    private func makeAppState(pending audio: URL) -> AppState {
        let appState = AppState()
        appState.pendingRetryAudioPath = audio.path
        appState.showRecordingDialog = true
        return appState
    }

    private func expectPillGone(_ appState: AppState) {
        #expect(appState.pendingRetryAudioPath == nil)
        #expect(!appState.showRecordingDialog)
    }

    private func expectPillKept(_ appState: AppState, _ audio: URL) {
        #expect(appState.pendingRetryAudioPath == audio.path)
        #expect(appState.showRecordingDialog)
    }

    @Test func deletingTheRowClearsThePill() throws {
        let (row, audio) = try makeFailedRow()
        let appState = makeAppState(pending: audio)
        persistence.deleteTranscript(row)
        expectPillGone(appState)
    }

    @Test func deletingTheRowInASelectionClearsThePill() throws {
        let (row, audio) = try makeFailedRow()
        let (other, _) = try makeFailedRow()
        let appState = makeAppState(pending: audio)
        persistence.deleteTranscripts([row, other])
        expectPillGone(appState)
    }

    @Test func retryingTheRowClearsThePill() async throws {
        let (row, audio) = try makeFailedRow(mode: "W1923")
        defer { try? FileManager.default.removeItem(at: audio) }
        let appState = makeAppState(pending: audio)
        let controller = TranscriptionRetryController(transcriptionPipeline: nil, persistence: persistence)
        _ = try? await controller.retryTranscription(for: row)
        expectPillGone(appState)
    }

    /// A Retry that is refused does nothing with the row, so the pill stays.
    @Test func aRefusedRetryKeepsThePill() async throws {
        let (row, audio) = try makeFailedRow()
        defer { try? FileManager.default.removeItem(at: audio) }
        let appState = makeAppState(pending: audio)
        let controller = TranscriptionRetryController(transcriptionPipeline: nil, persistence: persistence)
        await #expect(throws: TranscriptionRetryError.originalModeDeleted) {
            _ = try await controller.retryTranscription(for: row)
        }
        expectPillKept(appState, audio)
    }

    @Test func anotherRowLeavesThePillAlone() throws {
        let (_, audio) = try makeFailedRow()
        defer { try? FileManager.default.removeItem(at: audio) }
        let (other, _) = try makeFailedRow()
        let appState = makeAppState(pending: audio)
        persistence.deleteTranscript(other)
        expectPillKept(appState, audio)
    }

    @Test func anUnrelatedTranscriptionKeepsItsDialog() throws {
        let (row, audio) = try makeFailedRow()
        let appState = makeAppState(pending: audio)
        appState.recordingState = .transcribing
        persistence.deleteTranscript(row)
        expectPillKept(appState, audio)
    }

    @Test func deletingAfterModeLookupSuppressesTheRunningRetrySave() async throws {
        let (row, audio) = try makeFailedRow(mode: "W1923")
        let mode = try #require(row.modeRelationship)
        let state = makeAppState(pending: audio)
        let id = row.objectID
        state.pendingRetryFailedRowWrite = Task { id }
        let flow = RecordingFlowRig.flow(appState: state)
        let pipeline = TranscriptionPipeline()
        defer { withExtendedLifetime(pipeline) {} }
        flow.configure(transcriptionPipeline: pipeline, settingsManager: nil, appState: state,
                       licenseManager: nil, providerHealthManager: nil)
        pipeline.providerCoordinator.selectionOverrideForTesting = { _ in
            #expect(state.recordingState == .transcribing)
            self.persistence.deleteTranscript(row)
            throw TranscriptionError.noSpeechDetected()
        }
        let identity = PendingRetryIdentity(sessionGeneration: state.beginTranscriptionSession())
        flow.activePendingRetry = identity
        state.pendingRetriesRunning = 1
        await flow.retryAfterModeLookup(mode, audioURL: audio, identity: identity, persistence: persistence)
        state.pendingRetriesRunning = 0
        #expect(state.recordingState == .idle)
        expectPillGone(state)
        #expect(persistence.fetchAllTranscripts().isEmpty)
        #expect(state.lastTranscription.isEmpty)
    }

    /// The click starts the pill's Retry; its mode lookup is still to come.
    @Test(arguments: [true, false])
    func aPillRetryOwnsItsFileFromTheClick(handledInHistory: Bool) async throws {
        let (_, audio) = try makeFailedRow()
        defer { try? FileManager.default.removeItem(at: audio) }
        let appState = makeAppState(pending: audio)
        let flow = RecordingFlowRig.flow(appState: appState)
        flow.retryPendingFile(with: PendingRetryModeChoice(id: UUID().uuidString, name: "W1923"), persistence: persistence)
        #expect(appState.recordingState == .idle)
        if handledInHistory {
            PersistenceController.announceHandledInHistory(audioPaths: [audio.path])
        }
        expectPillKept(appState, audio)

        // The audio still exists. No second notification will arrive.
        await flow.toggleTask?.value
        #expect(appState.pendingRetriesRunning == 0)
        #expect(flow.activePendingRetry == nil)
        #expect(appState.pendingRetryNeedsModePick == !handledInHistory)
        if handledInHistory {
            expectPillGone(appState)
        } else {
            expectPillKept(appState, audio)
        }
    }

    @Test func aRowDeletedDuringThePillRetrysLookupLeavesNoPicker() async throws {
        let (row, audio) = try makeFailedRow()
        let appState = makeAppState(pending: audio)
        let flow = RecordingFlowRig.flow(appState: appState)
        flow.retryPendingFile(with: PendingRetryModeChoice(id: UUID().uuidString, name: "W1923"), persistence: persistence)
        #expect(appState.pendingRetriesRunning == 1)
        // The lookup can finish on either side of the delete. Neither order
        // should leave a picker for the deleted recording.
        await Task.yield()
        persistence.deleteTranscript(row)
        #expect(!FileManager.default.fileExists(atPath: audio.path))
        await flow.toggleTask?.value
        #expect(!appState.pendingRetryNeedsModePick)
        #expect(appState.pendingRetryAudioPath == nil)
    }

    @Test func deletingAudioDuringLookupWithALiveModeDoesNotRecreateTheRow() async throws {
        let (row, audio) = try makeFailedRow(mode: "W1923")
        let mode = try #require(row.modeRelationship)
        let appState = makeAppState(pending: audio)
        let flow = RecordingFlowRig.flow(appState: appState)
        let identity = PendingRetryIdentity(sessionGeneration: appState.beginTranscriptionSession())
        flow.activePendingRetry = identity
        appState.pendingRetriesRunning = 1

        // Resume at the lookup boundary so deletion always precedes the result.
        persistence.deleteTranscript(row)
        try #require(!FileManager.default.fileExists(atPath: audio.path))
        expectPillKept(appState, audio)
        await flow.retryAfterModeLookup(mode, audioURL: audio, identity: identity, persistence: persistence)

        // The rig has no pipeline. Reaching transcription would save a failure.
        #expect(persistence.fetchAllTranscripts().isEmpty)
        #expect(appState.lastTranscription.isEmpty)
        expectPillGone(appState)
    }

    /// "Retry with..." needs a live pipeline and a file-job answer, so its call
    /// is read from source.
    @Test func retryWithClearsThePillOfTheRowItStartedFrom() throws {
        let body = try ProductionSource.slice(
            of: "app/macos/hyperwhisper/Managers/Transcription/Support/TranscriptActionHandler.swift",
            from: "func retryTranscription(_ transcript: Transcript, with mode: Mode)",
            to: "static func markRetryWithFailed("
        )
        #expect(body.contains("announceHandledInHistory(audioPaths: [originalAudioPath])"))
    }
}
