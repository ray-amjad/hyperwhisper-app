//
//  EmptyTranscriptDeliveryTests.swift
//  hyperwhisperTests
//
//  Issue #3152: an empty transcript that could not be pasted reopened the
//  recording dialog, which showed a red stop button with nothing recording.
//

import Foundation
import Testing
@testable import HyperWhisper

@MainActor
struct EmptyTranscriptDeliveryTests {

    /// With no settings the paste is off, so the text goes the "not pasted"
    /// way without the test pasting into anything.
    ///
    /// The app hosting the tests shows onboarding on a Mac it never ran on (CI),
    /// and onboarding withholds every delivery, so the gate is opened here.
    private func deliver(_ text: String) -> AppState {
        let wasSuppressed = TextDeliveryGate.isSuppressed
        TextDeliveryGate.setSuppressed(false)
        defer { TextDeliveryGate.setSuppressed(wasSuppressed) }
        let appState = AppState()
        appState.showRecordingDialog = true
        appState.lastTranscription = text
        RecordingFlowRig.flow(appState: appState).deliverBatchTranscript(
            TranscriptionResult(
                text: text, rawText: "spoken words", timestamp: Date(), duration: 0, mode: nil,
                provider: "local", wasPostProcessed: false, postProcessingProvider: nil
            ),
            transcriptionMode: nil,
            sessionStartedSuppressed: false,
            trigger: .shortcut,
            pasteStart: Date()
        )
        return appState
    }

    @Test(arguments: ["", " \n"])
    func anEmptyTranscriptClosesTheDialog(text: String) {
        let appState = deliver(text)
        #expect(!appState.showRecordingDialog)
        #expect(!appState.transcriptionPasteFailed)
        #expect(appState.transcriptForManualCopy == nil)
    }

    /// Control: text that was not pasted keeps the dialog open to copy it.
    @Test func textThatWasNotPastedKeepsTheDialogOpen() {
        let appState = deliver("hello")
        #expect(appState.showRecordingDialog)
        #expect(appState.transcriptionPasteFailed)
        #expect(appState.transcriptForManualCopy == "hello")

        appState.recordingState = .recording
        #expect(appState.transcriptForManualCopy == nil)
    }
}
