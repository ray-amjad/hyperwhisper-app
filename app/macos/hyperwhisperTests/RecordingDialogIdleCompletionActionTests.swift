//
//  RecordingDialogIdleCompletionActionTests.swift
//  hyperwhisperTests
//

import Foundation
import Testing
@testable import HyperWhisper

struct RecordingDialogIdleCompletionActionTests {
    @Test func closesWhenIdleCompletesWithEmptyTranscriptionWhileLoading() {
        let action = RecordingDialogIdleCompletionAction.resolve(
            wasLoadingOrPostProcessing: true,
            lastTranscription: "",
            isError: false
        )

        #expect(action == .close)
    }

    @Test func ignoresIdleWhenDialogWasNotWaitingForTranscription() {
        let action = RecordingDialogIdleCompletionAction.resolve(
            wasLoadingOrPostProcessing: false,
            lastTranscription: "",
            isError: false
        )

        #expect(action == .none)
    }

    @Test func noSpeechWithoutALoadingFrameShowsTheErrorButLeavesPendingRetriesAlone() {
        let message = "Error: no speech detected"
        #expect(RecordingDialogIdleCompletionAction.resolve(
            wasLoadingOrPostProcessing: false, lastTranscription: message, isError: true
        ) == .showError(message))
        #expect(RecordingDialogIdleCompletionAction.resolve(
            wasLoadingOrPostProcessing: false, lastTranscription: "Error: unreadable",
            isError: true, hasPendingRetry: true
        ) == .none)
    }

    @Test func showsTranscriptWhenIdleCompletesWithText() {
        let action = RecordingDialogIdleCompletionAction.resolve(
            wasLoadingOrPostProcessing: true,
            lastTranscription: "hello",
            isError: false
        )

        #expect(action == .showTranscription("hello"))
    }

    @Test func showsErrorWhenIdleCompletesWithErrorText() {
        let action = RecordingDialogIdleCompletionAction.resolve(
            wasLoadingOrPostProcessing: true,
            lastTranscription: "Error: transcription failed",
            isError: true
        )

        #expect(action == .showError("Error: transcription failed"))
    }

    /// #3016: the user said "Error: …" and the transcription succeeded.
    @Test func showsATranscriptThatStartsWithErrorAsATranscript() {
        let action = RecordingDialogIdleCompletionAction.resolve(
            wasLoadingOrPostProcessing: true,
            lastTranscription: "Error: the build failed on line ten",
            isError: false
        )

        #expect(action == .showTranscription("Error: the build failed on line ten"))
    }

    /// A failure's flag never outlives its text.
    @MainActor
    @Test func aNewTextIsNotAnErrorUntilItIsMarked() {
        let appState = AppState()
        appState.lastTranscription = "Error: no speech detected"
        appState.lastTranscriptionIsError = true

        appState.lastTranscription = "Error: the build failed on line ten"

        #expect(!appState.lastTranscriptionIsError)
    }

    /// Every "Error: …" write is marked, or the dialog shows it as a transcript.
    @Test func everyFailureTextIsMarked() throws {
        let flows = ProductionSource.url("app/macos/hyperwhisper/Managers/AudioRecording/RecordingFlow")
        var writes = 0
        for file in try ProductionSource.swiftFiles(under: flows) {
            let lines = try ProductionSource.text(of: file).components(separatedBy: "\n")
            for (index, line) in lines.enumerated() where line.contains("lastTranscription = \"Error: ") {
                writes += 1
                #expect(lines[index + 1].contains("lastTranscriptionIsError = true"), "\(file.lastPathComponent):\(index + 1)")
            }
        }
        #expect(writes == 4)
    }
}
