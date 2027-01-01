//
//  AudioDeviceNotificationRefreshTests.swift
//  hyperwhisperTests
//

import Foundation
import os
import Testing
@testable import HyperWhisper

private let notificationFirstDevice = AudioDevice(id: "first", name: "First", uid: "first")
private let notificationSecondDevice = AudioDevice(id: "second", name: "Second", uid: "second")

private func notificationSnapshot(
    devices: [AudioDevice],
    selectedDeviceUID: String? = nil,
    activeUID: String? = nil,
    activeName: String? = nil
) -> AudioDeviceNotificationSnapshot {
    AudioDeviceNotificationSnapshot(
        devices: devices,
        systemDefaultDeviceUID: devices.first?.uid,
        selectedDeviceUID: selectedDeviceUID,
        inputVolumeScalar: 0.5,
        activeInputDeviceIdentifier: activeUID ?? devices.first?.uid,
        activeInputDeviceName: activeName ?? devices.first?.name
    )
}

/// Holds a fake scan until the test lets it go. The cap only bounds how long a
/// failing test runs: at 5 s a stalled runner could let a held scan finish
/// early and undo the order a test forces (#2455). It sits above the 120 s
/// `waitUntil` guard, so it never ends a hold a test is still waiting through.
private final class NotificationScanGate: @unchecked Sendable {
    private let semaphore = DispatchSemaphore(value: 0)

    func wait() {
        _ = semaphore.wait(timeout: .now() + 180)
    }

    func release() {
        semaphore.signal()
    }
}

private final class NotificationScanProbe: @unchecked Sendable {
    private struct State {
        var calls = 0
        var activeCalls = 0
        var maximumActiveCalls = 0
        var didRunOnMainThread = false
        var reports: [AudioDeviceNotificationScanReport] = []
    }

    private let state = OSAllocatedUnfairLock(initialState: State())

    var calls: Int { state.withLock { $0.calls } }
    var didRunOnMainThread: Bool { state.withLock { $0.didRunOnMainThread } }
    var maximumActiveCalls: Int { state.withLock { $0.maximumActiveCalls } }
    var reports: [AudioDeviceNotificationScanReport] { state.withLock { $0.reports } }

    func beginCall() -> Int {
        state.withLock {
            $0.calls += 1
            $0.activeCalls += 1
            $0.maximumActiveCalls = max($0.maximumActiveCalls, $0.activeCalls)
            $0.didRunOnMainThread = $0.didRunOnMainThread || Thread.isMainThread
            return $0.calls
        }
    }

    func endCall() {
        state.withLock { $0.activeCalls -= 1 }
    }

    func record(_ report: AudioDeviceNotificationScanReport) {
        state.withLock { $0.reports.append(report) }
    }
}

@MainActor
@Suite(.serialized, .timeLimit(.minutes(10)))
struct AudioDeviceNotificationRefreshTests {
    /// Polls every millisecond for up to 120 s. The bound is a hang guard, not a
    /// deadline: a loaded CI runner can stall the test process for 20-90 s, far
    /// past the old 1,000-iteration (about 1 s) cap (#2455, #2505). The suite's
    /// time limit is the backstop for a scan that never comes.
    private static func waitUntil(
        _ condition: @escaping @Sendable () -> Bool
    ) async {
        let clock = ContinuousClock()
        let deadline = clock.now.advanced(by: .seconds(120))
        while clock.now < deadline {
            if condition() { return }
            try? await Task.sleep(nanoseconds: 1_000_000)
        }
        if condition() { return }
        Issue.record("Timed out while waiting for the fake notification scan")
    }

    @Test func notificationScanRunsOffMainAndLeavesMainActorResponsive() async {
        let probe = NotificationScanProbe()
        let scanGate = NotificationScanGate()
        let manager = AudioDeviceManager(
            registerNotificationListeners: false,
            notificationSnapshotProvider: { _ in
                _ = probe.beginCall()
                scanGate.wait()
                return notificationSnapshot(devices: [notificationFirstDevice])
            }
        )

        let refresh = Task {
            await manager.refreshAvailableDevicesFromNotificationForTesting(reason: .coreAudioDeviceList)
        }
        await Self.waitUntil { probe.calls == 1 }

        // Reaching this assertion while the fake scan is blocked proves the main actor yielded.
        MainActor.assertIsolated()
        #expect(probe.didRunOnMainThread == false)

        scanGate.release()
        await refresh.value
        #expect(manager.availableDevices == [notificationFirstDevice])
    }

    @Test func newestNotificationWinsWhenScansFinishOutOfOrder() async {
        let probe = NotificationScanProbe()
        let firstScanGate = NotificationScanGate()
        let manager = AudioDeviceManager(
            registerNotificationListeners: false,
            notificationSnapshotProvider: { _ in
                let call = probe.beginCall()
                if call == 1 {
                    firstScanGate.wait()
                    return notificationSnapshot(devices: [notificationFirstDevice])
                }
                return notificationSnapshot(devices: [notificationSecondDevice])
            },
            notificationScanReporter: { report in probe.record(report) }
        )

        let firstRefresh = Task {
            await manager.refreshAvailableDevicesFromNotificationForTesting(reason: .coreAudioDeviceList)
        }
        await Self.waitUntil { probe.calls == 1 }

        let secondRefresh = Task {
            await manager.refreshAvailableDevicesFromNotificationForTesting(reason: .coreAudioDefaultInput)
        }
        await secondRefresh.value
        #expect(manager.availableDevices == [notificationSecondDevice])

        firstScanGate.release()
        await firstRefresh.value

        #expect(manager.availableDevices == [notificationSecondDevice])
        #expect(probe.reports.count == 2)
        #expect(probe.reports.contains(where: { $0.didPublish }))
        #expect(probe.reports.contains(where: { !$0.didPublish }))
        #expect(probe.reports.allSatisfy { $0.durationMs >= 0 })
    }

    @Test func olderNotificationPublishesWhileNewerScanIsStillBlocked() async {
        let probe = NotificationScanProbe()
        let firstScanGate = NotificationScanGate()
        let secondScanGate = NotificationScanGate()
        let manager = AudioDeviceManager(
            registerNotificationListeners: false,
            notificationSnapshotProvider: { _ in
                let call = probe.beginCall()
                if call == 1 {
                    firstScanGate.wait()
                    return notificationSnapshot(devices: [notificationFirstDevice])
                }
                secondScanGate.wait()
                return notificationSnapshot(devices: [notificationSecondDevice])
            },
            notificationScanReporter: { report in probe.record(report) }
        )

        let firstRefresh = Task {
            await manager.refreshAvailableDevicesFromNotificationForTesting(reason: .coreAudioDeviceList)
        }
        await Self.waitUntil { probe.calls == 1 }
        let secondRefresh = Task {
            await manager.refreshAvailableDevicesFromNotificationForTesting(reason: .coreAudioDefaultInput)
        }
        await Self.waitUntil { probe.calls == 2 }

        firstScanGate.release()
        await firstRefresh.value
        #expect(manager.availableDevices == [notificationFirstDevice])
        #expect(probe.reports.map(\.didPublish) == [true])

        secondScanGate.release()
        await secondRefresh.value
        #expect(manager.availableDevices == [notificationSecondDevice])
        #expect(probe.reports.map(\.didPublish) == [true, true])
    }

    @Test func notificationBurstKeepsAtMostTwoScansAndCoalescesPendingWork() async {
        let probe = NotificationScanProbe()
        let scanGate = NotificationScanGate()
        let manager = AudioDeviceManager(
            registerNotificationListeners: false,
            notificationSnapshotProvider: { _ in
                _ = probe.beginCall()
                scanGate.wait()
                probe.endCall()
                return notificationSnapshot(devices: [notificationFirstDevice])
            },
            notificationScanReporter: { report in probe.record(report) }
        )

        for _ in 0..<100 {
            manager.requestNotificationRefreshForTesting(reason: .coreAudioDeviceList)
        }
        #expect(manager.defaultInputGeneration == 0)
        manager.requestNotificationRefreshForTesting(reason: .coreAudioDefaultInput)
        #expect(manager.defaultInputGeneration == 1)

        await Self.waitUntil { probe.calls == 2 }
        #expect(probe.maximumActiveCalls == 2)

        scanGate.release()
        scanGate.release()
        await Self.waitUntil { probe.calls == 3 }
        scanGate.release()
        await Self.waitUntil { probe.reports.count == 3 }

        #expect(probe.calls == 3)
        #expect(probe.maximumActiveCalls == 2)
        #expect(probe.reports.filter(\.didPublish).count == 1)
    }

    @Test func synchronousScanInvalidatesAnOlderNotificationResult() async {
        let probe = NotificationScanProbe()
        let scanGate = NotificationScanGate()
        let manager = AudioDeviceManager(
            registerNotificationListeners: false,
            notificationSnapshotProvider: { _ in
                _ = probe.beginCall()
                scanGate.wait()
                return notificationSnapshot(devices: [notificationFirstDevice])
            },
            notificationScanReporter: { report in probe.record(report) }
        )

        let refresh = Task {
            await manager.refreshAvailableDevicesFromNotificationForTesting(reason: .coreAudioDeviceList)
        }
        await Self.waitUntil { probe.calls == 1 }
        manager.invalidateNotificationRefreshesForTesting()
        scanGate.release()
        await refresh.value

        #expect(manager.availableDevices.isEmpty)
        #expect(probe.reports.map(\.didPublish) == [false])
    }

    @Test func synchronousScanInvalidatesAllStartedNotificationResults() async {
        let probe = NotificationScanProbe()
        let scanGate = NotificationScanGate()
        let manager = AudioDeviceManager(
            registerNotificationListeners: false,
            notificationSnapshotProvider: { _ in
                _ = probe.beginCall()
                scanGate.wait()
                return notificationSnapshot(devices: [notificationFirstDevice])
            },
            notificationScanReporter: { report in probe.record(report) }
        )

        let firstRefresh = Task {
            await manager.refreshAvailableDevicesFromNotificationForTesting(reason: .coreAudioDeviceList)
        }
        let secondRefresh = Task {
            await manager.refreshAvailableDevicesFromNotificationForTesting(reason: .coreAudioDefaultInput)
        }
        await Self.waitUntil { probe.calls == 2 }

        manager.invalidateNotificationRefreshesForTesting()
        scanGate.release()
        scanGate.release()
        await firstRefresh.value
        await secondRefresh.value

        #expect(manager.availableDevices.isEmpty)
        #expect(probe.reports.count == 2)
        #expect(probe.reports.allSatisfy { !$0.didPublish })
    }

    @Test func scanDurationExcludesDelayBeforeMainActorCanResume() async {
        let probe = NotificationScanProbe()
        let providerStart = OSAllocatedUnfairLock<UInt64>(initialState: 0)
        let providerGate = NotificationScanGate()
        let mainActorGate = NotificationScanGate()
        let manager = AudioDeviceManager(
            registerNotificationListeners: false,
            notificationSnapshotProvider: { _ in
                providerStart.withLock { $0 = DispatchTime.now().uptimeNanoseconds }
                _ = probe.beginCall()
                providerGate.wait()
                return notificationSnapshot(devices: [notificationFirstDevice])
            },
            notificationScanReporter: { report in probe.record(report) }
        )

        let refresh = Task {
            await manager.refreshAvailableDevicesFromNotificationForTesting(reason: .coreAudioDeviceList)
        }
        await Self.waitUntil { probe.calls == 1 }

        // Let the provider return only while this test holds the main actor, so the
        // scan cannot resume on the main actor until the hold ends. A duration that
        // wrongly ran until the main actor resumed is then at least the time from the
        // provider's start to the end of the hold. That bound is measured, not a fixed
        // wall-clock limit, so a slow runner cannot fail a correct scan (#2401).
        DispatchQueue.global().asyncAfter(deadline: .now() + .milliseconds(150)) {
            mainActorGate.release()
        }
        providerGate.release()
        mainActorGate.wait()
        let mainActorResumeNanoseconds = DispatchTime.now().uptimeNanoseconds
        let providerStartToMainActorResumeMs = Int(
            (mainActorResumeNanoseconds - providerStart.withLock { $0 }) / 1_000_000
        )
        await refresh.value

        #expect(probe.reports.count == 1)
        #expect(probe.reports[0].durationMs < providerStartToMainActorResumeMs)
    }

    @Test func missingSelectedDeviceInvalidatesOnceWithoutCoreAudio() async {
        let selected = notificationFirstDevice
        let probe = NotificationScanProbe()
        let manager = AudioDeviceManager(
            registerNotificationListeners: false,
            notificationSnapshotProvider: { selectedUID in
                _ = probe.beginCall()
                return notificationSnapshot(
                    devices: [],
                    selectedDeviceUID: selectedUID,
                    activeUID: "default",
                    activeName: "Default"
                )
            }
        )
        manager.selectedDevice = selected

        var invalidated: [AudioDevice] = []
        manager.onSelectedDeviceInvalidated = { invalidated.append($0) }

        await manager.refreshAvailableDevicesFromNotificationForTesting(reason: .coreAudioDeviceList)
        await manager.refreshAvailableDevicesFromNotificationForTesting(reason: .coreAudioDeviceList)

        #expect(manager.selectedDevice == nil)
        #expect(invalidated == [selected])
        #expect(manager.activeInputDeviceIdentifier == "default")
        #expect(manager.activeInputDeviceName == "Default")
        #expect(probe.calls == 2)
    }

    @Test func missingSelectedDeviceDoesNotKeepItsOldActiveName() async {
        let selected = notificationFirstDevice
        let manager = AudioDeviceManager(
            registerNotificationListeners: false,
            notificationSnapshotProvider: { selectedUID in
                AudioDeviceNotificationSnapshot(
                    devices: [],
                    systemDefaultDeviceUID: nil,
                    selectedDeviceUID: selectedUID,
                    inputVolumeScalar: nil,
                    activeInputDeviceIdentifier: nil,
                    activeInputDeviceName: nil
                )
            }
        )
        manager.selectedDevice = selected

        await manager.refreshAvailableDevicesFromNotificationForTesting(reason: .coreAudioDeviceList)

        #expect(manager.selectedDevice == nil)
        #expect(manager.activeInputDeviceIdentifier == nil)
        #expect(manager.activeInputDeviceName == "audio.device.default".localized)
    }

    @Test func selectionChangeDuringScanKeepsNewerSelectionState() async {
        let scanGate = NotificationScanGate()
        let probe = NotificationScanProbe()
        let manager = AudioDeviceManager(
            registerNotificationListeners: false,
            notificationSnapshotProvider: { selectedUID in
                _ = probe.beginCall()
                scanGate.wait()
                return notificationSnapshot(
                    devices: [notificationFirstDevice],
                    selectedDeviceUID: selectedUID,
                    activeUID: "old-active",
                    activeName: "Old Active"
                )
            }
        )
        manager.selectedDevice = notificationFirstDevice
        let initialActiveIdentifier = manager.activeInputDeviceIdentifier
        let initialActiveName = manager.activeInputDeviceName
        var invalidationCount = 0
        manager.onSelectedDeviceInvalidated = { _ in invalidationCount += 1 }

        let refresh = Task {
            await manager.refreshAvailableDevicesFromNotificationForTesting(reason: .coreAudioDefaultInput)
        }
        await Self.waitUntil { probe.calls == 1 }
        manager.selectedDevice = notificationSecondDevice
        scanGate.release()
        await refresh.value

        #expect(manager.selectedDevice == notificationSecondDevice)
        #expect(manager.activeInputDeviceIdentifier == initialActiveIdentifier)
        #expect(manager.activeInputDeviceName == initialActiveName)
        #expect(invalidationCount == 0)
    }

    /// Spec: the choice is kept while its device is unplugged (recording uses the
    /// default meanwhile) and is used again as soon as the device reappears.
    @Test func chosenDeviceIsKeptWhileUnpluggedAndReusedWhenItReturns() async {
        let secondConnected = OSAllocatedUnfairLock(initialState: true)
        let manager = AudioDeviceManager(
            registerNotificationListeners: false,
            notificationSnapshotProvider: { selectedUID in
                let devices = secondConnected.withLock { $0 }
                    ? [notificationFirstDevice, notificationSecondDevice]
                    : [notificationFirstDevice]
                return notificationSnapshot(devices: devices, selectedDeviceUID: selectedUID)
            }
        )
        let choice = MicrophoneChoice(uid: notificationSecondDevice.uid, name: notificationSecondDevice.name)
        manager.restorePreferredDevice(choice)
        defer { manager.restorePreferredDevice(nil) }
        #expect(MicrophoneRoutingStore.shared.preferredDeviceUID == choice.uid)

        // First scan: the chosen device is connected, so it becomes the selected one.
        await manager.refreshAvailableDevicesFromNotificationForTesting(reason: .coreAudioDeviceList)
        #expect(manager.selectedDevice == notificationSecondDevice)

        // Unplugged: recording falls back to the default, the choice stays.
        var invalidated: [AudioDevice] = []
        manager.onSelectedDeviceInvalidated = { invalidated.append($0) }
        secondConnected.withLock { $0 = false }
        await manager.refreshAvailableDevicesFromNotificationForTesting(reason: .coreAudioDeviceList)
        #expect(manager.selectedDevice == nil)
        #expect(manager.preferredDevice == choice)
        #expect(invalidated == [notificationSecondDevice])

        // Plugged back in: used again, with no restart and no user action.
        secondConnected.withLock { $0 = true }
        await manager.refreshAvailableDevicesFromNotificationForTesting(reason: .coreAudioDeviceList)
        #expect(manager.selectedDevice == notificationSecondDevice)
        #expect(manager.preferredDevice == choice)
    }

    @Test func choosingDefaultClearsTheChoice() {
        let manager = AudioDeviceManager(registerNotificationListeners: false)
        manager.selectDevice(notificationFirstDevice)
        #expect(manager.preferredDevice == MicrophoneChoice(uid: "first", name: "First"))
        manager.selectDevice(nil)
        #expect(manager.preferredDevice == nil)
        #expect(manager.selectedDevice == nil)
        #expect(MicrophoneRoutingStore.shared.preferredDeviceUID == nil)
    }
}
