//
//  AudioRecordingManager.swift
//  hyperwhisper
//
//  Created by Rehman Amjad on 16/08/2025.
//  Refactored to modular architecture on 2025-10-19.
//
//  AUDIO RECORDING MANAGER (ORCHESTRATOR)
//  This class coordinates all audio recording functionality through specialized sub-managers.
//  It maintains the same public API as before, but now delegates to focused components.
//
//  **Architecture:**
//  ```
//  AudioRecordingManager (orchestrator)
//    ├── MicrophonePermissionManager    - Permission state and requests
//    ├── AudioDeviceManager             - Device enumeration and selection
//    ├── RecordingLifecycle             - Start/stop recording logic
//    ├── RecordingSessionManager        - Core Data session tracking
//    ├── CrashRecoveryManager           - Orphaned recording recovery
//    ├── RecordingTranscriptionFlow       - Recording + transcription flow
//    ├── AutoPasteHandler               - Smart paste with file tags
//    ├── SimpleRecorder                 - AVAudioRecorder-based capture (16kHz mono)
//    ├── MicrophoneKeepWarmManager      - Idle mic keep-warm session for low-latency start
//    ├── AudioFileConverter             - WAV to M4A conversion
//    └── PowerActivityManager           - App Nap prevention
//  ```
//
//  **Benefits of This Architecture:**
//  - **Maintainability**: Each component has a single, focused responsibility
//  - **Testability**: Individual components can be unit tested in isolation
//  - **Reusability**: Components can be used by other managers if needed
//  - **Readability**: Shorter files with clear purpose and boundaries
//
//  **Public API Preservation:**
//  All @Published properties and public methods remain unchanged.
//  Views continue to work without modification.
//
//  **Thread Safety:**
//  All methods run on main actor for UI consistency and Core Data safety.

import Foundation
import AVFoundation
import Combine
import SwiftUI
import CoreData
import AppKit
import KeyboardShortcuts

// MARK: - Audio Recording Manager (Orchestrator)

/// Main orchestrator for audio recording operations
/// @MainActor ensures UI updates happen on the main thread
@MainActor
class AudioRecordingManager: NSObject, ObservableObject {

    /// Shared threshold for low input volume warnings (system slider 0-1)
    static let lowInputVolumeWarningThreshold: Float = 0.25

    // MARK: - Published Properties (UI Binding)

    /// Current recording status
    /// Updated by RecordingLifecycle via Combine bindings
    @Published var isRecording: Bool = false

    // MARK: - Live Metrics (Isolated for Performance)

    /// Dedicated metrics object for high-frequency UI updates (audioLevel, recordingDuration).
    /// Views needing real-time audio data should observe this instead of AudioRecordingManager.
    ///
    /// **Why This Exists:**
    /// SwiftUI invalidates ALL views observing an ObservableObject when ANY @Published
    /// property changes. By moving 30 FPS audioLevel updates to a separate object, we prevent
    /// MainAppView and HistoryView from re-evaluating during recording, which was causing
    /// the RecordingDialog waveform to lag.
    let liveMetrics = RecordingLiveMetrics()

    /// Current audio input level (0.0 to 1.0) for UI visualization.
    /// Computed getter for backward compatibility - reads from liveMetrics.
    /// Views should observe `liveMetrics` directly for reactive updates.
    var audioLevel: Float { liveMetrics.audioLevel }

    /// Available audio input devices (microphones)
    /// Updated by AudioDeviceManager when system devices change
    @Published var availableDevices: [AudioDevice] = []

    /// Currently selected audio input device
    /// When changed, device manager updates volume metrics
    // This mirrors AudioDeviceManager. Selection changes must go through selectDevice(_:),
    // where the device manager reads metrics once. A didSet here would repeat synchronous
    // CoreAudio reads when Combine mirrors an invalidated device during a route change.
    @Published var selectedDevice: AudioDevice? = nil

    /// HyperWhisper's saved microphone choice, kept while its device is unplugged
    /// (`nil` = "Default", follow the macOS default input). Mirrors
    /// `AudioDeviceManager.preferredDevice`. The Settings picker and the menu-bar
    /// Microphone menu both read this and write through `selectDevice(_:)`, so a change
    /// in one shows in the other at once.
    @Published private(set) var preferredMicrophone: MicrophoneChoice?

    /// Current system input volume slider value (0.0 - 1.0)
    /// Read by AudioDeviceManager from CoreAudio APIs
    @Published var inputVolumeScalar: Float?

    /// Human-readable name of the active input device
    /// Updated by AudioDeviceManager during device enumeration
    @Published var activeInputDeviceName: String = "audio.device.default".localized

    /// Identifier for the active input device (used for dismissing warnings)
    /// Updated by AudioDeviceManager alongside device name
    @Published var activeInputDeviceIdentifier: String?

    /// UID of the system's default input device
    /// Used to label the "Default · <device>" option in the microphone pickers
    @Published var systemDefaultDeviceUID: String?

    /// Duration of current recording in seconds.
    /// Computed getter for backward compatibility - reads from liveMetrics.
    /// Views should observe `liveMetrics` directly for reactive updates.
    var recordingDuration: TimeInterval { liveMetrics.recordingDuration }

    /// Whether microphone permission has been granted
    /// Updated by MicrophonePermissionManager
    @Published var hasMicrophonePermission: Bool = false

    /// Whether to show the permission denied alert
    /// Set by MicrophonePermissionManager when permission is denied
    @Published var showPermissionDeniedAlert: Bool = false

    /// Error message if something goes wrong
    /// Set by various managers when errors occur
    @Published var errorMessage: String?

    /// Last recording URL for retry functionality
    /// Updated by RecordingLifecycle after each recording
    @Published var lastRecordingURL: URL?

    /// Live input level (0.0–1.0) for the onboarding microphone step's meter.
    ///
    /// **Why a separate signal from `audioLevel`:**
    /// `audioLevel`/`liveMetrics` only publish while an actual recording is in
    /// flight. The onboarding "Set up your microphone" screen needs a level
    /// preview *without* starting a real recording, so it runs a dedicated,
    /// short-lived metering session (see `startInputLevelPreview()`), publishing
    /// here. Kept off `liveMetrics` because this drives a single, isolated screen.
    @Published var idleInputLevel: Float = 0

    /// True while the Settings → Sound microphone `Test` is running (its button reads
    /// `Stop`). Cleared when the test times out, is stopped, or a recording starts.
    @Published private(set) var isMicrophoneTestRunning = false

    // MARK: - Dependencies (Weak References)

    /// Reference to transcription manager for handling transcription after recording
    /// Weak to avoid retain cycle (TranscriptionPipeline may reference this)
    weak var transcriptionPipeline: TranscriptionPipeline?

    /// Reference to settings manager for accessing user preferences
    /// Weak to avoid retain cycle (injected from app root)
    weak var settingsManager: SettingsManager?

    /// Reference to provider health monitor for cloud readiness gating
    /// Weak to avoid retain cycle (shared singleton)
    weak var providerHealthManager: CloudProviderHealthManager?

    /// Reference to app state for UI coordination
    /// Weak to avoid retain cycle (app-wide state)
    weak var appState: AppState?

    /// Reference to license manager for usage tracking and limits
    /// Weak to avoid retain cycle (shared singleton)
    weak var licenseManager: LicenseManager?

    // MARK: - Sub-Managers (Strong References)

    /// Handles microphone permission checks and requests
    private let permissionManager = MicrophonePermissionManager()

    /// Manages audio device enumeration and selection
    private let deviceManager = AudioDeviceManager()

    /// Handles Core Data recording session lifecycle
    private let sessionManager = RecordingSessionManager()

    /// Handles recovery of incomplete recordings from crashes
    private let recoveryManager: CrashRecoveryManager

    /// Coordinates recording start/stop with audio engine
    private let lifecycleManager: RecordingLifecycle

    /// Coordinates recording toggle with transcription flow
    private let recordingTranscriptionFlow: RecordingTranscriptionFlow

    /// Handles smart paste with file tag processing
    private let autoPasteHandler = AutoPasteHandler()

    /// Simple audio recorder using AVAudioRecorder at 16kHz mono
    private let simpleRecorder = SimpleRecorder()

    /// Keeps the microphone input warm between recordings to reduce startup latency
    private let keepWarmManager = MicrophoneKeepWarmManager()

    /// Handles WAV to M4A conversion
    private let audioFileConverter = AudioFileConverter()

    /// Prevents App Nap during recording/transcription
    private let powerManager = PowerActivityManager()

    /// Manages audio environment (system volume, media players) during recording
    private let audioSessionManager = AudioSessionManager.shared

    // MARK: - Private Cancellables for Combine Bindings

    /// Store subscriptions to prevent deallocation
    private var cancellables = Set<AnyCancellable>()

    /// Lightweight metering recorder for the input-level preview (onboarding and the
    /// Settings microphone test). Never produces a file: an `AVAudioRecorder` writing to
    /// /dev/null on the default input, or a meter-only `DeviceAudioRecorder` on the
    /// chosen microphone.
    private var inputLevelPreviewRecorder: (any LiveAudioRecording)?

    /// Bumped by every preview start and stop, so a chosen-device preview that is still
    /// opening off the main actor knows it was superseded and discards itself.
    private var inputLevelPreviewGeneration = 0

    /// Ends the Settings microphone test after its duration.
    private var microphoneTestTimeoutTask: Task<Void, Never>?

    /// Polling task that samples `inputLevelPreviewRecorder` at ~30 FPS.
    private var inputLevelPreviewTask: Task<Void, Never>?

    /// Serial queue for the preview's blocking meter read, so a stuck AudioQueue
    /// lock never freezes the main thread (same fix as `SimpleRecorder`, #1104).
    private let inputLevelPreviewMeterQueue = DispatchQueue(
        label: "com.hyperwhisper.input-level-preview.meter",
        qos: .userInitiated
    )

    /// True while a preview meter read is pending; a tick that finds it set is
    /// skipped. Not cleared by a stop: a stuck read is still stuck.
    private var inputLevelPreviewReadInFlight = false
    
    /// Observer for UserDefaults changes
    private var defaultsObserver: NSObjectProtocol?

    /// Watches the keepMicrophoneWarm setting off the main actor (#1648)
    private var keepWarmDefaultsObserver: KeepWarmDefaultsObserver?

    /// Observer for Accessibility permission grants, used to re-arm Push to Talk
    private var accessibilityObserver: NSObjectProtocol?

    /// True while we have a wait queued on `AccessibilityHelper`'s shared
    /// permission poll. Keeps a re-run of `setupPushToTalk()` from queueing a
    /// second completion (each call also restarts the shared deadline).
    private var isAwaitingAccessibilityPermission = false

    /// Set when a Push to Talk reconfiguration is requested while a recording is
    /// in flight. Tearing down the active `BareModifierKeyMonitor` mid-recording
    /// would orphan a latched (double-tap locked) session and leave the user
    /// unable to stop it via the modifier, so we defer the reconfigure until the
    /// recording finishes and the monitor is safely idle.
    private var needsPushToTalkReconfigure = false

    // MARK: - Initialization

    /// Initialize the orchestrator and all sub-managers
    ///
    /// **What This Does:**
    /// 1. Creates all sub-manager instances with proper dependency injection
    /// 2. Sets up Combine bindings to mirror sub-manager state to published properties
    /// 3. Checks initial microphone permission status
    ///
    /// **Architecture:**
    /// Sub-managers are created with dependencies passed via constructors or configure() methods.
    /// This allows for clean dependency injection and testability.
    override init() {
        // STEP 1: Create sub-managers with dependencies
        // Some managers need references to other managers, so we create them in dependency order

        // RecoveryManager needs audioFileConverter for CAF to M4A conversion
        self.recoveryManager = CrashRecoveryManager(audioFileConverter: audioFileConverter)

        // RecordingLifecycle needs multiple dependencies
        self.lifecycleManager = RecordingLifecycle(
            simpleRecorder: simpleRecorder,
            audioFileConverter: audioFileConverter,
            deviceManager: deviceManager,
            sessionManager: sessionManager,
            audioSessionManager: audioSessionManager
        )

        // RecordingTranscriptionFlow needs most dependencies
        self.recordingTranscriptionFlow = RecordingTranscriptionFlow(
            recordingLifecycle: lifecycleManager,
            autoPasteHandler: autoPasteHandler,
            powerActivityManager: powerManager,
            permissionManager: permissionManager
        )

        super.init()

        // STEP 2: Set up Combine bindings to mirror sub-manager state
        // This ensures our @Published properties stay in sync with sub-manager state
        setupStateBindings()

        // STEP 3: Check initial microphone permission
        permissionManager.checkMicrophonePermission()

        AppLogger.audio.info("AudioRecordingManager initialized with modular architecture")
    }

    /// Deinitialize and clean up resources
    deinit {
        // Cancel shortcut is managed by RecordingTranscriptionFlow
        // No cleanup needed here since shortcut handler is static
        if let observer = defaultsObserver {
            NotificationCenter.default.removeObserver(observer)
        }
        keepWarmDefaultsObserver?.invalidate()
        if let observer = accessibilityObserver {
            NotificationCenter.default.removeObserver(observer)
        }
        keepWarmManager.setEnabled(false)

        AppLogger.audio.info("AudioRecordingManager deinitialized")
    }

    // MARK: - Configuration

    /// Configure with external dependencies
    ///
    /// **What This Does:**
    /// Injects weak dependencies (transcriptionPipeline, settingsManager, etc.) into
    /// sub-managers that need them. Called after initialization by the app.
    ///
    /// **When to Call:**
    /// During app startup after all managers are created but before any recording.
    ///
    /// **Parameters:**
    /// - `transcriptionPipeline`: Manager for transcribing audio files
    /// - `settingsManager`: Manager for user preferences and configuration
    /// - `providerHealthManager`: Monitor for cloud provider availability
    /// - `appState`: Central app state for UI coordination
    /// - `licenseManager`: Manager for license validation and usage tracking
    func configure(
        transcriptionPipeline: TranscriptionPipeline?,
        settingsManager: SettingsManager?,
        providerHealthManager: CloudProviderHealthManager?,
        appState: AppState?,
        licenseManager: LicenseManager?
    ) {
        // Store weak references
        self.transcriptionPipeline = transcriptionPipeline
        self.settingsManager = settingsManager
        self.providerHealthManager = providerHealthManager
        self.appState = appState
        self.licenseManager = licenseManager

        // Pass dependencies to sub-managers that need them
        lifecycleManager.configure(settingsManager: settingsManager)
        recoveryManager.configure(settingsManager: settingsManager)
        autoPasteHandler.configure(settingsManager: settingsManager)

        recordingTranscriptionFlow.configure(
            transcriptionPipeline: transcriptionPipeline,
            settingsManager: settingsManager,
            appState: appState,
            licenseManager: licenseManager,
            providerHealthManager: providerHealthManager
        )

        // The chosen microphone disappearing (Bluetooth off, USB unplugged) does NOT clear
        // the saved choice: recording uses the default meanwhile, and the device manager
        // selects the chosen device again when it reappears.
        deviceManager.onSelectedDeviceInvalidated = { lostDevice in
            AppLogger.audio.notice("Chosen microphone \(lostDevice.uid, privacy: .public) disconnected - keeping the choice, recording from the default until it returns")
        }

        // Update available devices on launch
        updateAvailableDevices(reason: .initialBootstrap)

        // MICROPHONE RESTORATION: restore the saved choice, connected or not. A choice whose
        // device is missing is kept (shown as "<name> (not connected)") and used again as
        // soon as the device appears. `selectedMicrophoneId` has always held the CoreAudio
        // UID, so choices saved by earlier builds restore unchanged.
        if let savedId = settingsManager?.selectedMicrophoneId, !savedId.isEmpty {
            let savedName = settingsManager?.selectedMicrophoneName ?? ""
            switch MicrophoneResolution.resolve(savedUID: savedId, savedName: savedName, devices: availableDevices) {
            case .chosen(let device):
                AppLogger.audio.info("Restoring saved microphone selection on launch: \(device.name, privacy: .public)")
                deviceManager.restorePreferredDevice(MicrophoneChoice(uid: device.uid, name: device.name))
                // Backfill the name for choices saved before names were stored.
                if savedName != device.name {
                    settingsManager?.selectedMicrophoneName = device.name
                }
            case .chosenNotConnected(let choice):
                AppLogger.audio.notice("Saved microphone not connected on launch, keeping the choice: \(savedId, privacy: .public)")
                deviceManager.restorePreferredDevice(choice)
            case .systemDefault:
                break
            }
        }

        // Setup Push to Talk
        setupPushToTalkObserver()
        setupPushToTalk()
        // The one launch-time read of keepMicrophoneWarm stays on the main
        // actor, as before. Every later change arrives through the off-main
        // observer, seeded with this value (HYPERWHISPER-10D, #1648).
        let keepWarmEnabled = settingsManager?.keepMicrophoneWarm ?? false
        setupKeepWarmObserver(initialValue: keepWarmEnabled)
        syncKeepWarmConfiguration(enabled: keepWarmEnabled)

        AppLogger.audio.info("AudioRecordingManager configured with dependencies")
    }

    // MARK: - Push to Talk Configuration

    private func setupPushToTalkObserver() {
        // Remove existing observer if any
        if let observer = defaultsObserver {
            NotificationCenter.default.removeObserver(observer)
        }
        
        // Observe shortcut changes notification
        defaultsObserver = NotificationCenter.default.addObserver(
            forName: .shortcutDidChange,
            object: nil,
            queue: .main
        ) { [weak self] _ in
            Task { @MainActor in
                self?.setupPushToTalk()
            }
        }

        // ACCESSIBILITY RE-ARM:
        // The bare-modifier CGEvent tap is only installed when Accessibility
        // permission is already granted (see setupPushToTalk()). Nothing else
        // re-runs that setup after a mid-session grant — configure() runs once
        // per launch and no permission change posts .shortcutDidChange — so
        // without this observer Push to Talk stays dead until the next launch.
        // Re-running setupPushToTalk() is safe: it defers while `isRecording`
        // and `customPushToTalkHandlersConfigured` blocks duplicate handlers.
        // The trigger for this notification is armed in setupPushToTalk() —
        // see waitForAccessibilityPermissionIfNeeded().
        if let observer = accessibilityObserver {
            NotificationCenter.default.removeObserver(observer)
        }

        accessibilityObserver = NotificationCenter.default.addObserver(
            forName: .accessibilityPermissionGranted,
            object: nil,
            queue: .main
        ) { [weak self] _ in
            Task { @MainActor in
                AppLogger.audio.info("Accessibility permission granted — re-arming Push to Talk")
                self?.setupPushToTalk()
            }
        }
    }

    /// Watches keepMicrophoneWarm without touching the main actor on a
    /// defaults write (HYPERWHISPER-10D, #1648). The observer reads the key on
    /// a background queue and calls back on the main actor only when the value
    /// changed, so an unrelated key's write does no main-actor work.
    private func setupKeepWarmObserver(initialValue: Bool) {
        keepWarmDefaultsObserver?.invalidate()

        let observer = KeepWarmDefaultsObserver(initialValue: initialValue) { [weak self] enabled in
            self?.syncKeepWarmConfiguration(enabled: enabled)
        }
        observer.start()
        keepWarmDefaultsObserver = observer
    }

    /// Applies the keep-warm setting. `enabled` is passed in, never read here,
    /// so this main-actor method makes no UserDefaults read.
    private func syncKeepWarmConfiguration(enabled: Bool) {
        keepWarmManager.updateActiveInputDevice(uid: activeInputDeviceIdentifier, name: activeInputDeviceName)
        keepWarmManager.setPermissionGranted(hasMicrophonePermission)
        keepWarmManager.setEnabled(enabled)
    }

    /// DUPLICATE HANDLER PREVENTION:
    /// The KeyboardShortcuts library APPENDS handlers instead of replacing them.
    /// `setupPushToTalk()` re-runs on every `.shortcutDidChange`, so without this
    /// guard the custom-shortcut branch would register a fresh `onKeyDown`/`onKeyUp`
    /// pair each time the binding changes, stacking N callbacks per press and racing
    /// duplicate start/stop attempts. The handlers resolve the current binding and
    /// state lazily at dispatch time, so registering them once is sufficient.
    /// (Mirrors `hotkeysConfigured` in hyperwhisperApp and
    /// `cancelShortcutHandlerRegistered` in RecordingTranscriptionFlow.)
    private static var customPushToTalkHandlersConfigured = false

    /// Whether another shortcut uses the saved push-to-talk combo, which
    /// Settings allows while the combo is not in use. The library registers a
    /// combo once for all its names, so disabling it would disable that one too.
    private var pushToTalkComboIsShared: Bool {
        guard let combo = KeyboardShortcuts.getShortcut(for: .pushToTalk) else { return false }
        return KeyboardShortcuts.Name.allCases.contains {
            // The library can report a shared combo as registered through PTT
            // itself. Cancel has no active handler while idle.
            if $0 == .cancelRecording, (appState?.recordingState ?? .idle) == .idle { return false }
            return $0 != .pushToTalk && KeyboardShortcuts.isEnabled(for: $0)
                && KeyboardShortcuts.getShortcut(for: $0) == combo
        }
    }

    /// Configure Push to Talk monitors based on current settings
    public func setupPushToTalk() {
        guard let settingsManager = settingsManager else { return }

        // Never tear down the monitor while a recording is in flight. `stop()`
        // invalidates the event tap and resets state to `.idle`, which orphans a
        // latched (double-tap locked) recording — the user would no longer be
        // able to stop it via the modifier. Defer the reconfigure until the
        // recording finishes; it is reapplied from the recording-end binding
        // once the monitor is safely idle.
        if isRecording {
            AppLogger.audio.info("Deferring Push to Talk reconfigure — recording in progress")
            needsPushToTalkReconfigure = true
            return
        }

        // A start still waiting to record goes: its key's release can no longer
        // arrive once the key is reconfigured below (#3117).
        recordingTranscriptionFlow.abandonPendingPushToTalkStart()

        let rightCommandToggle = KeyboardShortcuts.Name.toggleUsesRightCommand
        // An imported conflict must never run both actions for one key.
        let pushToTalkMode: PushToTalkMode = rightCommandToggle && settingsManager.pushToTalkMode == .rightCommand
            ? .disabled : settingsManager.pushToTalkMode
        AppLogger.audio.debug("Configuring Push to Talk for mode: \(pushToTalkMode.rawValue)")

        // Stop existing monitoring (both bare modifier and ensure clean slate)
        BareModifierKeyMonitor.shared.stop()
        
        if rightCommandToggle {
            KeyboardShortcuts.disable(.toggleRecordingWithTranscription)
            if AccessibilityHelper.shared.hasAccessibilityPermission() {
                BareModifierKeyMonitor.shared.onRightCommandTap = { [weak self] in
                    guard KeyboardShortcuts.isEnabled else { return }
                    self?.toggleRecordingFromShortcut()
                }
                // Bare PTT modes start this same tap below.
                if pushToTalkMode == .disabled || pushToTalkMode == .custom {
                    BareModifierKeyMonitor.shared.start(mode: nil)
                }
            } else {
                waitForAccessibilityPermissionIfNeeded()
            }
        } else {
            KeyboardShortcuts.enable(.toggleRecordingWithTranscription)
        }

        // Configure double press behavior
        // Combo modes (FN+Control, FN+Option) don't support double-press-to-lock —
        // a quick press-and-release should silently exit, not start recording.
        let isComboMode = pushToTalkMode == .fnControl || pushToTalkMode == .fnOption
        BareModifierKeyMonitor.shared.doublePressEnabled = isComboMode ? false : settingsManager.pushToTalkDoublePressEnabled

        // The custom combo is a system-wide hotkey: hold it only in custom mode (#3235).
        if pushToTalkMode == .custom {
            KeyboardShortcuts.enable(.pushToTalk)
        } else if !pushToTalkComboIsShared {
            KeyboardShortcuts.disable(.pushToTalk)
        }

        if pushToTalkMode == .disabled {
            AppLogger.audio.debug("📴 Push to Talk is disabled")
        } else if pushToTalkMode != .custom {
            // BARE MODIFIER MODE (single key or combo)

            if AccessibilityHelper.shared.hasAccessibilityPermission() {
                BareModifierKeyMonitor.shared.onModifierDown = { [weak self] in
                    Task { @MainActor in
                        guard let self = self else { return }
                        self.transcriptionPipeline?.prewarmCloudConnectionIfActive()
                        if self.appState?.isToggleRecordingShortcutHeld == true {
                            AppLogger.ui.debug("🚫 Bare modifier pressed but toggle shortcut is held - ignoring")
                            return
                        }

                        // CRITICAL GUARD: Prevent Push to Talk from interfering with existing recordings
                        // If recording is already active (started by toggle shortcut or other means),
                        // reset the PTT monitor to prevent its timers from interfering.
                        if self.isRecording {
                            AppLogger.ui.debug("🚫 Bare modifier pressed but already recording - resetting monitor")
                            BareModifierKeyMonitor.shared.resetToIdle()
                            return
                        }

                        // SENTRY BREADCRUMB: Track PTT start callback
                        SentryService.addBreadcrumb(
                            message: "PTT onModifierDown callback - starting recording",
                            category: "ptt.callback",
                            data: [
                                "mode": pushToTalkMode.rawValue,
                                "isRecording": self.isRecording
                            ]
                        )

                        AppLogger.ui.debug("⌨️ Bare modifier \(pushToTalkMode.rawValue) start signal received - starting recording")
                        self.startPushToTalkRecording()
                    }
                }

                BareModifierKeyMonitor.shared.onModifierUp = { [weak self] in
                    Task { @MainActor in
                        guard let self = self else { return }
                        if self.appState?.isToggleRecordingShortcutHeld == true {
                            AppLogger.ui.debug("🚫 Bare modifier stop signal while toggle shortcut held - ignoring")
                            return
                        }
                        // Only stop if we're actually recording
                        guard self.isRecording else {
                            AppLogger.ui.debug("🚫 Bare modifier stop signal but not recording - abandoning any pending start")
                            self.recordingTranscriptionFlow.abandonPendingPushToTalkStart()
                            return
                        }

                        // SENTRY BREADCRUMB: Track PTT stop callback
                        SentryService.addBreadcrumb(
                            message: "PTT onModifierUp callback - stopping recording",
                            category: "ptt.callback",
                            data: [
                                "mode": pushToTalkMode.rawValue,
                                "isRecording": self.isRecording,
                                "recordingDuration": self.recordingDuration
                            ]
                        )

                        AppLogger.ui.debug("⌨️ Bare modifier \(pushToTalkMode.rawValue) stop signal received")
                        self.stopPushToTalkRecordingWithTranscription()
                    }
                }

                BareModifierKeyMonitor.shared.onInterferenceDetected = { [weak self] in
                    Task { @MainActor in
                        guard let self = self else { return }
                        if self.appState?.isToggleRecordingShortcutHeld == true {
                            AppLogger.ui.debug("🚫 Bare modifier interference ignored - toggle shortcut active")
                            return
                        }
                        AppLogger.ui.debug("⚠️ Other key pressed while modifier held - cancelling recording")
                        if self.isRecording {
                            self.stopPushToTalkRecordingWithoutTranscription()
                        } else {
                            self.recordingTranscriptionFlow.abandonPendingPushToTalkStart()
                        }
                    }
                }

                switch pushToTalkMode {
                case .fnControl: BareModifierKeyMonitor.shared.start(combo: [.fn, .control])
                case .fnOption: BareModifierKeyMonitor.shared.start(combo: [.fn, .leftOption])
                case .fn: BareModifierKeyMonitor.shared.start(mode: .fn)
                case .control: BareModifierKeyMonitor.shared.start(mode: .control)
                case .leftOption: BareModifierKeyMonitor.shared.start(mode: .leftOption)
                case .rightOption: BareModifierKeyMonitor.shared.start(mode: .rightOption)
                case .rightCommand: BareModifierKeyMonitor.shared.start(mode: .rightCommand)
                case .disabled, .custom: return
                }
                AppLogger.ui.debug("✅ Bare modifier monitor started for \(pushToTalkMode.rawValue)")
            } else {
                AppLogger.ui.warning("🚫 Bare modifier mode selected but Accessibility permission not granted")
                waitForAccessibilityPermissionIfNeeded()
            }
        } else if pushToTalkMode == .custom {
            // CUSTOM SHORTCUT MODE
            AppLogger.ui.debug("⌨️ Push to Talk set to custom shortcut mode")

            // Register the custom-shortcut handlers only once. The KeyboardShortcuts
            // library appends (does not replace) handlers, and `setupPushToTalk()`
            // re-runs on every `.shortcutDidChange`; re-registering here would stack
            // duplicate start/stop callbacks. The closures look up the current
            // `.pushToTalk` binding at dispatch time, so a single registration
            // continues to work after the user edits the shortcut.
            guard !Self.customPushToTalkHandlersConfigured else {
                AppLogger.ui.debug("🔧 Custom Push to Talk handlers already configured, skipping duplicate setup")
                return
            }
            Self.customPushToTalkHandlersConfigured = true

            KeyboardShortcuts.onKeyDown(for: .pushToTalk) { [weak self] in
                Task { @MainActor in
                    // A combo shared with another shortcut still arrives here (#3235).
                    guard let self = self, self.settingsManager?.pushToTalkMode == .custom else { return }
                    self.transcriptionPipeline?.prewarmCloudConnectionIfActive()
                    if self.appState?.isToggleRecordingShortcutHeld == true {
                        AppLogger.ui.debug("🚫 Push to Talk pressed while toggle shortcut held - ignoring")
                        return
                    }
                    if self.isRecording {
                        AppLogger.ui.debug("🚫 Push to Talk pressed but already recording - ignoring")
                        return
                    }

                    AppLogger.ui.debug("⌨️ Push to Talk (custom) pressed - starting recording")
                    self.startPushToTalkRecording()
                }
            }

            KeyboardShortcuts.onKeyUp(for: .pushToTalk) { [weak self] in
                Task { @MainActor in
                    guard let self = self else { return }
                    // Mode changed since: only a recording this key still holds ends here.
                    guard self.settingsManager?.pushToTalkMode == .custom || self.needsPushToTalkReconfigure else { return }

                    if !self.isRecording {
                        AppLogger.ui.debug("🚫 Push to Talk released but not recording - abandoning any pending start")
                        self.recordingTranscriptionFlow.abandonPendingPushToTalkStart()
                        return
                    }

                    AppLogger.ui.debug("⌨️ Push to Talk (custom) released")

                    // Minimum duration check is now handled universally in RecordingTranscriptionFlow
                    // (1.0 second minimum). Just stop and let the coordinator handle short recordings.
                    AppLogger.ui.info("⌨️ Push to Talk (custom) released - stopping recording (\(String(format: "%.2f", self.recordingDuration))s)")
                    self.stopPushToTalkRecordingWithTranscription()
                }
            }
        }
    }

    /// Arm a window-independent trigger for the `.accessibilityPermissionGranted`
    /// observer above.
    ///
    /// WINDOW-INDEPENDENT RE-ARM TRIGGER:
    /// That notification is posted from exactly one place —
    /// `AccessibilityHelper.finishPermissionPolling` — reachable only through
    /// `waitForAccessibilityPermission`, whose other callers (HomeView's "Open
    /// Settings" button, OnboardingView) both live inside the main `WindowGroup`.
    /// On a login-item launch there is no window: nothing polls, nothing posts,
    /// and bare-modifier Push to Talk would stay dead for the whole session even
    /// after the user grants Accessibility in System Settings. Starting the same
    /// shared poll from here gives the observer a trigger that needs no window.
    ///
    /// Not a permanent poller: the helper's loop stops the moment permission is
    /// granted and otherwise gives up at its own 10-minute deadline, and
    /// concurrent callers share the one loop rather than stacking timer chains.
    private func waitForAccessibilityPermissionIfNeeded() {
        guard !isAwaitingAccessibilityPermission else { return }
        isAwaitingAccessibilityPermission = true

        AppLogger.audio.info("Waiting for an Accessibility grant to arm Push to Talk")
        AccessibilityHelper.shared.waitForAccessibilityPermission { [weak self] granted in
            Task { @MainActor in
                self?.isAwaitingAccessibilityPermission = false
                // The grant path is handled by the .accessibilityPermissionGranted
                // observer, which this poll is what posts.
                if !granted {
                    AppLogger.audio.info("Accessibility wait ended without a grant — Push to Talk stays unarmed until it is granted and re-selected")
                }
            }
        }
    }

    // MARK: - State Binding Setup

    /// Set up Combine bindings to mirror sub-manager state to published properties
    ///
    /// **What This Does:**
    /// Creates subscriptions that automatically sync sub-manager @Published properties
    /// to this orchestrator's @Published properties. This ensures:
    /// 1. Views can bind to AudioRecordingManager properties (stable API)
    /// 2. Updates from sub-managers propagate to UI automatically
    /// 3. No manual state synchronization needed
    ///
    /// **Why This Pattern:**
    /// Allows sub-managers to be independent while maintaining a single source of truth
    /// for UI binding. Views don't need to know about sub-manager existence.
    private func setupStateBindings() {
        // Mirror recording lifecycle state
        lifecycleManager.$isRecording
            .assign(to: &$isRecording)

        // RECORDING END CLEANUP:
        // When recording ends (for any reason), reset the PTT monitor to idle.
        // This ensures the monitor doesn't have stale state that could interfere
        // with the next recording session.
        lifecycleManager.$isRecording
            .sink { [weak self] isRecording in
                guard !isRecording else { return }
                BareModifierKeyMonitor.shared.resetToIdle()

                // Apply any Push to Talk reconfiguration that was deferred because
                // a recording was in flight. The monitor is now idle, so rebuilding
                // it is safe.
                if self?.needsPushToTalkReconfigure == true {
                    self?.needsPushToTalkReconfigure = false
                    self?.setupPushToTalk()
                }
            }
            .store(in: &cancellables)

        lifecycleManager.$isRecording
            .sink { [weak self] isRecording in
                guard let self else { return }
                if isRecording {
                    // Never let the onboarding metering preview contend with a
                    // real recording — tear it down the moment one begins.
                    self.stopInputLevelPreview()
                    self.keepWarmManager.suspendForActiveRecording()
                } else {
                    self.keepWarmManager.resumeAfterRecording()
                }
            }
            .store(in: &cancellables)

        // PERFORMANCE FIX: Bind high-frequency metrics to isolated liveMetrics object
        // instead of AudioRecordingManager's @Published properties.
        // This prevents MainAppView and HistoryView from re-evaluating at 30 FPS during recording.
        lifecycleManager.$audioLevel
            .assign(to: \.audioLevel, on: liveMetrics)
            .store(in: &cancellables)

        lifecycleManager.$recordingDuration
            .assign(to: \.recordingDuration, on: liveMetrics)
            .store(in: &cancellables)

        // #2411: live "mic hears nothing" warning, batch and streaming.
        lifecycleManager.$isMicrophoneSilent
            .removeDuplicates()
            .assign(to: \.isMicrophoneSilent, on: liveMetrics)
            .store(in: &cancellables)

        // Mirror last recording URL
        lifecycleManager.$lastRecordingURL
            .assign(to: &$lastRecordingURL)

        // Mirror permission state
        permissionManager.$hasMicrophonePermission
            .assign(to: &$hasMicrophonePermission)

        permissionManager.$showPermissionDeniedAlert
            .assign(to: &$showPermissionDeniedAlert)

        permissionManager.$errorMessage
            .map { $0.isEmpty ? nil : $0 }
            .assign(to: &$errorMessage)

        // Mirror device manager state
        deviceManager.$availableDevices
            .assign(to: &$availableDevices)

        deviceManager.$selectedDevice
            .assign(to: &$selectedDevice)

        deviceManager.$preferredDevice
            .assign(to: &$preferredMicrophone)

        deviceManager.$inputVolumeScalar
            .assign(to: &$inputVolumeScalar)

        deviceManager.$activeInputDeviceName
            .assign(to: &$activeInputDeviceName)

        deviceManager.$activeInputDeviceIdentifier
            .assign(to: &$activeInputDeviceIdentifier)

        deviceManager.$systemDefaultDeviceUID
            .assign(to: &$systemDefaultDeviceUID)

        // Sync lifecycle manager's permission state from permission manager
        permissionManager.$hasMicrophonePermission
            .sink { [weak self] hasPermission in
                self?.lifecycleManager.hasMicrophonePermission = hasPermission
                self?.keepWarmManager.setPermissionGranted(hasPermission)
            }
            .store(in: &cancellables)

        deviceManager.$activeInputDeviceIdentifier
            .combineLatest(deviceManager.$activeInputDeviceName)
            .sink { [weak self] identifier, name in
                self?.keepWarmManager.updateActiveInputDevice(uid: identifier, name: name)
            }
            .store(in: &cancellables)
    }

    // MARK: - Public API: Recording Control

    /// Toggle recording with automatic transcription
    ///
    /// **What This Does:**
    /// Starts or stops recording based on current state, then transcribes the result.
    /// Delegates to RecordingTranscriptionFlow which handles the complete flow.
    ///
    /// **Recording Flow:**
    /// 1. Start: Preflight checks → capture context → start recording → show dialog
    /// 2. Stop: Stop recording → wait for file → transcribe → auto-paste → close dialog
    ///
    /// **Race Condition Protection:**
    /// Uses Task cancellation to prevent multiple simultaneous recordings.
    /// See RecordingTranscriptionFlow for implementation details.
    ///
    /// **Parameters:**
    /// - `mode`: Optional transcription mode ID to use (nil = use selected mode)
    /// - `stopOnly`: If true, only stops recording (doesn't start a new one)
    /// - `trigger`: Source of the user/system action that initiated the toggle
    ///
    /// **When to Call:**
    /// From keyboard shortcut handlers or UI buttons
    func toggleRecordingWithTranscription(
        mode: String? = nil,
        stopOnly: Bool = false,
        trigger: RecordingTriggerSource = .unknown
    ) {
        recordingTranscriptionFlow.toggleRecordingWithTranscription(
            mode: mode,
            stopOnly: stopOnly,
            trigger: trigger
        )
    }

    /// DEBOUNCE MECHANISM: Track last toggle time to prevent rapid shortcut presses
    /// Problem: Users pressing shortcuts rapidly (within 300ms) could trigger multiple
    /// recording sessions before the first one initializes, causing file conflicts
    /// Solution: Ignore toggle requests that come within 300ms of the previous one
    private static var lastToggleTime: Date?
    private static let debounceInterval: TimeInterval = 0.3 // 300ms between toggles

    /// Entry point for both Carbon shortcuts and bare Right Command.
    /// Simply toggles recording on/off - works regardless of how recording was started.
    func toggleRecordingFromShortcut(trigger: RecordingTriggerSource = .shortcut) {
        let now = Date()
        if let last = Self.lastToggleTime, now.timeIntervalSince(last) < Self.debounceInterval { return }
        Self.lastToggleTime = now
        toggleRecordingWithTranscription(trigger: trigger)
    }

    /// Stop recording and return the recorded audio file
    ///
    /// **What This Does:**
    /// Stops the current recording session and returns the file URL and duration.
    /// This is a direct pass-through to RecordingLifecycle.stopRecording().
    ///
    /// **Recording Stop Flow:**
    /// 1. Removes audio tap to stop capturing buffers
    /// 2. Stops and resets audio engine
    /// 3. Closes raw audio file to flush buffers
    /// 4. Converts CAF to M4A AAC
    /// 5. Updates RecordingSession with final details
    /// 6. Restores previous system default input device
    /// 7. Returns final M4A URL and duration
    ///
    /// **Returns:**
    /// Optional tuple of (url: final M4A URL, duration: recording length in seconds)
    /// Returns nil if not currently recording
    ///
    /// **When to Call:**
    /// - From UI "Stop" button (without transcription)
    /// - When manually stopping without triggering transcription flow
    /// - For testing or custom recording workflows
    ///
    /// **Note:**
    /// For normal recording with transcription, use toggleRecordingWithTranscription() instead.
    /// This method is for cases where you need the recording file without transcription.
    ///
    /// **Returns:**
    /// Optional tuple containing:
    /// - `url`: Final audio file URL (M4A or WAV)
    /// - `duration`: Recording length in seconds
    /// - `conversionWarning`: Optional warning message if compression failed
    func stopRecording() async -> (url: URL?, duration: TimeInterval, conversionWarning: String?)? {
        guard let result = await lifecycleManager.stopRecording() else {
            return nil
        }

        return (
            url: result.url,
            duration: result.duration,
            conversionWarning: result.conversionWarning
        )
    }

    /// Handle cancel shortcut to abort current recording
    ///
    /// **What This Does:**
    /// Cancels the current recording/transcription without saving or transcribing.
    /// This is a direct pass-through to RecordingTranscriptionFlow.handleCancelShortcut().
    ///
    /// **Cancel Flow:**
    /// 1. Cancels any in-progress toggle task
    /// 2. Stops recording if active
    /// 3. Discards audio file
    /// 4. Cleans up UI state
    /// 5. Does NOT trigger transcription
    ///
    /// **When to Call:**
    /// - When user presses cancel keyboard shortcut (Escape)
    /// - When user clicks "Cancel" button in recording dialog
    /// - When aborting a recording due to error
    ///
    /// **UI Behavior:**
    /// Recording dialog closes immediately without transcribing.
    func handleCancelShortcut() {
        recordingTranscriptionFlow.handleCancelShortcut()
    }

    /// Retry transcription for a previously recorded file that failed before transcription
    /// - Parameter pickedMode: the mode picked in the recording dialog after the
    ///   recording's own mode was deleted (#1617); `nil` uses the session's mode.
    func retryTranscriptionFromPendingFile(with pickedMode: PendingRetryModeChoice? = nil) {
        recordingTranscriptionFlow.retryPendingFile(with: pickedMode)
    }

    // MARK: - Public API: Push to Talk

    /// Start recording for Push to Talk feature
    ///
    /// **What This Does:**
    /// Initiates audio recording when Push to Talk key is pressed.
    /// Uses the current selected mode for transcription.
    /// This is similar to toggleRecordingWithTranscription but only starts recording.
    ///
    /// **When to Call:**
    /// - When Push to Talk key is pressed (onKeyDown)
    /// - RecordingDialog will appear automatically showing waveform visualization
    ///
    /// **Note:**
    /// The actual recording file is created immediately and the recording dialog appears.
    /// When the key is released, call either stopPushToTalkRecordingWithTranscription() or
    /// stopPushToTalkRecordingWithoutTranscription() depending on duration validation.
    func startPushToTalkRecording() {
        toggleRecordingWithTranscription(trigger: .pushToTalk)
    }

    /// Stop recording and transcribe (used when recording meets minimum duration)
    ///
    /// **What This Does:**
    /// Stops recording and initiates transcription of the audio.
    ///
    /// **Push to Talk Flow:**
    /// 1. Stop recording
    /// 2. Create processing transcript
    /// 3. Send to transcription provider
    /// 4. Display results in recording dialog
    /// 5. Auto-paste if enabled
    ///
    /// **When to Call:**
    /// - When Push to Talk key is released AND recording is active
    func stopPushToTalkRecordingWithTranscription() {
        // Stop recording and transcribe using the standard toggle flow
        toggleRecordingWithTranscription(trigger: .pushToTalk)
    }

    /// Stop recording without transcribing (used when recording is too short or cancelled)
    ///
    /// **What This Does:**
    /// Cancels the recording without transcribing it.
    ///
    /// **Push to Talk Flow:**
    /// 1. Stop recording
    /// 2. Discard audio file without saving
    /// 3. Close recording dialog
    ///
    /// **When to Call:**
    /// - When recording should be discarded (too short, interference detected, etc.)
    func stopPushToTalkRecordingWithoutTranscription() {
        handleCancelShortcut()
    }

    // MARK: - Public API: Device Management

    /// Update the list of available audio input devices
    ///
    /// **What This Does:**
    /// Queries CoreAudio for all input devices and updates availableDevices.
    /// Automatically called on app launch and when devices change.
    ///
    /// **When to Call:**
    /// - During app initialization
    /// - When user plugs/unplugs audio devices
    /// - When refreshing device list in settings
    func updateAvailableDevices(reason: AudioDeviceManager.DeviceScanOrigin = .manual) {
        deviceManager.updateAvailableDevices(reason: reason)
    }

    /// Choose the microphone HyperWhisper records from.
    ///
    /// **What This Does:**
    /// Saves the choice (UID and name) for HyperWhisper only — the macOS default input is
    /// NOT changed, so other apps keep theirs. The next recording, the level preview
    /// and keep-warm open the chosen device directly.
    ///
    /// **Parameters:**
    /// - `device`: The device to use (nil = follow the macOS default input)
    ///
    /// **When to Call:**
    /// From the Settings → Sound picker, the menu-bar Microphone menu and onboarding.
    func selectDevice(_ device: AudioDevice?) {
        deviceManager.selectDevice(device)
        settingsManager?.selectedMicrophoneId = device?.uid ?? ""
        settingsManager?.selectedMicrophoneName = device?.name ?? ""
    }

    /// Restore a saved choice by UID, keeping it even when its device is not connected.
    /// Onboarding uses this to roll a previewed choice back to the one saved before.
    func restoreMicrophoneChoice(uid: String?) {
        guard let uid, !uid.isEmpty else {
            selectDevice(nil)
            return
        }
        let savedName = settingsManager?.selectedMicrophoneId == uid
            ? (settingsManager?.selectedMicrophoneName ?? "")
            : ""
        let resolution = MicrophoneResolution.resolve(savedUID: uid, savedName: savedName, devices: availableDevices)
        let choice: MicrophoneChoice
        switch resolution {
        case .chosen(let device):
            choice = MicrophoneChoice(uid: device.uid, name: device.name)
        case .chosenNotConnected(let missing):
            choice = missing
        case .systemDefault:
            selectDevice(nil)
            return
        }
        deviceManager.restorePreferredDevice(choice)
        settingsManager?.selectedMicrophoneId = choice.uid
        settingsManager?.selectedMicrophoneName = choice.name
    }

    // MARK: - Public API: Input-Level Preview (Onboarding, Settings Test)

    /// Start a lightweight metering session so the onboarding microphone step and the
    /// Settings microphone test can show a live input level **without** starting a
    /// real recording.
    ///
    /// Meters the device HyperWhisper would record from right now: the chosen
    /// microphone when it is connected and is not the macOS default, or the automatic
    /// pick's stand-in for a virtual default (a meter-only `DeviceAudioRecorder`,
    /// opened off the main actor), otherwise the default input
    /// (an `AVAudioRecorder` writing to `/dev/null`). Levels are normalized
    /// (-60…0 dB → 0…1) exactly like `SimpleRecorder.readNormalizedLevel`. Call it again
    /// after changing the device to re-point it.
    ///
    /// No-ops (and releases any prior session) if microphone permission is
    /// missing or a real recording is active — the preview must never contend
    /// with the recording capture path or leak the mic.
    ///
    /// - Returns: `true` if a preview is running or opening.
    @discardableResult
    func startInputLevelPreview() -> Bool {
        // Restart cleanly if already running (e.g. the device changed).
        stopInputLevelPreview()

        guard hasMicrophonePermission else {
            AppLogger.audio.info("Input-level preview skipped — microphone permission not granted")
            return false
        }
        guard !isRecording else {
            AppLogger.audio.info("Input-level preview skipped — a recording is in progress")
            return false
        }

        inputLevelPreviewGeneration &+= 1
        let generation = inputLevelPreviewGeneration

        // Decide from cached state; the device lookup itself happens off the main actor.
        // With no connected choice this is the automatic pick, so a virtual default
        // (BlackHole, Loopback…) is metered only when no physical input exists (#2408).
        // A plan pinned to skip a virtual default never falls back to it: the preview
        // tries the non-virtual inputs in order and otherwise shows no level.
        let resolution = MicrophoneResolution
            .resolve(savedUID: preferredMicrophone?.uid, savedName: nil, devices: availableDevices)
        let plan = MicrophoneCapturePlan.resolve(resolution, devices: availableDevices, systemDefaultUID: systemDefaultDeviceUID)

        guard !plan.deviceUIDs.isEmpty else {
            guard plan.fallsBackToSystemDefault else {
                AppLogger.audio.warning("Input-level preview has no non-virtual microphone to open - not previewing the virtual macOS default input")
                return false
            }
            return startDefaultInputLevelPreview()
        }
        if case .chosen = resolution {} else {
            MicrophoneCaptureRouting.logSkippedVirtualDefault(plan.virtualDefaultSkip)
        }

        let deviceUIDs = plan.deviceUIDs
        let fallsBackToSystemDefault = plan.fallsBackToSystemDefault
        let queue = inputLevelPreviewMeterQueue
        queue.async {
            var opened: DeviceAudioRecorder?
            for uid in deviceUIDs {
                guard let deviceID = CoreAudioDeviceHelper.findAudioDeviceID(byUID: uid) else { continue }
                let recorder = DeviceAudioRecorder(
                    deviceID: deviceID,
                    url: nil,
                    fallbackInputDeviceIDs: {
                        MicrophoneCaptureRouting.fallbackInputDeviceIDs(avoidingVirtualDefault: !fallsBackToSystemDefault)
                    }
                )
                if recorder.record() {
                    opened = recorder
                    break
                }
            }
            let result = opened
            Task { @MainActor [weak self] in
                self?.finishChosenDevicePreviewStart(
                    result,
                    fallsBackToSystemDefault: fallsBackToSystemDefault,
                    generation: generation
                )
            }
        }
        AppLogger.audio.info("Input-level preview opening the chosen microphone")
        return true
    }

    /// Back on the main actor after a chosen-device preview tried to open.
    private func finishChosenDevicePreviewStart(
        _ recorder: DeviceAudioRecorder?,
        fallsBackToSystemDefault: Bool,
        generation: Int
    ) {
        guard generation == inputLevelPreviewGeneration, !isRecording else {
            // Superseded by a stop, a restart or a recording: release it.
            if let recorder {
                let queue = inputLevelPreviewMeterQueue
                queue.async {
                    SimpleRecorder.stopAndReleaseLater(recorder, on: queue, using: SimpleRecorder.defaultRecorderStopper)
                }
            }
            return
        }
        guard let recorder else {
            guard fallsBackToSystemDefault else {
                AppLogger.audio.warning("Input-level preview opened no non-virtual microphone - not previewing the virtual macOS default input")
                stopInputLevelPreview()
                return
            }
            AppLogger.audio.warning("Input-level preview could not open the chosen microphone - previewing the default input")
            if !startDefaultInputLevelPreview() {
                stopInputLevelPreview()
            }
            return
        }
        installInputLevelPreview(recorder)
        AppLogger.audio.info("Input-level preview started on the chosen microphone")
    }

    /// The preview on the macOS default input. Main actor, as it always was.
    private func startDefaultInputLevelPreview() -> Bool {
        let settings: [String: Any] = [
            AVFormatIDKey: Int(kAudioFormatLinearPCM),
            AVSampleRateKey: 16000.0,
            AVNumberOfChannelsKey: 1,
            AVLinearPCMBitDepthKey: 16,
            AVLinearPCMIsFloatKey: false,
            AVLinearPCMIsBigEndianKey: false
        ]

        do {
            let recorder = try AVAudioRecorder(url: URL(fileURLWithPath: "/dev/null"), settings: settings)
            recorder.isMeteringEnabled = true
            guard recorder.record() else {
                AppLogger.audio.warning("Input-level preview recorder failed to start")
                return false
            }
            installInputLevelPreview(recorder)
            AppLogger.audio.info("Input-level preview started")
            return true
        } catch {
            AppLogger.audio.error("Failed to start input-level preview: \(AppLogger.errorSummary(error), privacy: .public)")
            return false
        }
    }

    private func installInputLevelPreview(_ recorder: any LiveAudioRecording) {
        inputLevelPreviewRecorder = recorder
        inputLevelPreviewTask = Task { [weak self] in
            while !Task.isCancelled {
                self?.sampleInputLevelPreview()
                try? await Task.sleep(nanoseconds: 33_000_000) // ~30 FPS
            }
        }
    }

    /// Stop the input-level preview and release the microphone.
    /// Safe to call repeatedly; also invoked when onboarding is dismissed, when the
    /// Settings microphone test ends, and whenever a real recording starts.
    ///
    /// The `stop()` runs on `inputLevelPreviewMeterQueue`, behind any read in
    /// flight, so a read and a stop of the same recorder never overlap and a read
    /// stuck on the AudioQueue lock cannot freeze the main thread here (#1359).
    /// Nothing waits for it: the preview writes no file, so there is nothing to
    /// finalise.
    func stopInputLevelPreview() {
        inputLevelPreviewGeneration &+= 1
        inputLevelPreviewTask?.cancel()
        inputLevelPreviewTask = nil
        if let recorder = inputLevelPreviewRecorder {
            inputLevelPreviewRecorder = nil
            let queue = inputLevelPreviewMeterQueue
            queue.async {
                SimpleRecorder.stopAndReleaseLater(recorder, on: queue, using: SimpleRecorder.defaultRecorderStopper)
            }
        }
        idleInputLevel = 0
        microphoneTestTimeoutTask?.cancel()
        microphoneTestTimeoutTask = nil
        if isMicrophoneTestRunning {
            isMicrophoneTestRunning = false
        }
    }

    /// Sample the preview recorder's level on `inputLevelPreviewMeterQueue` and
    /// publish it here. Uses `SimpleRecorder.readNormalizedLevel` (-60 dB silence
    /// floor, 0 dB ceiling). At most one read in flight; the read holds the
    /// recorder, and a result for a recorder that was stopped or replaced
    /// meanwhile is dropped.
    private func sampleInputLevelPreview() {
        guard !inputLevelPreviewReadInFlight,
              let recorder = inputLevelPreviewRecorder else { return }
        inputLevelPreviewReadInFlight = true
        let queue = inputLevelPreviewMeterQueue
        Task { [weak self] in
            let level = await SimpleRecorder.readLevel(
                from: recorder,
                on: queue,
                using: SimpleRecorder.defaultMeterReader
            )
            guard let self else { return }
            self.inputLevelPreviewReadInFlight = false
            guard self.inputLevelPreviewRecorder === recorder else { return }
            self.idleInputLevel = level
        }
    }

    // MARK: - Public API: Settings Microphone Test

    /// How long the Settings microphone test keeps the microphone open.
    nonisolated static let microphoneTestDuration: TimeInterval = 10

    /// Open the chosen microphone (the default while it is unplugged) for
    /// `duration` seconds and show its level. Starting again restarts the timer.
    ///
    /// Visiting Settings never opens the microphone; only this does. The test stops on
    /// `stopMicrophoneTest()`, after `duration`, or when a recording starts (the
    /// recording-start hook calls `stopInputLevelPreview()`).
    func startMicrophoneTest(duration: TimeInterval = AudioRecordingManager.microphoneTestDuration) {
        guard startInputLevelPreview() else { return }
        isMicrophoneTestRunning = true
        microphoneTestTimeoutTask = Task { [weak self] in
            try? await Task.sleep(nanoseconds: UInt64(duration * 1_000_000_000))
            guard !Task.isCancelled else { return }
            self?.stopMicrophoneTest()
        }
        AppLogger.audio.info("Microphone test started")
    }

    /// End the Settings microphone test, if one is running.
    func stopMicrophoneTest() {
        guard isMicrophoneTestRunning else { return }
        stopInputLevelPreview()
        AppLogger.audio.info("Microphone test stopped")
    }

    // MARK: - Public API: Crash Recovery

    /// Recover incomplete recordings from previous app crashes
    ///
    /// **What This Does:**
    /// Scans Core Data for RecordingSessions with no endTime (crashed during recording).
    /// For each orphaned session:
    /// 1. Validates the CAF file is readable
    /// 2. Converts to M4A
    /// 3. Updates session status to "processing"
    /// 4. Triggers transcription
    ///
    /// **When to Call:**
    /// During app initialization (once per launch)
    ///
    /// **Implementation:**
    /// Delegates to CrashRecoveryManager which handles the recovery flow.
    func recoverOrphanedRecordings() async {
        await recoveryManager.recoverOrphanedRecordings(
            currentSessionID: sessionManager.currentRecordingSession?.id
        )
    }

    // MARK: - Public API: Permission Management

    /// Request microphone permission from the user
    ///
    /// **What This Does:**
    /// Shows the system permission dialog if not yet determined.
    /// Updates hasMicrophonePermission based on user response.
    ///
    /// **Returns:**
    /// true if permission granted, false otherwise
    ///
    /// **When to Call:**
    /// - Before starting first recording
    /// - When user clicks "Grant Permission" in settings
    @discardableResult
    func requestMicrophonePermission() async -> Bool {
        return await permissionManager.requestMicrophonePermission()
    }

    /// Check current microphone permission status without requesting
    ///
    /// **What This Does:**
    /// Queries the authorization status and updates hasMicrophonePermission.
    /// Does NOT show any dialogs.
    ///
    /// **When to Call:**
    /// - During initialization
    /// - When app becomes active (to detect permission changes)
    func checkMicrophonePermission() {
        permissionManager.checkMicrophonePermission()
    }
}

// MARK: - Keep-Warm Defaults Observer (HYPERWHISPER-10D, #1648)

/// Watches `UserDefaults.didChangeNotification` for a change of the
/// `keepMicrophoneWarm` setting, reading it OFF the main actor.
///
/// The old observer hopped to the main actor on every defaults write in the
/// process and read `keepMicrophoneWarm` through `@AppStorage` there. When
/// cfprefsd held its lock, that read froze the app for 10 s
/// (HYPERWHISPER-10D, the same fault as HYPERWHISPER-Y0 / #880).
///
/// Now:
/// - The notification is taken on the posting thread (`queue: nil`) and does
///   no read there, since a write on the main thread posts on the main thread.
///   It only schedules one read on `readQueue`, a serial background queue, so a
///   slow cfprefsd parks that queue and never the main thread.
/// - A burst of writes coalesces: while a read is scheduled but not started,
///   further notifications add nothing. The scheduled read runs after them, so
///   it still sees their values.
/// - The read decodes the value exactly as `@AppStorage(AudioDefaultsKey.keepMicrophoneWarm)`
///   with a default of `false` does.
/// - `onChange` runs on the main actor ONLY when the value differs from the
///   last value seen, so an unrelated key's write does no main-actor work.
///
/// Thread safety: `lastValue`, `readScheduled` and `isInvalidated` are only
/// touched under `lock`. The notification can arrive on any thread, and the
/// read runs on `readQueue`.
final class KeepWarmDefaultsObserver: @unchecked Sendable {

    /// Reads the setting exactly as `@AppStorage(AudioDefaultsKey.keepMicrophoneWarm)`
    /// with a default of `false` does: a stored Bool, else the default.
    static func isKeepMicrophoneWarmEnabled(in defaults: UserDefaults) -> Bool {
        (defaults.object(forKey: AudioDefaultsKey.keepMicrophoneWarm) as? Bool) ?? false
    }

    private let defaults: UserDefaults
    private let notificationCenter: NotificationCenter
    private let readQueue: DispatchQueue
    private let onChange: @MainActor (Bool) -> Void

    private let lock = NSLock()
    /// The last value handed to `onChange` (or the seed). Guarded by `lock`.
    private var lastValue: Bool
    /// True while a read is queued on `readQueue` and has not started yet.
    /// Guarded by `lock`.
    private var readScheduled = false
    /// Set by `invalidate()`. Guarded by `lock`.
    private var isInvalidated = false
    /// The block observer's token. Guarded by `lock`.
    private var token: NSObjectProtocol?

    /// - Parameters:
    ///   - defaults: The store to read, `UserDefaults.standard` in the app (the
    ///     store `@AppStorage` uses). A test passes a private suite.
    ///   - initialValue: The value the caller has already applied, so the
    ///     first notification only calls `onChange` if the setting has moved
    ///     away from it.
    ///   - notificationCenter: Where `UserDefaults.didChangeNotification` is posted.
    ///   - readQueue: A SERIAL queue for the read. Never the main queue.
    ///   - onChange: Called on the main actor with the new value, once per change.
    init(
        defaults: UserDefaults = .standard,
        initialValue: Bool,
        notificationCenter: NotificationCenter = .default,
        readQueue: DispatchQueue = DispatchQueue(
            label: "com.hyperwhisper.keepWarm.settingsRead",
            qos: .utility
        ),
        onChange: @escaping @MainActor (Bool) -> Void
    ) {
        self.defaults = defaults
        self.lastValue = initialValue
        self.notificationCenter = notificationCenter
        self.readQueue = readQueue
        self.onChange = onChange
    }

    deinit {
        invalidate()
    }

    /// Starts observing. Calling it again does nothing.
    func start() {
        lock.lock()
        defer { lock.unlock() }
        guard token == nil, !isInvalidated else { return }
        // object: nil, as before: any defaults instance's write may be the
        // one that changed the key. queue: nil, so the block runs on the
        // posting thread and only schedules the read (see `scheduleRead`).
        token = notificationCenter.addObserver(
            forName: UserDefaults.didChangeNotification,
            object: nil,
            queue: nil
        ) { [weak self] _ in
            self?.scheduleRead()
        }
    }

    /// Stops observing and drops any read still queued. Safe to call more than once.
    func invalidate() {
        lock.lock()
        isInvalidated = true
        let token = self.token
        self.token = nil
        lock.unlock()
        if let token {
            notificationCenter.removeObserver(token)
        }
    }

    private func scheduleRead() {
        lock.lock()
        if isInvalidated || readScheduled {
            lock.unlock()
            return
        }
        readScheduled = true
        lock.unlock()

        readQueue.async { [weak self] in
            self?.readAndDeliverIfChanged()
        }
    }

    /// Runs on `readQueue`.
    private func readAndDeliverIfChanged() {
        // Clear the flag BEFORE the read, so a write that lands during the
        // read schedules one more read and is not lost.
        lock.lock()
        readScheduled = false
        let invalidatedBeforeRead = isInvalidated
        lock.unlock()
        guard !invalidatedBeforeRead else { return }

        // The cfprefsd round trip, off the main actor.
        let value = Self.isKeepMicrophoneWarmEnabled(in: defaults)

        lock.lock()
        let changed = !isInvalidated && value != lastValue
        if changed {
            lastValue = value
        }
        lock.unlock()
        guard changed else { return }

        // The serial read queue hands values out in order, and the main queue
        // runs them in that order, so the last delivered value is the latest.
        let onChange = self.onChange
        DispatchQueue.main.async {
            MainActor.assumeIsolated {
                onChange(value)
            }
        }
    }
}
