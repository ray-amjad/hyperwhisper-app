//
//  RecordingTranscriptionFlow.swift
//  hyperwhisper
//
//  Created by modularization refactoring
//

import Foundation

// MARK: - Recording Trigger Source

/// Describes what initiated a recording start/stop.
enum RecordingTriggerSource: String {
    case shortcut = "shortcut"
    case uiButton = "ui_button"
    case menu = "menu"
    case onboarding = "onboarding"
    case pushToTalk = "push_to_talk"
    case autoStop = "auto_stop"
    case cancelShortcut = "cancel_shortcut"
    case unknown = "unknown"
}

enum RecordingTextDeliveryPolicy {
    static func shouldSuppress(
        sessionStartedSuppressed: Bool,
        currentlySuppressed: Bool,
        trigger: RecordingTriggerSource
    ) -> Bool {
        sessionStartedSuppressed || currentlySuppressed || trigger == .onboarding
    }
}

// MARK: - Pending-File Retry Identity

/// Identity of one pending-file retry (issue #1276).
///
/// A provider may finish after cancellation. A retry must still own the
/// dialog and be the active retry before it delivers a result.
///
/// `sessionGeneration` is `AppState.transcriptionSessionGeneration` as the
/// retry began. Every flow that takes over the shared state bumps it.
struct PendingRetryIdentity: Equatable {
    let sessionGeneration: UInt64

    /// True when a newer flow has started since this retry began. A superseded
    /// retry writes no shared state when it ends, on success or on failure.
    /// A retry that is cancelled with no newer flow, or that fails on its own,
    /// is NOT superseded and keeps its normal handling.
    func isSuperseded(currentSessionGeneration: UInt64) -> Bool {
        currentSessionGeneration != sessionGeneration
    }
}

/// Coordinates recording with transcription flow
///
/// **Purpose:**
/// Orchestrates the complete workflow from recording start to transcription completion:
/// - Toggle recording logic with race condition protection
/// - Recording start preflight checks (permissions, API keys, licenses, storage)
/// - Application context capture for AI post-processing
/// - Transcription orchestration with error handling
/// - Smart paste with file tag processing
/// - Power activity management
/// - User messaging and error alerts
///
/// **Race Condition Protection:**
/// Uses Task cancellation to prevent multiple simultaneous recordings:
/// ```
/// User presses shortcut → Start recording
///         ↓
/// User quickly presses again → Cancel previous task
///         ↓
/// New task starts → Only one recording active
/// ```
///
/// **Preflight Checks (handleStartRecording):**
/// 1. Check transcription manager is ready (not busy)
/// 2. Verify license allows recording (trial daily limit)
/// 3. Ensure recordings folder is accessible
/// 4. Validate API keys for selected mode
/// 5. Check cloud provider health
/// 6. Request microphone permission
/// 7. Capture frontmost app context (for auto-paste)
/// 8. Begin power activity (prevent App Nap)
///
/// **Transcription Flow (handleStopRecordingWithTranscription):**
/// 1. Stop recording and get audio file
/// 2. Wait for file to be ready (readiness probe)
/// 3. If cancelled: clean up and return
/// 4. Create processing transcript in Core Data
/// 5. Update state to "transcribing"
/// 6. Perform transcription via TranscriptionPipeline
/// 7. Record usage for trial users (daily limit)
/// 8. Update transcript with results
/// 9. Handle auto-paste or keep dialog open
/// 11. End power activity
///
/// **Error Handling:**
/// - Network outage: Silent failure (no alert)
/// - Streaming interrupted: Keep partial text
/// - Generic errors: Show alert with message
/// - License limit exceeded: Show upgrade prompt
/// - Missing API keys: Show key prompt
/// - Provider health failures: Block with message
/// - Microphone in use: Friendly error message
///
/// **Thread Safety:**
/// All methods run on main actor for UI consistency.
@MainActor
class RecordingTranscriptionFlow {

    // MARK: - Static State

    /// Whether cancel shortcut handler has been registered (app lifetime)
    /// We register the handler only once to prevent accumulation
    static var cancelShortcutHandlerRegistered = false

    // MARK: - Dependencies

    weak var transcriptionPipeline: TranscriptionPipeline?
    weak var settingsManager: SettingsManager?
    weak var appState: AppState?
    weak var licenseManager: LicenseManager?
    weak var providerHealthManager: CloudProviderHealthManager?

    let recordingLifecycle: RecordingLifecycle
    let autoPasteHandler: AutoPasteHandler
    let powerActivityManager: PowerActivityManager
    let permissionManager: MicrophonePermissionManager
    let vadProcessingService = VADProcessingService()

    /// Safety timer that auto-stops recordings after the max recording duration.
    var recordingMaxDurationTimer: Timer?

    // MARK: - State Properties

    /// Task for current toggle operation (cancellable for race condition fix)
    var toggleTask: Task<Void, Never>?

    /// Only set while a pending-file retry is running, not while Retry is offered.
    var activePendingRetry: PendingRetryIdentity?

    /// Correlation ID for the current recording attempt (start → stop/failure).
    var currentRecordingAttemptId: String?

    /// Source that initiated the current recording attempt.
    var currentRecordingTriggerSource: RecordingTriggerSource = .unknown

    /// Captures delivery suppression at recording start. This remains fixed for
    /// the session so dismissing onboarding before transcription completes
    /// cannot release queued text into another app.
    var sessionStartedWithTextDeliverySuppressed = false

    /// PID of app that was frontmost before recording (for auto-paste)
    var previousFrontmostPID: pid_t?

    /// Bundle ID of app that was frontmost (for smart file paths)
    var previousFrontmostBundleID: String?

    /// Application context captured before recording (for AI formatting)
    var capturedApplicationContext: ApplicationContext?

    /// Keep the stop exclusive until the recorder finishes, even when the
    /// user confirms cancellation while the file is being finalized.
    enum StopState {
        case idle, inProgress, cancelled

<<<<<<< HEAD
        func checkCancellation() throws {
            if self == .cancelled { throw CancellationError() }
        }
    }

    var stopState = StopState.idle
    var isStopInProgress: Bool { stopState != .idle }
=======
    /// Set when the user cancels while a stop is in progress. Task
    /// cancellation alone misses it: an auto-stop does not run in `toggleTask`,
    /// and the pipeline's task may already be done (#3115).
    var isStopCancelled = false

    /// The stop flow's last look before it transcribes, and before it pastes.
    func throwIfStopCancelled() throws {
        if isStopCancelled || Task.isCancelled { throw CancellationError() }
    }
>>>>>>> origin/percy/fix-3115-macos-cancel-ptt

    // MARK: - Initialization

    init(
        recordingLifecycle: RecordingLifecycle,
        autoPasteHandler: AutoPasteHandler,
        powerActivityManager: PowerActivityManager,
        permissionManager: MicrophonePermissionManager
    ) {
        self.recordingLifecycle = recordingLifecycle
        self.autoPasteHandler = autoPasteHandler
        self.powerActivityManager = powerActivityManager
        self.permissionManager = permissionManager

        recordingLifecycle.onCaptureLost = { [weak self] in
            Task { @MainActor in
                await self?.handleRecordingCaptureLost()
            }
        }
    }

    /// Configure with dependencies after initialization
    func configure(
        transcriptionPipeline: TranscriptionPipeline?,
        settingsManager: SettingsManager?,
        appState: AppState?,
        licenseManager: LicenseManager?,
        providerHealthManager: CloudProviderHealthManager?
    ) {
        self.transcriptionPipeline = transcriptionPipeline
        self.settingsManager = settingsManager
        self.appState = appState
        self.licenseManager = licenseManager
        self.providerHealthManager = providerHealthManager
    }

    var activeSessionModeName: String {
        appState?.currentSessionModeName ?? "Default"
    }

    var activeSessionModeId: String {
        appState?.currentSessionModeId ?? ""
    }

    func setActiveSessionMode(id: String, name: String) {
        appState?.beginActiveSessionMode(id: id, name: name)
    }

    func clearActiveSessionMode() {
        appState?.clearActiveSessionMode()
    }
}
