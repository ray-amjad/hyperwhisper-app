//
//  PushToTalkReleaseDuringStartTests.swift
//  hyperwhisperTests
//
//  Issue #3117: a push-to-talk key released while its recording was still
//  starting (microphone prompt up, slow input device) was dropped. The start
//  went on, the microphone opened with no key held, and pressing the key again
//  did not stop it.
//
//  Hold the permission prompt or the last directory wait so key-up and
//  cancellation can be placed precisely before the recorder opens.
//

import CoreAudio
import Foundation
import Testing
@testable import HyperWhisper

/// The macOS microphone prompt, answered by the test.
private final class HeldPermissionManager: MicrophonePermissionManager {
    private(set) var isWaiting = false
    private var answer: CheckedContinuation<Bool, Never>?

    override func requestMicrophonePermission() async -> Bool {
        await withCheckedContinuation { continuation in
            answer = continuation
            isWaiting = true
        }
    }

    func respond(granted: Bool) {
        answer?.resume(returning: granted)
        answer = nil
    }
}

/// Count attempts even if a cancelled start would never publish a live recorder.
private final class RecorderSpy: SimpleRecorder {
    private(set) var opens = 0

    override func startRecording(to url: URL, route: MicrophoneCaptureRoute) async throws -> RecorderStartOutcome {
        opens += 1
        return .superseded
    }
}

/// Records the volume writes instead of making them.
private final class RestoreRecorder: AudioDeviceManager {
    private(set) var restored: [Float] = []
    private(set) var restoredDevice: AudioDeviceID?
    override func restoreInputVolume(_ volume: Float, deviceID: AudioDeviceID?) {
        restored.append(volume)
        restoredDevice = deviceID
    }
}

@MainActor
@Suite("A push-to-talk release during the start is not lost (#3117)", .serialized, .timeLimit(.minutes(1)))
struct PushToTalkReleaseDuringStartTests {

    /// Starts by `trigger` and returns once the start waits on the prompt.
    private func pendingStart(
        by trigger: RecordingTriggerSource,
        _ appState: AppState,
        _ permission: HeldPermissionManager
    ) async throws -> (flow: RecordingTranscriptionFlow, start: Task<Void, Never>) {
        let flow = RecordingFlowRig.flow(appState: appState, permissionManager: permission)
        flow.toggleRecordingWithTranscription(trigger: trigger)
        let start = try #require(flow.toggleTask)
        while !permission.isWaiting { try await Task.sleep(nanoseconds: 5_000_000) }
        return (flow, start)
    }

    @Test(arguments: [true, false])
    func aReleaseWhileThePromptIsUpAbandonsTheStart(granted: Bool) async throws {
        let appState = AppState()
        let permission = HeldPermissionManager()
        let (flow, start) = try await pendingStart(by: .pushToTalk, appState, permission)

        flow.abandonPendingPushToTalkStart()
        permission.respond(granted: granted)
        await start.value

        #expect(!permission.showPermissionDeniedAlert)
        #expect(!flow.recordingLifecycle.isRecording, "the microphone opened with no key held")
        #expect(!appState.showRecordingDialog)
        #expect(appState.recordingState == .idle)
        #expect(appState.errorMessage == nil, "the start went on, or letting go of the key was shown as an error")
        #expect(flow.currentRecordingAttemptId == nil)
        #expect(appState.activeSessionModeName == nil)
        if flow.recordingLifecycle.isRecording { _ = await flow.recordingLifecycle.stopRecording(cancelled: true) }
    }

    @Test func denialWhileTheKeyIsStillHeldShowsTheAlert() async throws {
        let permission = HeldPermissionManager()
        let (_, start) = try await pendingStart(by: .pushToTalk, AppState(), permission)
        permission.respond(granted: false)
        await start.value
        #expect(permission.showPermissionDeniedAlert)
    }

    @Test func anAbandonedStartCannotClearTheNextPressBeforeItsTaskRuns() async throws {
        let permission = HeldPermissionManager()
        let (flow, first) = try await pendingStart(by: .pushToTalk, AppState(), permission)
        let attemptId = try #require(flow.currentRecordingAttemptId)
        let generation = flow.startGeneration
        flow.abandonPendingPushToTalkStart()

        // Stay on the main actor through key-down, the first start's cleanup and key-up.
        flow.toggleRecordingWithTranscription(trigger: .pushToTalk)
        let second = try #require(flow.toggleTask)
        flow.clearAbandonedStart(attemptId: attemptId, generation: generation)
        flow.abandonPendingPushToTalkStart()
        #expect(second.isCancelled)

        second.cancel()
        permission.respond(granted: true)
        await first.value
        await second.value
    }

    @Test func aReleaseBeforeTheStartRunsAbandonsIt() async throws {
        let permission = HeldPermissionManager()
        let flow = RecordingFlowRig.flow(appState: AppState(), permissionManager: permission)
        flow.toggleRecordingWithTranscription(trigger: .pushToTalk)
        let start = try #require(flow.toggleTask)

        flow.abandonPendingPushToTalkStart()
        await start.value

        #expect(!permission.isWaiting)
        #expect(!flow.recordingLifecycle.isRecording)
    }

    /// The release belongs to push-to-talk's own start only.
    @Test func aReleaseLeavesAStartByTheToggleShortcutAlone() async throws {
        let permission = HeldPermissionManager()
        let (flow, start) = try await pendingStart(by: .shortcut, AppState(), permission)

        flow.abandonPendingPushToTalkStart()

        #expect(!start.isCancelled)
        #expect(flow.toggleTask == start)
        start.cancel()  // so the test never reaches the microphone
        permission.respond(granted: true)
        await start.value
    }

    /// Skip device discovery so this also exercises the last wait on a Mac with no input.
    @Test func aCancelledStartNeverOpensTheRecorder() async throws {
        let recorder = RecorderSpy()
        let lifecycle = RecordingLifecycle(
            simpleRecorder: recorder, audioFileConverter: AudioFileConverter(),
            deviceManager: AudioDeviceManager(registerNotificationListeners: false),
            sessionManager: RecordingSessionManager(), audioSessionManager: .shared
        )
        let entered = ResidencyGate()
        let release = ResidencyGate()
        let start = Task { @MainActor in
            try await lifecycle.startRecording(on: .systemDefault) { _ in
                entered.signal()
                await release.wait()
            }
        }
        await entered.wait()
        start.cancel()
        release.open()

        let outcome = try await start.value
        if case .started = outcome { Issue.record("a cancelled start went live") }
        #expect(recorder.opens == 0)
        #expect(!lifecycle.isRecording)
    }

    /// The key-up handlers are closures on the global key monitors, so their
    /// wiring is read from the source: every push-to-talk end that finds
    /// nothing recording abandons the pending start.
    @Test func everyPushToTalkEndAbandonsAPendingStart() throws {
        let setup = try ProductionSource.slice(
            of: "app/macos/hyperwhisper/Managers/AudioRecording/AudioRecordingManager.swift",
            from: "public func setupPushToTalk()",
            to: "private func waitForAccessibilityPermissionIfNeeded()"
        )
        // The key is reconfigured, bare-modifier release, another key pressed, custom-shortcut release.
        #expect(setup.components(separatedBy: "abandonPendingPushToTalkStart()").count - 1 == 4)
    }

    /// "Automatically increase microphone volume" never lowers it (#3306).
    @Test func aMicrophoneBoostOnlyRaisesTheVolume() {
        #expect(RecordingLifecycle.boostedMicVolume(from: 0) == 0.9)
        #expect(RecordingLifecycle.boostedMicVolume(from: 0.5) == 0.9)
        #expect(RecordingLifecycle.boostedMicVolume(from: Float(0.9).nextDown) == 0.9)
        #expect(RecordingLifecycle.boostedMicVolume(from: 0.9) == nil)
        #expect(RecordingLifecycle.boostedMicVolume(from: 0.95) == nil)
        #expect(RecordingLifecycle.boostedMicVolume(from: 1) == nil)
    }

    /// The boost runs on its own: when it ends after a quick stop put the volume
    /// back, nothing else will, so it must undo itself.
    @Test func aMicrophoneBoostThatEndsAfterTheRestoreIsNotKept() async {
        let devices = RestoreRecorder()
        let lifecycle = RecordingLifecycle(
            simpleRecorder: SimpleRecorder(),
            audioFileConverter: AudioFileConverter(),
            deviceManager: devices,
            sessionManager: RecordingSessionManager(),
            audioSessionManager: .shared
        )
        lifecycle.isRecording = true
        let first = lifecycle.recordingGeneration
        _ = await lifecycle.stopRecording(cancelled: true)
        #expect(!lifecycle.claimMicVolumeSlot(0.4, deviceID: 7, generation: first))
        #expect(devices.restored.isEmpty)

        // The old boost finishes first after a restart on a different microphone.
        lifecycle.isRecording = true
        let second = lifecycle.recordingGeneration
        #expect(!lifecycle.claimMicVolumeSlot(0.4, deviceID: 7, generation: first))
        #expect(lifecycle.claimMicVolumeSlot(0.6, deviceID: 8, generation: second))
        #expect(!lifecycle.claimMicVolumeSlot(0.9, deviceID: 8, generation: second))
        _ = await lifecycle.stopRecording(cancelled: true)
        #expect(devices.restored == [0.6])
        #expect(devices.restoredDevice == 8)
    }
}
