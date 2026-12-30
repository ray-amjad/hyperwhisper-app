//
//  PendingRetryHandledInHistoryTests.swift
//  hyperwhisperTests
//
//  Issue #1923: a recording whose file could not be read shows a "Ready to
//  retry" pill. Retrying or deleting its row in History left the pill on
//  screen, for a row that was already handled or gone.
//

import Combine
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

    /// A busy dialog alone does not mean the pill owns the current session.
    @Test func deletionLeavesANewerTranscriptionAlone() async throws {
        let (row, audio) = try makeFailedRow()
        let appState = makeAppState(pending: audio)
        let flow = RecordingFlowRig.flow(appState: appState)
        flow.retryPendingFile(persistence: persistence)
        let retry = try #require(flow.toggleTask)
        appState.beginTranscriptionSession()
        appState.recordingState = .transcribing
        persistence.deleteTranscript(row)
        #expect(!retry.isCancelled)
        await retry.value
        #expect(appState.recordingState == .transcribing)
        expectPillKept(appState, audio)
    }

    /// The click starts the pill's Retry; its mode lookup is still to come.
    @Test func aPillRetryOwnsItsFileFromTheClick() async throws {
        let (row, audio) = try makeFailedRow()
        let appState = makeAppState(pending: audio)
        let flow = RecordingFlowRig.flow(appState: appState)
        flow.retryPendingFile(with: PendingRetryModeChoice(id: UUID().uuidString, name: "W1923"),
                              persistence: persistence)
        #expect(appState.recordingState == .idle)
        PersistenceController.announceHandledInHistory(audioPaths: [audio.path])
        expectPillKept(appState, audio)

        // The retry ends at the mode picker and the pill is free again.
        await flow.toggleTask?.value
        #expect(appState.pendingRetryNeedsModePick)
        #expect(flow.activePendingRetry == nil)
        #expect(appState.pendingRetriesRunning == 0)
        persistence.deleteTranscript(row)
        expectPillGone(appState)
    }

    @Test(arguments: [false, true])
    func deletionCancelsTheRetryBeforeRemovingAudio(validMode: Bool) async throws {
        let (row, audio) = try makeFailedRow(mode: validMode ? "W1923" : nil)
        let appState = makeAppState(pending: audio)
        let flow = RecordingFlowRig.flow(appState: appState)
        let modeID = validMode ? try #require(row.modeRelationship?.id) : UUID()
        flow.setActiveSessionMode(id: modeID.uuidString, name: "W1923")
        // Even a fast valid lookup must wait here before it can start a request.
        let release = ResidencyGate()
        defer { release.open() }
        appState.pendingRetryFailedRowWrite = Task {
            await release.wait()
            return nil
        }
        flow.retryPendingFile(persistence: persistence)
        let retry = try #require(flow.toggleTask)
        if validMode { await Task.yield() }
        #expect(appState.pendingRetriesRunning == 1)
        let observation = appState.$pendingRetryAudioPath.dropFirst().sink { path in
            #expect(path == nil)
            #expect(retry.isCancelled)
            #expect(FileManager.default.fileExists(atPath: audio.path))
        }
        defer { observation.cancel() }
        if validMode {
            persistence.deleteTranscript(row)
        } else {
            persistence.deleteTranscripts([row])
        }
        expectPillGone(appState)
        #expect(retry.isCancelled)
        #expect(flow.activePendingRetry == nil)
        #expect(appState.pendingRetryFailedRowWrite == nil)
        #expect(!FileManager.default.fileExists(atPath: audio.path))
        release.open()
        await retry.value
        #expect(appState.pendingRetriesRunning == 0)
        #expect(!appState.pendingRetryNeedsModePick)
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
