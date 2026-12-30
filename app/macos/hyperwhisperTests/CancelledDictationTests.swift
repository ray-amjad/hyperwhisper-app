//
//  CancelledDictationTests.swift
//  hyperwhisperTests
//
//  Issue #3115: a dictation cancelled during AI post-processing was still
//  pasted, as the raw transcript, and saved as a completed History row.
//
//  The post-processing `catch` blocks return the raw text on any error
//  (`HyperWhisperCloudPostProcessingErrorTests` covers that layer). These cover
//  the layers above it: the pipeline must not hand back text for a cancelled
//  run, and the stop flow must look for a cancel right before it pastes.
//

import Foundation
import Testing
@testable import HyperWhisper

@MainActor
@Suite("A cancelled dictation is never pasted (#3115)", .timeLimit(.minutes(1)))
struct CancelledDictationTests {

    /// Post-processing cannot be stubbed inside the pipeline, so an engine that
    /// ignores the cancel stands in for the step that returns text anyway.
    @Test func thePipelineThrowsWhenACancelledRunStillReturnsText() async throws {
        let engine = HeldTranscriptionProvider(supportsConcurrentPasses: true)
        let pipeline = TranscriptionPipeline()
        pipeline.providerCoordinator.engineOverrideForTesting = engine
        pipeline.providerCoordinator.selectionOverrideForTesting = { _ in engine }
        let audio = try ToneWAVFixture.write(named: "cancelled.wav", inFolderPrefixed: "hw-3115", seconds: 1.5)
        let name = audio.lastPathComponent
        engine.ignoreCancel(name)

        let run = Task { @MainActor in
            try await pipeline.transcribeWithDetails(audioURL: audio, mode: nil, recordingSession: nil).text
        }
        while !engine.started.contains(name) { try await Task.sleep(nanoseconds: 10_000_000) }
        pipeline.cancelTranscription(.dictation)
        engine.release(name)

        await #expect(throws: CancellationError.self) { try await run.value }
    }

    /// A cancel during post-processing left that state behind until the next
    /// dictation, because only `.transcribing` was reset.
    @Test func aCancelResetsThePostProcessingState() {
        let pipeline = TranscriptionPipeline()
        pipeline.setJobState(.postProcessing, for: .dictation)
        pipeline.cancelTranscription(.dictation)
        #expect(pipeline.state_isReadyForTranscription())
    }

    @Test(arguments: [RecordingState.transcribing, .postProcessing, .recording])
    func theCancelShortcutDuringAStopIsSeenByTheStopFlow(state: RecordingState) throws {
        let appState = AppState()
        let flow = RecordingFlowRig.flow(appState: appState)
        flow.stopState = .inProgress  // `.recording`: the audio is still being finalized
        appState.recordingState = state
        appState.showRecordingDialog = true
        try flow.stopState.checkCancellation()

        flow.handleCancelShortcut()

        #expect(throws: CancellationError.self) { try flow.stopState.checkCancellation() }
        #expect(appState.recordingState == .idle)
        #expect(!appState.showRecordingDialog)
    }

    @Test func cancellingOutsideAStopDoesNotBlockTheNextToggle() {
        let appState = AppState()
        let flow = RecordingFlowRig.flow(appState: appState)
        appState.recordingState = .postProcessing
        flow.handleCancelShortcut()
        #expect(!flow.isStopInProgress)
    }

    @Test func aCancelledTaskCannotDeliverEvenBeforeTheStopStateChanges() async {
        let check = Task { @MainActor in
            try RecordingTranscriptionFlow.StopState.inProgress.checkCancellation()
        }
        check.cancel()
        await #expect(throws: CancellationError.self) { try await check.value }
    }

    /// The stop flow needs a finished recording, so its wiring is read from the
    /// source: the check sits between the transcription and the delivery.
    @Test func theStopFlowChecksForACancelBeforeItPastes() throws {
        let afterTranscription = try ProductionSource.slice(
            of: "app/macos/hyperwhisper/Managers/AudioRecording/RecordingFlow/RecordingTranscriptionFlow+StopRecording.swift",
            from: "let transcriptionResult = try await",
            to: "deliverBatchTranscript("
        )
        #expect(afterTranscription.contains("try stopState.checkCancellation()"))
    }
}

/// A `RecordingTranscriptionFlow` on its real collaborators.
@MainActor
enum RecordingFlowRig {
    static func flow(
        appState: AppState,
        permissionManager: MicrophonePermissionManager? = nil
    ) -> RecordingTranscriptionFlow {
        let flow = RecordingTranscriptionFlow(
            recordingLifecycle: RecordingLifecycle(
                simpleRecorder: SimpleRecorder(),
                audioFileConverter: AudioFileConverter(),
                deviceManager: AudioDeviceManager(),
                sessionManager: RecordingSessionManager(),
                audioSessionManager: .shared
            ),
            autoPasteHandler: AutoPasteHandler(),
            powerActivityManager: PowerActivityManager(),
            permissionManager: permissionManager ?? MicrophonePermissionManager()
        )
        flow.configure(
            transcriptionPipeline: nil,
            settingsManager: nil,
            appState: appState,
            licenseManager: nil,
            providerHealthManager: nil
        )
        return flow
    }
}
