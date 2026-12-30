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

/// A microphone whose first boost takes effect before the device call returns.
private final class HeldMicVolume: AudioDeviceManager {
    let writeStarted = ResidencyGate()
    let finishWrite = ResidencyGate()
    private(set) var volume: Float = 0.4
    private(set) var writes: [Float] = []

    func boost(using lifecycle: RecordingLifecycle) -> Task<Void, Never> {
        lifecycle.startMicBoost(
            boostDeviceID: 7,
            copyDeviceName: { _ in "Test microphone" },
            readVolume: { _ in await self.volume },
            setVolume: { deviceID, value in await self.write(value, deviceID: deviceID) }
        )
    }

    private func write(_ value: Float, deviceID: AudioDeviceID) async -> Bool {
        #expect(deviceID == 7)
        volume = value
        writes.append(value)
        if writes.count == 1 {
            writeStarted.signal()
            await finishWrite.wait()
        }
        return true
    }

    override func restoreInputVolume(_ volume: Float, deviceID: AudioDeviceID?) {
        #expect(deviceID == 7)
        self.volume = volume
        writes.append(volume)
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

    @Test(arguments: [0.9, 0.95, 1] as [Float])
    func aHighInputNeedsNeitherABoostNorARestore(_ level: Float) async {
        let lifecycle = RecordingFlowRig.flow(appState: AppState()).recordingLifecycle
        let boost = lifecycle.startMicBoost(
            boostDeviceID: 7,
            copyDeviceName: { _ in nil },
            readVolume: { _ in level },
            setVolume: { _, _ in
                Issue.record("Auto-increase wrote to an input already at or above 90%")
                return false
            }
        )
        await boost.value
        lifecycle.restoreMicVolume()
    }

    /// A stops inside its device write. B starts on the same mic while it is
    /// still at 90%. B must wait for A's rollback before sampling its volume.
    @Test func aNewBoostWaitsForTheStoppedRecordingsWriteAndRollback() async {
        let devices = HeldMicVolume(registerNotificationListeners: false)
        let lifecycle = RecordingLifecycle(
            simpleRecorder: SimpleRecorder(),
            audioFileConverter: AudioFileConverter(),
            deviceManager: devices,
            sessionManager: RecordingSessionManager(),
            audioSessionManager: .shared
        )

        let first = devices.boost(using: lifecycle)
        await devices.writeStarted.wait()
        lifecycle.restoreMicVolume()
        let second = devices.boost(using: lifecycle)
        devices.finishWrite.open()
        await first.value
        await second.value

        #expect(devices.writes == [0.9, 0.4, 0.9])
        lifecycle.restoreMicVolume()
        #expect(devices.volume == 0.4)
        #expect(devices.writes == [0.9, 0.4, 0.9, 0.4])
    }
}
