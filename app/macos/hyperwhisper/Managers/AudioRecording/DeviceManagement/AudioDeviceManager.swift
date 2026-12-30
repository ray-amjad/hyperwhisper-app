//
//  AudioDeviceManager.swift
//  hyperwhisper
//
//  Created by modularization refactoring
//

import Foundation
import Combine
import CoreAudio

/// The immutable result of one read-only scan started by a CoreAudio notification.
/// Keeping the selected UID in the value lets the main actor reject metrics captured
/// for a selection that changed while CoreAudio was blocked.
struct AudioDeviceNotificationSnapshot: Sendable {
    let devices: [AudioDevice]
    let systemDefaultDeviceUID: String?
    let selectedDeviceUID: String?
    let inputVolumeScalar: Float?
    let activeInputDeviceIdentifier: String?
    let activeInputDeviceName: String?
}

struct AudioDeviceNotificationScanReport: Sendable {
    let origin: AudioDeviceManager.DeviceScanOrigin
    let durationMs: Int
    let didPublish: Bool
}

private struct AudioDeviceNotificationRefreshRequest: Sendable {
    let generation: Int
    let origin: AudioDeviceManager.DeviceScanOrigin
    let selectedDeviceUID: String?
}

private struct TimedAudioDeviceNotificationSnapshot: Sendable {
    let snapshot: AudioDeviceNotificationSnapshot
    let durationMs: Int
}

/// CoreAudio property reads are synchronous IPC and can block inside `mach_msg`.
/// Use a concurrent Dispatch queue so one blocked read does not occupy a Swift
/// cooperative-executor thread and prevent the second bounded scan from starting.
private let audioDeviceNotificationScanQueue = DispatchQueue(
    label: "com.hyperwhisper.audio-device-notification-scan",
    qos: .userInitiated,
    attributes: .concurrent
)

private func readAudioDeviceNotificationSnapshot(
    selectedDeviceUID: String?,
    provider: @escaping @Sendable (String?) -> AudioDeviceNotificationSnapshot
) async -> TimedAudioDeviceNotificationSnapshot {
    await withCheckedContinuation { continuation in
        audioDeviceNotificationScanQueue.async {
            let start = DispatchTime.now().uptimeNanoseconds
            let snapshot = provider(selectedDeviceUID)
            let elapsedNanoseconds = DispatchTime.now().uptimeNanoseconds - start
            let durationMs = Int(min(elapsedNanoseconds / 1_000_000, UInt64(Int.max)))
            continuation.resume(
                returning: TimedAudioDeviceNotificationSnapshot(
                    snapshot: snapshot,
                    durationMs: durationMs
                )
            )
        }
    }
}

/// High-level audio device management
///
/// **Purpose:**
/// Manages the list of available audio input devices and handles device selection.
/// Provides @Published properties for UI binding and coordinates with CoreAudioDeviceHelper
/// for low-level device operations.
///
/// **Responsibilities:**
/// - Enumerate available input devices
/// - Track HyperWhisper's own microphone choice (`preferredDevice`) and whether its
///   device is connected (`selectedDevice`). The macOS default input is never changed.
/// - Monitor input volume metrics
/// - Update active device information
///
/// **State Management:**
/// All device state is published via @Published properties for reactive UI updates.
/// The AudioRecordingManager mirrors these properties for view binding.
///
/// **Thread Safety:**
/// All methods run on main actor for UI consistency.
@MainActor
class AudioDeviceManager {

    typealias NotificationSnapshotProvider = @Sendable (String?) -> AudioDeviceNotificationSnapshot
    typealias NotificationScanReporter = @MainActor @Sendable (AudioDeviceNotificationScanReport) -> Void

    /// Describes why a device scan was triggered so slow scans can be correlated later.
    enum DeviceScanOrigin: String, Sendable {
        case manual = "manual"
        case initialBootstrap = "initial_bootstrap"
        case coreAudioDeviceList = "coreaudio.device_list"
        case coreAudioDefaultInput = "coreaudio.default_input"
    }

    // MARK: - CoreAudio Change Monitoring

    // REAL-TIME DEVICE DISCOVERY SYSTEM
    // ---------------------------------
    // Problem: Users had to restart the app to surface newly connected microphones (AirPods, USB).
    // Solution Overview:
    // 1. During init() we register CoreAudio property listeners for the device roster and default input.
    // 2. CoreAudio fires those listeners any time hardware is added/removed or the default input changes.
    // 3. Callbacks arrive on deviceListenerQueue (background) so we avoid touching UI state off the main thread.
    // 4. Each callback starts a bounded read off-main, then publishes the newest result on @MainActor.
    // 5. SwiftUI views react immediately, so the microphone picker/menu reflects AirPods the moment they connect.
    // Threading: CoreAudio may invoke listeners on arbitrary threads; confining them to our serial queue keeps
    // ordering deterministic while still offloading processing away from the audio subsystem.
    // Testing tip: Launch the app, open the microphone menu, then pair/unpair AirPods or plug/unplug a USB mic;
    // the device list should update within ~1 frame without restarting the app.
    //
    // ACTOR ISOLATION: we mark the queue nonisolated(unsafe) so listener registration/removal helpers
    // can use it from deinit (which is nonisolated for @MainActor classes). The queue is self-contained
    // and only posts work back to the main actor, so escaping isolation here is safe.
    nonisolated(unsafe) private let deviceListenerQueue = DispatchQueue(label: "com.hyperwhisper.audio-device-listener")

    /// Property address for monitoring additions/removals in the global CoreAudio device list
    nonisolated(unsafe) private var devicesPropertyAddress = AudioObjectPropertyAddress(
        mSelector: kAudioHardwarePropertyDevices,
        mScope: kAudioObjectPropertyScopeGlobal,
        mElement: kAudioObjectPropertyElementMain
    )

    /// Property address for monitoring the system's default input device (needed when users switch defaults)
    nonisolated(unsafe) private var defaultDeviceAddress = AudioObjectPropertyAddress(
        mSelector: kAudioHardwarePropertyDefaultInputDevice,
        mScope: kAudioObjectPropertyScopeGlobal,
        mElement: kAudioObjectPropertyElementMain
    )
    nonisolated(unsafe) private var didRegisterDevicesListener = false
    nonisolated(unsafe) private var didRegisterDefaultListener = false
    nonisolated(unsafe) private var devicesListenerBlock: AudioObjectPropertyListenerBlock?
    nonisolated(unsafe) private var defaultDeviceListenerBlock: AudioObjectPropertyListenerBlock?

    /// Callback invoked whenever the selected device disappears. Recording falls back to the
    /// system default meanwhile; `preferredDevice` is kept so the device is used again when
    /// it reappears.
    var onSelectedDeviceInvalidated: ((AudioDevice) -> Void)?

    private let notificationSnapshotProvider: NotificationSnapshotProvider
    private let notificationScanReporter: NotificationScanReporter?
    private(set) var defaultInputGeneration: UInt = 0
    private var notificationRefreshGeneration = 0
    /// The newest notification generation that published, or that later work invalidated.
    /// Two active scans may publish in completion order. Once a burst creates pending work,
    /// only that newest coalesced request may publish.
    private var notificationRefreshCompletionWatermark = 0
    /// Keep route-change bursts bounded without making one blocked HAL read a process-wide gate.
    /// Two reads may run at once; further callbacks collapse into the newest pending request.
    private let maximumConcurrentNotificationScans = 2
    private var activeNotificationScanCount = 0
    private var pendingNotificationRefresh: AudioDeviceNotificationRefreshRequest?

    init(
        registerNotificationListeners: Bool = true,
        notificationSnapshotProvider: @escaping NotificationSnapshotProvider = AudioDeviceManager.readNotificationSnapshot,
        notificationScanReporter: NotificationScanReporter? = nil
    ) {
        self.notificationSnapshotProvider = notificationSnapshotProvider
        self.notificationScanReporter = notificationScanReporter

        if registerNotificationListeners {
            registerForCoreAudioNotifications()
        }
    }

    deinit {
        // Safe to call from deinit: CoreAudio listener removal is thread-safe and does not require main thread.
        unregisterCoreAudioNotifications()
    }

    // MARK: - Published Properties

    /// List of available audio input devices
    @Published private(set) var availableDevices: [AudioDevice] = []

    /// The chosen device while it is connected; `nil` means HyperWhisper records from the
    /// automatic pick (no choice, or the chosen device is unplugged): the macOS default
    /// input, or a physical input when that default is virtual (`AutomaticMicrophonePick`).
    @Published var selectedDevice: AudioDevice?

    /// HyperWhisper's saved microphone choice, kept while its device is unplugged.
    /// `nil` means "Default": follow the macOS default input.
    ///
    /// Mirrored into `MicrophoneRoutingStore.shared` so capture code that is not on the
    /// main actor opens the same device.
    @Published private(set) var preferredDevice: MicrophoneChoice? {
        didSet {
            MicrophoneRoutingStore.shared.preferredDeviceUID = preferredDevice?.uid
        }
    }

    /// UID of the system's default input device (for UI display)
    /// This updates whenever the device list is refreshed or when
    /// CoreAudio notifies us of a default device change.
    @Published private(set) var systemDefaultDeviceUID: String?

    /// Input volume scalar (0.0 - 1.0) for active device
    @Published private(set) var inputVolumeScalar: Float?

    /// Name of the currently active input device
    @Published private(set) var activeInputDeviceName: String = "audio.device.default".localized

    /// UID of the currently active input device
    @Published private(set) var activeInputDeviceIdentifier: String?

    // MARK: - Private Properties

    // MARK: - CoreAudio Notifications

    /// Listen for system device list and default device changes so late-connected hardware (e.g. AirPods)
    /// automatically appears in the UI without requiring an app restart.
    private func registerForCoreAudioNotifications() {
        registerListener(
            address: &devicesPropertyAddress,
            flag: &didRegisterDevicesListener,
            description: "device list",
            origin: .coreAudioDeviceList,
            blockStorage: &devicesListenerBlock
        )

        registerListener(
            address: &defaultDeviceAddress,
            flag: &didRegisterDefaultListener,
            description: "default input",
            origin: .coreAudioDefaultInput,
            blockStorage: &defaultDeviceListenerBlock
        )
    }

    nonisolated private func unregisterCoreAudioNotifications() {
        unregisterListener(
            address: &devicesPropertyAddress,
            flag: &didRegisterDevicesListener,
            blockStorage: &devicesListenerBlock
        )
        unregisterListener(
            address: &defaultDeviceAddress,
            flag: &didRegisterDefaultListener,
            blockStorage: &defaultDeviceListenerBlock
        )
    }

    nonisolated private func registerListener(
        address: inout AudioObjectPropertyAddress,
        flag: inout Bool,
        description: String,
        origin: DeviceScanOrigin,
        blockStorage: inout AudioObjectPropertyListenerBlock?
    ) {
        guard !flag else { return }

        let listenerBlock: AudioObjectPropertyListenerBlock = { [weak self] _, _ in
            guard let self else { return }
            // CoreAudio reads can block in mach_msg during a route change. The task enters the
            // main actor only to capture and publish state; the complete read runs detached.
            Task { @MainActor in
                self.requestNotificationRefresh(reason: origin)
            }
        }

        // CoreAudio C APIs expect a stable pointer to the AudioObjectPropertyAddress structure.
        let status = withUnsafePointer(to: &address) { pointer in
            AudioObjectAddPropertyListenerBlock(
                AudioObjectID(kAudioObjectSystemObject),
                pointer,
                deviceListenerQueue,
                listenerBlock
            )
        }

        if status == noErr {
            flag = true
            blockStorage = listenerBlock
            AppLogger.audio.debug("Registered CoreAudio listener for \(description) changes")
        } else {
            AppLogger.audio.error("Failed to register CoreAudio listener for \(description) changes (status: \(status))")
        }
    }

    nonisolated private func unregisterListener(
        address: inout AudioObjectPropertyAddress,
        flag: inout Bool,
        blockStorage: inout AudioObjectPropertyListenerBlock?
    ) {
        guard flag, let block = blockStorage else { return }

        // See comment above: pointer stability is required while CoreAudio reads the address value.
        let status = withUnsafePointer(to: &address) { pointer in
            AudioObjectRemovePropertyListenerBlock(
                AudioObjectID(kAudioObjectSystemObject),
                pointer,
                deviceListenerQueue,
                block
            )
        }

        if status != noErr {
            AppLogger.audio.error("Failed to remove CoreAudio listener (status: \(status))")
        }

        // Even if removal fails, drop our references so CoreAudio can release the block when this object dies.
        flag = false
        blockStorage = nil
    }

    // MARK: - Device Enumeration

    /// Run one read-only notification scan away from the main actor, then publish only
    /// if no newer notification scan has completed first. Public/manual scans remain
    /// synchronous because launch restoration and selection depend on that contract.
    private func makeNotificationRefreshRequest(reason: DeviceScanOrigin) -> AudioDeviceNotificationRefreshRequest {
        notificationRefreshGeneration += 1
        return AudioDeviceNotificationRefreshRequest(
            generation: notificationRefreshGeneration,
            origin: reason,
            selectedDeviceUID: selectedDevice?.uid
        )
    }

    private func requestNotificationRefresh(reason: DeviceScanOrigin) {
        if reason == .coreAudioDefaultInput { defaultInputGeneration &+= 1 }
        let request = makeNotificationRefreshRequest(reason: reason)
        guard activeNotificationScanCount < maximumConcurrentNotificationScans else {
            // A third request turns this into a burst. Supersede both active reads while
            // leaving the newest pending generation eligible to publish when it runs.
            notificationRefreshCompletionWatermark = max(
                notificationRefreshCompletionWatermark,
                request.generation - 1
            )
            pendingNotificationRefresh = request
            return
        }

        startNotificationRefresh(request)
    }

    private func startNotificationRefresh(_ request: AudioDeviceNotificationRefreshRequest) {
        activeNotificationScanCount += 1
        Task { @MainActor in
            await performNotificationRefresh(request)
            activeNotificationScanCount -= 1

            if let pendingNotificationRefresh {
                self.pendingNotificationRefresh = nil
                startNotificationRefresh(pendingNotificationRefresh)
            }
        }
    }

    private func performNotificationRefresh(_ request: AudioDeviceNotificationRefreshRequest) async {

        AppLogger.audio.debug("🔍 Scanning audio devices (reason=\(request.origin.rawValue, privacy: .public))")

        let provider = notificationSnapshotProvider
        let timedSnapshot = await readAudioDeviceNotificationSnapshot(
            selectedDeviceUID: request.selectedDeviceUID,
            provider: provider
        )
        let snapshot = timedSnapshot.snapshot

        let didPublish = request.generation > notificationRefreshCompletionWatermark
        if didPublish {
            notificationRefreshCompletionWatermark = request.generation
            applyNotificationSnapshot(snapshot)
        }

        reportNotificationScan(
            snapshot,
            reason: request.origin,
            durationMs: timedSnapshot.durationMs,
            didPublish: didPublish
        )
    }

    /// Internal entry point for hardware-free notification refresh tests.
    func refreshAvailableDevicesFromNotificationForTesting(reason: DeviceScanOrigin) async {
        await performNotificationRefresh(makeNotificationRefreshRequest(reason: reason))
    }

    /// Internal entry points for burst and synchronous-scan ordering tests.
    func requestNotificationRefreshForTesting(reason: DeviceScanOrigin) {
        requestNotificationRefresh(reason: reason)
    }

    func invalidateNotificationRefreshesForTesting() {
        invalidateNotificationRefreshes()
    }

    private func invalidateNotificationRefreshes() {
        notificationRefreshGeneration += 1
        notificationRefreshCompletionWatermark = notificationRefreshGeneration
        pendingNotificationRefresh = nil
    }

    nonisolated static func readNotificationSnapshot(
        selectedDeviceUID: String?
    ) -> AudioDeviceNotificationSnapshot {
        let enumeration = CoreAudioDeviceHelper.fetchCoreAudioInputDevicesWithIDs()
        let devices = enumeration.devices
        let defaultDeviceID = CoreAudioDeviceHelper.getSystemDefaultInputDeviceID()
        let defaultDeviceUID = defaultDeviceID.flatMap(CoreAudioDeviceHelper.copyDeviceUID)

        let selectedDeviceID: AudioDeviceID? = {
            guard let selectedDeviceUID,
                  devices.contains(where: { $0.uid == selectedDeviceUID }) else {
                return nil
            }
            return enumeration.deviceIDsByUID[selectedDeviceUID]
        }()
        // No connected choice: the automatic pick, which passes over a virtual default
        // (BlackHole, Loopback…) when a physical input is connected (#2408). Keep-warm
        // and the active-device name follow this.
        let automaticPick = AutomaticMicrophonePick.resolve(devices: devices, systemDefaultUID: defaultDeviceUID)
        let automaticOverrideID = automaticPick.pinnedDeviceUID.flatMap { enumeration.deviceIDsByUID[$0] }
        let activeDeviceID = selectedDeviceID ?? automaticOverrideID ?? defaultDeviceID
        let activeDevice = {
            if selectedDeviceID != nil, let selectedDeviceUID {
                return devices.first(where: { $0.uid == selectedDeviceUID })
            }
            if automaticOverrideID != nil, let pinnedUID = automaticPick.pinnedDeviceUID {
                return devices.first(where: { $0.uid == pinnedUID })
            }
            guard let defaultDeviceUID else { return nil }
            return devices.first(where: { $0.uid == defaultDeviceUID })
        }()

        return AudioDeviceNotificationSnapshot(
            devices: devices,
            systemDefaultDeviceUID: defaultDeviceUID,
            selectedDeviceUID: selectedDeviceUID,
            inputVolumeScalar: activeDeviceID.flatMap(CoreAudioDeviceHelper.readInputVolumeScalar),
            activeInputDeviceIdentifier: activeDevice?.uid
                ?? activeDeviceID.flatMap(CoreAudioDeviceHelper.copyDeviceUID),
            activeInputDeviceName: activeDevice?.name
                ?? activeDeviceID.flatMap(CoreAudioDeviceHelper.copyDeviceName)
        )
    }

    private func applyNotificationSnapshot(_ snapshot: AudioDeviceNotificationSnapshot) {
        availableDevices = snapshot.devices
        systemDefaultDeviceUID = snapshot.systemDefaultDeviceUID

        // Do not let an old scan replace metrics that belong to a newer user selection.
        if selectedDevice?.uid == snapshot.selectedDeviceUID {
            let capturedSelectionStillExists = snapshot.selectedDeviceUID.map { selectedUID in
                snapshot.devices.contains(where: { $0.uid == selectedUID })
            } ?? true
            inputVolumeScalar = snapshot.inputVolumeScalar
            activeInputDeviceIdentifier = snapshot.activeInputDeviceIdentifier
            activeInputDeviceName = snapshot.activeInputDeviceName
                ?? (capturedSelectionStillExists ? selectedDevice?.name : nil)
                ?? "audio.device.default".localized
        }

        // Re-check current state. A selected device can change while the detached scan runs.
        if let selected = selectedDevice,
           selected.uid == snapshot.selectedDeviceUID,
           snapshot.devices.contains(where: { $0.uid == selected.uid }) == false {
            AppLogger.audio.warning("Selected microphone UID \(selected.uid, privacy: .public) disappeared - recording from the system default until it returns")
            selectedDevice = nil
            if AppLogger.isErrorLoggingEnabled {
                SentryService.addBreadcrumb(
                    message: "Selected audio device invalidated",
                    category: "audio.devices",
                    level: .warning,
                    data: [
                        "selectedDeviceUID": selected.uid
                    ]
                )
            }
            onSelectedDeviceInvalidated?(selected)
        }

        // The chosen device is back: use it again, no restart needed. The metrics above
        // were read for the default input, so ask for one more scan for the chosen device
        // instead of doing CoreAudio reads here on the main actor.
        if reconnectPreferredDeviceIfPresent(in: snapshot.devices) {
            requestNotificationRefresh(reason: .coreAudioDeviceList)
        }
    }

    /// Select the chosen device again if it is connected and not yet selected.
    /// - Returns: `true` if `selectedDevice` changed.
    private func reconnectPreferredDeviceIfPresent(in devices: [AudioDevice]) -> Bool {
        guard selectedDevice == nil,
              let preferredDevice,
              let device = devices.first(where: { $0.uid == preferredDevice.uid }) else {
            return false
        }
        AppLogger.audio.info("Chosen microphone reconnected - recording from it again")
        if AppLogger.isErrorLoggingEnabled {
            SentryService.addBreadcrumb(
                message: "Chosen audio device reconnected",
                category: "audio.devices",
                data: ["selectedDeviceUID": device.uid]
            )
        }
        selectedDevice = device
        return true
    }

    private func reportNotificationScan(
        _ snapshot: AudioDeviceNotificationSnapshot,
        reason: DeviceScanOrigin,
        durationMs: Int,
        didPublish: Bool
    ) {
        finishDeviceScan(
            reason: reason,
            durationMs: durationMs,
            deviceCount: snapshot.devices.count,
            defaultDeviceUID: snapshot.systemDefaultDeviceUID,
            activeDeviceUID: snapshot.activeInputDeviceIdentifier,
            didPublish: didPublish
        )

        notificationScanReporter?(
            AudioDeviceNotificationScanReport(
                origin: reason,
                durationMs: durationMs,
                didPublish: didPublish
            )
        )
    }

    /// Keep synchronous and notification scans on one telemetry contract.
    private func finishDeviceScan(
        reason: DeviceScanOrigin,
        durationMs: Int,
        deviceCount: Int,
        defaultDeviceUID: String?,
        activeDeviceUID: String?,
        didPublish: Bool? = nil
    ) {
        if AppLogger.isErrorLoggingEnabled,
           reason == .coreAudioDeviceList || reason == .coreAudioDefaultInput {
            var changeData: [String: Any] = [
                "reason": reason.rawValue,
                "deviceCount": deviceCount,
                "defaultDeviceUID": defaultDeviceUID ?? "unknown",
                "activeDeviceUID": activeDeviceUID ?? "unknown"
            ]
            if let didPublish {
                changeData["didPublish"] = didPublish
            }
            SentryService.addBreadcrumb(
                message: "Audio device change detected",
                category: "audio.devices",
                data: changeData
            )
        }

        if durationMs > 250 {
            AppLogger.audio.warning("⚠️ 📱 Device scan (\(reason.rawValue)) finished in \(durationMs)ms · devices=\(deviceCount)")
            if AppLogger.isErrorLoggingEnabled {
                var slowData: [String: Any] = [
                    "reason": reason.rawValue,
                    "durationMs": durationMs,
                    "deviceCount": deviceCount
                ]
                if let didPublish {
                    slowData["didPublish"] = didPublish
                }
                SentryService.addBreadcrumb(
                    message: "Slow audio device scan",
                    category: "audio.devices",
                    level: .warning,
                    data: slowData
                )
            }
        } else {
            AppLogger.audio.debug("📱 Device scan (\(reason.rawValue)) finished in \(durationMs)ms · devices=\(deviceCount)")
        }
    }

    /// Update list of available audio devices
    ///
    /// **What This Does:**
    /// 1. Calls CoreAudioDeviceHelper to enumerate devices
    /// 2. Updates availableDevices array
    /// 3. Refreshes volume metrics for current device
    ///
    /// **When to Call:**
    /// - On app launch
    /// - When device list may have changed (device connected/disconnected)
    /// - When refreshing UI
    func updateAvailableDevices(reason: DeviceScanOrigin = .manual) {
        // A synchronous scan is authoritative over every notification read that started earlier.
        invalidateNotificationRefreshes()
        let scanStart = Date()
        AppLogger.audio.debug("🔍 Scanning audio devices (reason=\(reason.rawValue, privacy: .public))")

        let devices = CoreAudioDeviceHelper.fetchCoreAudioInputDevices()
        availableDevices = devices

        // Update the system default device UID for UI display
        // This lets the pickers label the "Default · <device>" option
        systemDefaultDeviceUID = CoreAudioDeviceHelper.getSystemDefaultInputDeviceUID()

        // If the selected device is no longer available, record from the system default
        // until it returns. The choice itself (`preferredDevice`) is kept.
        if let selected = selectedDevice,
           devices.first(where: { $0.id == selected.id }) == nil {
            AppLogger.audio.warning("Selected microphone UID \(selected.uid, privacy: .public) disappeared - recording from the system default until it returns")
            selectedDevice = nil
            if AppLogger.isErrorLoggingEnabled {
                SentryService.addBreadcrumb(
                    message: "Selected audio device invalidated",
                    category: "audio.devices",
                    level: .warning,
                    data: [
                        "selectedDeviceUID": selected.uid
                    ]
                )
            }

            // Dispatch on the main actor to ensure UI/storage observers mutate state safely.
            if let callback = onSelectedDeviceInvalidated {
                Task { @MainActor in
                    callback(selected)
                }
            }
        }

        _ = reconnectPreferredDeviceIfPresent(in: devices)

        updateInputVolumeMetrics()

        let durationMs = Int(Date().timeIntervalSince(scanStart) * 1000)
        finishDeviceScan(
            reason: reason,
            durationMs: durationMs,
            deviceCount: availableDevices.count,
            defaultDeviceUID: systemDefaultDeviceUID,
            activeDeviceUID: activeInputDeviceIdentifier
        )
    }

    // MARK: - Device Selection

    /// Choose the microphone HyperWhisper records from.
    ///
    /// Saves the choice for HyperWhisper only. It does NOT change the macOS default input,
    /// so other apps keep theirs; recording opens the chosen device directly (see
    /// `MicrophoneCaptureRouting`).
    ///
    /// **Parameters:**
    /// - `device`: The device to use, or nil to follow the macOS default input
    func selectDevice(_ device: AudioDevice?) {
        preferredDevice = device.map { MicrophoneChoice(uid: $0.uid, name: $0.name) }
        selectedDevice = device
        updateInputVolumeMetrics()

        if let device = device {
            AppLogger.audio.info("Selected input device: \(device.name, privacy: .public)")
        } else {
            AppLogger.audio.info("Selected system default input device")
        }
    }

    /// Restore a saved choice at launch (or when onboarding rolls back a preview).
    ///
    /// Unlike `selectDevice`, the choice is kept even when its device is not connected:
    /// `selectedDevice` stays nil (recording uses the default) until it reappears.
    func restorePreferredDevice(_ choice: MicrophoneChoice?) {
        preferredDevice = choice
        selectedDevice = choice.flatMap { choice in
            availableDevices.first(where: { $0.uid == choice.uid })
        }
        updateInputVolumeMetrics()

        if let choice, selectedDevice == nil {
            AppLogger.audio.notice("Saved microphone \(choice.uid, privacy: .public) is not connected - recording from the system default until it returns")
        }
    }

    // MARK: - Volume Metrics

    /// Refresh cached information about the active input device and volume
    ///
    /// **What This Does:**
    /// 1. Determine which device is active (selected or system default)
    /// 2. Read its volume scalar
    /// 3. Read its UID and name
    /// 4. Update published properties
    ///
    /// **When to Call:**
    /// - After device selection changes
    /// - After device enumeration
    /// - Periodically to keep volume metrics fresh
    func updateInputVolumeMetrics() {
        // Determine active device ID: the connected choice, else the automatic pick
        // (a physical stand-in for a virtual default, #2408), else the macOS default.
        let automaticPinnedUID = AutomaticMicrophonePick
            .resolve(devices: availableDevices, systemDefaultUID: systemDefaultDeviceUID)
            .pinnedDeviceUID
        let resolvedDeviceID: AudioDeviceID? = {
            if let selected = selectedDevice,
               let id = CoreAudioDeviceHelper.findAudioDeviceID(byUID: selected.uid) {
                return id
            }
            if let automaticPinnedUID,
               let id = CoreAudioDeviceHelper.findAudioDeviceID(byUID: automaticPinnedUID) {
                return id
            }
            return CoreAudioDeviceHelper.getSystemDefaultInputDeviceID()
        }()

        guard let deviceID = resolvedDeviceID else {
            // No device available
            inputVolumeScalar = nil
            activeInputDeviceIdentifier = nil
            activeInputDeviceName = "audio.device.default".localized
            return
        }

        // Read device properties
        inputVolumeScalar = CoreAudioDeviceHelper.readInputVolumeScalar(for: deviceID)
        activeInputDeviceIdentifier = CoreAudioDeviceHelper.copyDeviceUID(for: deviceID)

        if let name = CoreAudioDeviceHelper.copyDeviceName(for: deviceID) {
            activeInputDeviceName = name
        } else if let selected = selectedDevice {
            activeInputDeviceName = selected.name
        } else {
            activeInputDeviceName = "audio.device.default".localized
        }
    }

    /// Restore input volume to a previously saved value
    ///
    /// **What This Does:**
    /// Restores the microphone input volume to its original level after recording completes.
    /// Called from RecordingLifecycle.stopRecording() when auto-increase mic volume is enabled.
    ///
    /// **Parameters:**
    /// - `volume`: The volume level (0.0 to 1.0) to restore
    /// - `deviceID`: The device whose volume was originally changed. Restoration targets this
    ///   exact device — the system default at stop time may be a different device (failed
    ///   default switch, mid-recording device change), and writing to it would clobber the
    ///   wrong device's volume (issue #235). Falls back to system default if nil.
    func restoreInputVolume(_ volume: Float, deviceID: AudioDeviceID? = nil) {
        guard let deviceID = deviceID ?? CoreAudioDeviceHelper.getSystemDefaultInputDeviceID() else {
            AppLogger.audio.warning("Restore mic volume failed - unable to get system default device ID")
            return
        }

        let success = CoreAudioDeviceHelper.setInputVolumeScalar(for: deviceID, volume: volume)

        if success {
            AppLogger.audio.info("Restored microphone input volume to \(String(format: "%.0f%%", volume * 100), privacy: .public)")
        } else {
            AppLogger.audio.warning("Restore mic volume failed - unable to set volume")
        }
    }
}
