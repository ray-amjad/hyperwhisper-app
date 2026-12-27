//
//  PushToTalkReleaseDuringStartTests.swift
//  hyperwhisperTests
//
//  Issue #3117: a push-to-talk key released while its recording was still
//  starting (microphone prompt up, slow input device) was dropped. The start
//  went on, the microphone opened with no key held, and pressing the key again
//  did not stop it.
//
//  The start runs on the real flow and lifecycle; only the microphone
//  permission answer is held by the test. No test reaches the microphone: the
//  start must be abandoned before the recorder opens.
//

import CoreAudio
import Foundation
import Testing
@testable import HyperWhisper

/// The macOS microphone prompt, answered "Allow" by the test.
private final class HeldPermissionManager: MicrophonePermissionManager {
    private(set) var isWaiting = false
    private var answer: CheckedContinuation<Bool, Never>?

    override func requestMicrophonePermission() async -> Bool {
        await withCheckedContinuation { continuation in
            answer = continuation
            isWaiting = true
        }
    }

    func allow() {
        answer?.resume(returning: true)
        answer = nil
    }
}

/// Records the volume writes instead of making them.
private final class RestoreRecorder: AudioDeviceManager {
    private(set) var restored: [Float] = []
    override func restoreInputVolume(_ volume: Float, deviceID: AudioDeviceID?) { restored.append(volume) }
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

    @Test func aReleaseWhileThePromptIsUpAbandonsTheStart() async throws {
        let appState = AppState()
        let permission = HeldPermissionManager()
        let (flow, start) = try await pendingStart(by: .pushToTalk, appState, permission)

        flow.abandonPendingPushToTalkStart()
        permission.allow()
        await start.value

        #expect(!flow.recordingLifecycle.isRecording, "the microphone opened with no key held")
        #expect(!appState.showRecordingDialog)
        #expect(appState.recordingState == .idle)
        #expect(appState.errorMessage == nil, "the start went on, or letting go of the key was shown as an error")
        #expect(flow.currentRecordingAttemptId == nil)
        #expect(appState.activeSessionModeName == nil)
        if flow.recordingLifecycle.isRecording { _ = await flow.recordingLifecycle.stopRecording(cancelled: true) }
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
        permission.allow()
        await start.value
    }

    /// Past the prompt, the lifecycle's own waits (recordings folder, device
    /// retry) come before the recorder opens.
    @Test func aCancelledStartNeverOpensTheRecorder() async {
        let lifecycle = RecordingFlowRig.flow(appState: AppState()).recordingLifecycle
        let start = Task { @MainActor in try await lifecycle.startRecording() }
        start.cancel()

        switch await start.result {
        case .success(.started):
            Issue.record("a cancelled start opened the microphone")
            _ = await lifecycle.stopRecording(cancelled: true)
        case .success(.superseded):
            break
        case .failure(let error):
            // A Mac with no microphone waits for one first.
            #expect(error is CancellationError)
        }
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
        #expect(RecordingLifecycle.boostedMicVolume(from: 0.9) == nil)
        #expect(RecordingLifecycle.boostedMicVolume(from: 0.95) == nil)
        #expect(RecordingLifecycle.boostedMicVolume(from: 1) == nil)
    }

    /// The boost runs on its own: when it ends after a quick stop put the volume
    /// back, nothing else will, so it must undo itself.
    @Test func aMicrophoneBoostThatEndsAfterTheRestoreIsNotKept() {
        let devices = RestoreRecorder()
        let lifecycle = RecordingLifecycle(
            simpleRecorder: SimpleRecorder(),
            audioFileConverter: AudioFileConverter(),
            deviceManager: devices,
            sessionManager: RecordingSessionManager(),
            audioSessionManager: .shared
        )
        lifecycle.beginMicBoost()
        lifecycle.restoreMicVolume()
        #expect(!lifecycle.claimMicVolumeSlot(0.4, deviceID: 7))
        #expect(devices.restored.isEmpty)

        // A newer recording is on its way to its own stop, which restores the volume.
        lifecycle.beginMicBoost()
        #expect(lifecycle.claimMicVolumeSlot(0.4, deviceID: 7))
        #expect(!lifecycle.claimMicVolumeSlot(0.9, deviceID: 7))
        lifecycle.restoreMicVolume()
        #expect(devices.restored == [0.4])
    }
}
