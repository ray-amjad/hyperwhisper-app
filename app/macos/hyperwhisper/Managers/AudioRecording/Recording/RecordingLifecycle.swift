//
//  RecordingLifecycle.swift
//  hyperwhisper
//
//  Created by modularization refactoring
//

import Foundation
import AVFoundation
import Combine
import CoreData

/// The kind of input a recording uses (#3131): enums and numbers for a Sentry
/// event, never the device's name.
struct RecordingInputRoute: Equatable, Sendable {
    /// `CoreAudioDeviceHelper.transportTypeString(for:)`: "built_in", "usb", …
    let transport: String
    let sampleRate: Int?
    let channels: Int?

    /// Blocking CoreAudio reads: call it off the main actor.
    ///
    /// - Parameter deviceID: nil = the macOS default input.
    static func read(deviceID: AudioDeviceID?) -> RecordingInputRoute? {
        guard let deviceID = deviceID ?? CoreAudioDeviceHelper.getSystemDefaultInputDeviceID() else { return nil }
        let format = CoreAudioDeviceHelper.copyInputStreamFormat(for: deviceID)
        return RecordingInputRoute(
            transport: CoreAudioDeviceHelper.transportTypeString(for: deviceID) ?? "unknown",
            sampleRate: format.map { Int($0.sampleRate) },
            channels: format.map { Int($0.channels) }
        )
    }
}

/// Manages core recording start/stop lifecycle
///
/// **Purpose:**
/// Coordinates the complete recording flow from start to finish:
/// - SimpleRecorder-based audio capture (AVAudioRecorder)
/// - Audio level monitoring for visualization
/// - M4A conversion after recording stops (if file exceeds 25MB)
/// - File management and cleanup
/// - Duration tracking with timer
///
/// **Recording Architecture:**
/// ```
/// Start → SimpleRecorder (AVAudioRecorder) → write 16kHz mono WAV
///   ↓
/// Recording... (WAV written to .incomplete_<sessionID>.wav)
///   ↓
/// Stop → SimpleRecorder.stop() → convert to M4A if large → cleanup
///   ↓
/// Return final audio URL + duration
/// ```
///
/// **Crash Recovery Integration:**
/// - Uses session-tagged temp files: `.incomplete_<sessionID>.wav`
/// - Stores file path in RecordingSession after the startup transaction finishes
/// - If app crashes, CrashRecoveryManager finds incomplete sessions
/// - Converts recovered WAV files to M4A and triggers transcription
///
/// **Dependencies:**
/// - SimpleRecorder: AVAudioRecorder-based audio capture at 16kHz mono
/// - AudioFileConverter: WAV to M4A conversion
/// - AudioDeviceManager: Device selection and restoration
/// - RecordingSessionManager: Core Data session tracking
///
/// **Thread Safety:**
/// All methods run on main actor for UI consistency and Core Data safety.
@MainActor
class RecordingLifecycle {

    // MARK: - Dependencies

    private let simpleRecorder: SimpleRecorder

    /// Audio file converter for format conversions
    /// Internal access for RecordingTranscriptionFlow's M4A conversion of large trimmed files
    /// nonisolated(unsafe) because this is a let constant assigned once in init — allows nonisolated methods to access it without an actor hop
    nonisolated(unsafe) internal let audioFileConverter: AudioFileConverter

    // Internal access for cleanup operations
    internal let deviceManager: AudioDeviceManager
    internal let sessionManager: RecordingSessionManager

    /// Manages audio environment (system volume, media players) during recording
    private let audioSessionManager: AudioSessionManager

    private weak var settingsManager: SettingsManager?

    // MARK: - State Properties

    /// Current recording state
    @Published var isRecording = false

    /// Real-time audio level (0.0 to 1.0) for visualization
    @Published var audioLevel: Float = 0

    /// Recording duration in seconds (updated by timer)
    @Published var recordingDuration: TimeInterval = 0

    /// Last successfully recorded file (for retry)
    @Published var lastRecordingURL: URL?

    /// True while the live "mic hears nothing" warning should show (#2411):
    /// capture has run 2 s and no block has peaked at -60 dBFS or above yet.
    /// See `beginSilentMicrophoneWatch()`.
    @Published private(set) var isMicrophoneSilent = false

    // MARK: - File References

    /// Temporary raw PCM file (CAF format)
    private var rawURL: URL?

    /// Final output file (M4A format)
    private var finalURL: URL?

    // MARK: - Recording State

    /// Recording start timestamp
    private var recordingStartTime: Date?

    /// Timer for updating duration display
    private var recordingTimer: Timer?

    /// The #2411 rule for the recording that is capturing now.
    private var silentMicWatcher = SilentMicrophoneWatcher()

    /// Ticks `silentMicWatcher`, so the warning also fires when no audio arrives.
    private var silentMicTimer: Timer?

    /// Microphone permission status
    var hasMicrophonePermission: Bool = false

    /// Saved audio environment state for restoration after recording
    /// Stores original system volume and paused media players
    private var recordingAudioEnvironmentState: AudioEnvironmentState?

    /// Whether this recording muffled other audio (Muffle Audio mode)
    private var recordingMuffledAudio = false

    /// Bumped each time a recording goes live and each time one stops, so a
    /// delayed media-control apply can tell whether its recording is still live.
    private var recordingGeneration: UInt64 = 0

    /// The delayed media-control apply (after the start chime), if one is pending.
    private var pendingMediaControlTask: Task<Void, Never>?

    /// Original microphone input volume for restoration after recording
    /// Used by the "Automatically increase microphone volume" feature.
    /// Stores the volume level (0.0 to 1.0) before it was increased to max.
    private var originalMicVolume: Float?

    /// AudioDeviceID whose volume was increased, captured alongside `originalMicVolume`.
    /// Restoration must target this exact device — the system default at stop time can
    /// differ (failed default switch, mid-recording device change), which would write
    /// the saved volume to the wrong device (issue #235).
    private var originalMicVolumeDeviceID: AudioDeviceID?

    /// Whether `restoreMicVolume()` is still to come for a boosted recording. The
    /// boost runs on its own and can finish after a quick stop.
    private var micBoostAwaitsRestore = false

    /// HYPERWHISPER-EX: set when the fire-and-forget mic auto-boost task
    /// (`startMicBoost`) fails via `setInputVolumeScalar`. The
    /// recording proceeds at unboosted (possibly too-quiet) gain in that case,
    /// which downstream can get misclassified as `TranscriptionError.noSpeechDetected`
    /// instead of a capture-quality issue. Callers check this right after a
    /// no-speech result to distinguish "user didn't speak" from "we couldn't
    /// boost the mic". Reset at the start of every recording.
    private(set) var lastMicBoostFailed = false

    /// #1359: true when the last `stopRecording()` returned nil because
    /// `SimpleRecorder.stopRecording()` timed out, so the WAV was never
    /// finalised. The caller shows the recording-failed error and does not
    /// transcribe. The WAV and its session row are left for `CrashRecoveryManager`.
    /// Reset at the start of every `stopRecording()`.
    private(set) var lastStopTimedOut = false

    /// The input route of the live recording, for the stop-timeout event (#3131).
    /// Nil until `readInputRoute(deviceID:)` has answered.
    private var inputRoute: RecordingInputRoute?

    /// Whether the macOS default input changed since the live recording started
    /// (#3131), and the subscription that watches for it.
    private var defaultInputChanged = false
    private var defaultInputObserver: AnyCancellable?

    /// Called on the main actor when the live recorder lost its input device and
    /// could not continue on any other (see `SimpleRecorder.onCaptureLost`).
    var onCaptureLost: (() -> Void)?

    /// Recordings directory URL from the shared resolver.
    private var recordingsDirectory: URL {
        RecordingsDirectory.resolve(configuredPath: settingsManager?.recordingsFolder)
    }

    // MARK: - Initialization

    init(
        simpleRecorder: SimpleRecorder,
        audioFileConverter: AudioFileConverter,
        deviceManager: AudioDeviceManager,
        sessionManager: RecordingSessionManager,
        audioSessionManager: AudioSessionManager
    ) {
        self.simpleRecorder = simpleRecorder
        self.audioFileConverter = audioFileConverter
        self.deviceManager = deviceManager
        self.sessionManager = sessionManager
        self.audioSessionManager = audioSessionManager

        // Bind SimpleRecorder's audioLevel to our published property
        simpleRecorder.$audioLevel
            .assign(to: &$audioLevel)

        simpleRecorder.onCaptureLost = { [weak self] in
            self?.onCaptureLost?()
        }

        // Batch capture's block peaks feed the silent-mic warning (#2411).
        simpleRecorder.onInputPeakDbfs = { [weak self] peakDbfs in
            self?.observeInputPeak(dbfs: peakDbfs)
        }
    }

    /// Configure with settings manager after initialization
    func configure(settingsManager: SettingsManager?) {
        self.settingsManager = settingsManager
    }

    // MARK: - Media Control

    /// Apply media control settings (mute audio or pause media).
    /// Called AFTER recording starts and AFTER the start sound plays,
    /// so the sound remains audible.
    ///
    /// With a `delay` (the start chime), the apply runs from a task this class
    /// owns. `stopRecording()` cancels that task, and the apply re-checks that
    /// the recording it was scheduled for is still the live one, so a quick
    /// push-to-talk tap that stops inside the delay never mutes or muffles
    /// other audio after the recording has already ended.
    func applyMediaControl(after delay: Duration? = nil) {
        pendingMediaControlTask?.cancel()
        pendingMediaControlTask = nil

        let generation = recordingGeneration
        guard let delay else {
            applyMediaControlIfLive(generation: generation)
            return
        }
        pendingMediaControlTask = Task { [weak self] in
            try? await Task.sleep(for: delay)
            guard !Task.isCancelled, let self else { return }
            self.pendingMediaControlTask = nil
            self.applyMediaControlIfLive(generation: generation)
        }
    }

    private func applyMediaControlIfLive(generation: UInt64) {
        guard isRecording, generation == recordingGeneration else {
            AppLogger.audio.debug("Media control skipped: the recording it was scheduled for has ended")
            return
        }
        let mediaControlMode = settingsManager?.audio.mediaControlMode ?? .off
        switch mediaControlMode {
        case .off:
            AppLogger.audio.debug("Media control mode: off - no audio changes")
        case .muteAudio:
            // Never prepare twice: a second save would record the muted volume as the original.
            guard recordingAudioEnvironmentState == nil else { return }
            let audioEnvironmentState = audioSessionManager.prepareAudioEnvironment()
            if audioEnvironmentState != nil {
                self.recordingAudioEnvironmentState = audioEnvironmentState
                AppLogger.audio.info("Audio environment prepared (muted) for recording")
            } else {
                AppLogger.audio.warning("Failed to mute audio environment, continuing recording")
            }
        case .muffleAudio:
            guard !recordingMuffledAudio else { return }
            audioSessionManager.startMuffle()
            recordingMuffledAudio = true
        }
    }

    // MARK: - Recording Control

    /// Start recording audio with live level metering
    ///
    /// **What This Does:**
    /// 1. Validates permissions and prepares recordings folder
    /// 2. Clears stale file references from previous recordings
    /// 3. Stops any existing recording
    /// 4. Applies selected audio input device
    /// 5. Creates AVAudioEngine with validated hardware format and prepares file URLs
    /// 6. Creates RecordingSession in Core Data
    /// 7. Installs tap for audio writing and level monitoring
    /// 8. Starts engine and duration timer
    /// 9. Returns final M4A URL (created after conversion)
    ///
    /// **Architecture:**
    /// AVAudioEngine → tap() → write raw PCM + audio level → stop() → convert to m4a
    ///
    /// **File Collision Fix:**
    /// Always clears file references to ensure each recording has unique URLs
    /// based on current timestamp. Prevents the readiness probe from watching stale files.
    ///
    /// **Hardware Format Validation:**
    /// Some audio interfaces report invalid formats (sampleRate = 0) on first query.
    /// If detected, we reset and retry with a new engine instance.
    ///
    /// **Crash Recovery:**
    /// Uses session-tagged temp file: `.incomplete_<sessionID>.caf`
    /// Stores path in RecordingSession immediately for recovery after crash.
    ///
    /// **Returns:**
    /// `.started` once the recorder is live — `finalURL` then holds the URL the audio
    /// will end up at — or `.superseded` when a newer start took ownership of the
    /// recorder while this one was suspended in CoreAudio.
    ///
    /// **`.superseded` is neither success nor failure and the caller must treat it as a
    /// third case.** This attempt installed nothing and its WAV is already deleted, so a
    /// superseded start must not show recording UI and must not persist a session.
    ///
    /// **How `rawURL`/`finalURL` are kept describing the winner.** Not by convention —
    /// this used to be asserted in three doc comments and enforced nowhere, and the
    /// `await` between the URL writes and the ticket meant a losing attempt could
    /// publish its URLs over the winner's, or nil them out from under
    /// `persistSessionForActiveRecording()`. They are now written in STEP 7 only, in
    /// the same uninterrupted main-actor region as `isRecording = true`, and only by an
    /// attempt whose recorder start came back `.started`. A loser has nothing to undo
    /// because it never wrote anything, and STEP 2's clear is skipped while a recording
    /// is live for the same reason.
    ///
    /// **Throws:**
    /// - `AudioError.noPermission`: No microphone permission
    /// - `AudioError.permissionDenied`: Can't access recordings folder
    /// - `AudioError.invalidHardwareFormat`: Audio interface format error
    /// - `AudioError.fileCreationFailed`: Can't create audio file
    /// - `AudioError.noMicrophoneAvailable`: No input device after the retry schedule
    func startRecording() async throws -> RecorderStartOutcome {
        // STEP 1: Prepare environment
        // Ensure recordings folder is accessible before starting
        if let settings = settingsManager {
            let storageSpan = SentryService.startSpan(operation: "audio.storage", description: "prepare recordings folder")
            let ready = await settings.prepareRecordingsFolderIfNeededAsync()
            SentryService.finishSpan(storageSpan, status: ready ? .ok : .internalError)
            if !ready {
                // Try recovery prompt with manual selection as fallback
                let chose = await settings.presentStorageRecoveryPrompt()
                if !chose {
                    throw AudioError.permissionDenied(reason: "recording.error.documentsAccess".localized)
                }
            }
        }

        // STEP 2: FILE COLLISION FIX
        // Clear stale file references from previous recordings
        // Problem: If a new recording starts before the previous one fully completes,
        // the readiness probe could inspect the wrong file
        // Solution: Clear these references so each recording session gets fresh, unique
        // file URLs based on current timestamp
        //
        // GUARDED ON `isRecording`, WHICH IS NOT COSMETIC. When it is true these URLs
        // belong to a recording that is live right now, and STEP 3 immediately below is
        // about to stop it — which needs them to finalise the audio. Clearing them
        // unconditionally also nilled `rawURL` out from under a concurrent start's
        // `persistSessionForActiveRecording()`, whose `guard let rawURL` then wrote no
        // session row at all for a recording the UI was showing as live. Whoever owns
        // the URLs clears them: `stopRecording()` and `cleanupFailedStartArtifacts()`.
        if !isRecording {
            self.finalURL = nil
            self.rawURL = nil
        }
        self.lastMicBoostFailed = false

        // STEP 3: Stop any existing recording
        if isRecording {
            _ = await stopRecording()
            try await Task.sleep(nanoseconds: 100_000_000) // 0.1 seconds
        }

        // STEP 3.5: Verify audio input devices exist before attempting to record.
        // This avoids the misleading "recording too short" path on machines with no
        // connected microphone or other usable input device.
        //
        // CoreAudio can transiently report 0 input devices during audio route changes
        // (Bluetooth disconnect, USB audio removal, AirPods reconnect, wake-from-sleep,
        // etc.) even on Macs with built-in microphones. Retry with exponential backoff
        // before giving up — real "no microphone" machines return instantly; transient
        // route changes typically recover within ~1–2 s but can take longer on wake.
        //
        // History: Original fix (HYPERWHISPER-NF, 7 users) used 2×250ms = 500ms total —
        // too short. Regressed on v2.33.1 to 9 users. Extending to ~3.2s total with
        // per-attempt breadcrumbs so we can see recovery patterns in Sentry. The
        // schedule now lives in `RecordingStartBackoff` so a unit test can pin it;
        // read that type's doc comment before changing anything here.
        //
        // Each probe runs off the main actor (HYPERWHISPER-F7): device enumeration is
        // 3+N synchronous mach_msg round trips to coreaudiod, and a route change is
        // precisely when the daemon is slowest to answer — which is also precisely
        // when this loop runs. Up to 7 of those on the main thread was a hang.
        let deviceRetryDelaysMs: [UInt64] = RecordingStartBackoff.inputDeviceRetryDelaysMs
        let deviceRetryStart = Date()
        var inputDevices = await offMainActor { CoreAudioDeviceHelper.fetchCoreAudioInputDevices() }
        if inputDevices.isEmpty {
            for (index, delayMs) in deviceRetryDelaysMs.enumerated() {
                let attempt = index + 1
                AppLogger.audio.warning("No audio input devices on attempt \(attempt, privacy: .public) - retrying in \(delayMs, privacy: .public)ms")
                try await Task.sleep(nanoseconds: delayMs * 1_000_000)
                inputDevices = await offMainActor { CoreAudioDeviceHelper.fetchCoreAudioInputDevices() }
                if !inputDevices.isEmpty {
                    let elapsedMs = Int(Date().timeIntervalSince(deviceRetryStart) * 1_000)
                    AppLogger.audio.notice("Audio input devices recovered on attempt \(attempt, privacy: .public) after \(elapsedMs, privacy: .public)ms (count=\(inputDevices.count, privacy: .public))")
                    if AppLogger.isErrorLoggingEnabled {
                        SentryService.addBreadcrumb(
                            message: "Recording start - input devices recovered after retry",
                            category: "audio.recording",
                            level: .info,
                            data: [
                                "retryAttempt": attempt,
                                "elapsedMs": elapsedMs,
                                "recoveredDeviceCount": inputDevices.count
                            ]
                        )
                    }
                    break
                }
            }
        }
        if inputDevices.isEmpty {
            let elapsedMs = Int(Date().timeIntervalSince(deviceRetryStart) * 1_000)
            var diagnostics = collectInputDeviceDiagnostics(availableDevices: inputDevices)
            diagnostics["deviceRetryElapsedMs"] = elapsedMs
            diagnostics["deviceRetryAttempts"] = deviceRetryDelaysMs.count
            // The schedule this build actually shipped. Compared against elapsedMs it
            // separates "we waited the full budget and CoreAudio still had nothing" from
            // "this build is running a shorter schedule than we think" — which is the
            // shape HYPERWHISPER-NF regressed in on v2.33.1.
            diagnostics["deviceRetryBudgetMs"] = Int(RecordingStartBackoff.totalInputDeviceRetryBudgetMs)
            AppLogger.audio.error("No audio input devices detected after \(deviceRetryDelaysMs.count, privacy: .public) retries (\(elapsedMs, privacy: .public)ms) - cannot start recording")

            if AppLogger.isErrorLoggingEnabled {
                SentryService.addBreadcrumb(
                    message: "Recording start blocked - no audio input devices after retries",
                    category: "audio.recording",
                    level: .warning,
                    data: diagnostics
                )
            }

            throw AudioError.noMicrophoneAvailable
        }

        // STEP 4: Resolve which microphone this recording opens
        // HyperWhisper's own microphone choice is opened DIRECTLY by the recorder in
        // STEP 6; the macOS default input is never changed (it used to be, which moved
        // every other app's microphone too). With no connected choice (none saved, or the
        // chosen device unplugged — it is used again once it reappears) the automatic
        // pick is used: the default, or the first physical input when the default is a
        // virtual device such as BlackHole (#2408). `captureRoute` is `.systemDefault` —
        // record from the macOS default — whenever the device to use already IS the
        // default, in which case the long-proven AVAudioRecorder path records it. A route
        // pinned to skip a virtual default never falls back to it (STEP 6).
        //
        // The lookup is blocking CoreAudio reads, so it runs off the main actor. Nothing
        // here writes CoreAudio state any more, so the old "must stay synchronous" rule
        // for this step no longer applies.
        let deviceApplySpan = SentryService.startSpan(operation: "audio.device", description: "resolve chosen input device")
        let preferredDeviceUID = deviceManager.preferredDevice?.uid
        let captureRoute = await offMainActor {
            MicrophoneCaptureRouting.captureRoute(preferredUID: preferredDeviceUID)
        }
        SentryService.finishSpan(deviceApplySpan, status: .ok)

        // Cancelled during the waits above (#3117): stop before anything is changed.
        guard !Task.isCancelled else { return .superseded }

        // DEFENSIVE: Ensure recordings directory exists before creating audio file
        // Resolve the directory on the main actor (it reads `settingsManager`), then
        // do the blocking filesystem work off it — see `ensureDirectoryExists(at:)`.
        // Still non-fatal: a failure is logged and the recording proceeds.
        //
        // Runs BEFORE the paths are derived, not after. Partly because creating a
        // directory before building paths inside it is the sane order, but mainly
        // because this is a suspension point: leaving it between the path derivation and
        // the recorder start put an `await` in the middle of the region that decides who
        // owns the recording state.
        await RecordingLifecycle.ensureDirectoryExists(at: self.recordingsDirectory)

        // The last wait before the microphone opens (#3117).
        guard !Task.isCancelled else { return .superseded }

        // STEP 5: Generate file paths
        // Record directly to WAV at 16kHz mono (Whisper-optimized format)
        // No intermediate CAF or real-time format conversion needed
        //
        // These stay LOCAL until STEP 7. `self.rawURL` / `self.finalURL` are the shared
        // description of the one live recording, and an attempt that has not yet started
        // a recorder has no claim on them. Publishing here — as this did — meant an
        // attempt that went on to lose the recorder race had already overwritten the
        // winner's URLs, and `cleanupFailedStartArtifacts()` on the loser's failure path
        // then deleted the WAV the winner was actively recording into.
        let sessionID = UUID()

        // Create session-tagged temp WAV file for crash recovery
        let wavURL = recordingsDirectory.appendingPathComponent(".incomplete_\(sessionID.uuidString).wav")

        // Final URL will be determined after recording (WAV if small, M4A if large)
        // UUID-based path — avoid second-resolution collisions on rapid retrigger (issue #236)
        let finalURL = recordingsDirectory.appendingPathComponent("recording_\(sessionID.uuidString).wav")

        // STEP 6: Start recording with SimpleRecorder
        // On the macOS default input AVAudioRecorder handles all buffer management and
        // format conversion internally; on a pinned microphone (`captureRoute`) SimpleRecorder
        // uses DeviceAudioRecorder, which writes the same 16 kHz mono WAV, tries the route's
        // devices in order, and falls back to the default input only when the route allows
        // it (not when a virtual default was skipped — then the start fails as usual).
        // The recorder is constructed and started off the main actor (HYPERWHISPER-F7);
        // the span still measures exactly that work, so the fix stays measurable.
        let recorderStartSpan = SentryService.startSpan(operation: "audio.recorder", description: "start AVAudioRecorder")
        let outcome: RecorderStartOutcome
        do {
            outcome = try await simpleRecorder.startRecording(to: wavURL, route: captureRoute)
        } catch {
            SentryService.finishSpan(recorderStartSpan, status: .internalError)
            throw error
        }

        guard case .started = outcome else {
            // SUPERSEDED. A newer start owns the recorder and the `.incomplete_*.wav` on
            // disk. Publish nothing, touch nothing, and hand the outcome up so the flow
            // does not show recording UI over a dead recorder. There is nothing to undo:
            // this attempt's URLs are still local, and `SimpleRecorder` has already
            // stopped its instance and deleted its own WAV.
            //
            // Span status is `.cancelled`, deliberately not `.ok` and not
            // `.internalError`: nothing failed, so an error status would invent an error
            // rate that does not exist and bury the real HYPERWHISPER-F7 signal, but
            // nothing started either, so `.ok` would fold a no-op into the latency
            // distribution this span exists to measure. `.cancelled` is the one status
            // that means "abandoned on purpose", and it keeps superseded starts
            // filterable in Sentry rather than invisible.
            SentryService.finishSpan(recorderStartSpan, status: .cancelled)
            AppLogger.audio.warning("Recording start superseded while AVAudioRecorder was starting - abandoning this attempt")
            return .superseded
        }

        SentryService.finishSpan(recorderStartSpan, status: .ok)

        // STEP 7: Publish ownership of the recording, then update state and start timer
        //
        // ONE UNINTERRUPTED MAIN-ACTOR REGION — DO NOT PUT AN `await` ANYWHERE IN IT.
        // We are here only because `SimpleRecorder` handed us `.started`, which means
        // this attempt owns the recorder as of this instant. Writing the URLs and
        // `isRecording` together, with no suspension between them, is what makes
        // "`rawURL`/`finalURL` describe whatever is recording right now" an enforced
        // property rather than a comment. Every reader downstream —
        // `persistSessionForActiveRecording()`, `cleanupFailedStartArtifacts()`,
        // `stopRecording()`, STEP 2 above — keys off that pairing.
        self.rawURL = wavURL
        self.finalURL = finalURL
        isRecording = true
        recordingGeneration &+= 1
        recordingStartTime = Date()
        startDurationTimer()
        beginSilentMicrophoneWatch()
        startMicBoost(boostDeviceID: captureRoute.primaryDeviceID)
        readInputRoute(deviceID: captureRoute.primaryDeviceID)

        AppLogger.audio.info("Started recording to file: \(wavURL.lastPathComponent, privacy: .public)")

        return .started
    }

    /// Reads what kind of input the recording that just went live uses, off the
    /// main actor (#3131). Read now, not when a stop times out: CoreAudio may be
    /// stuck by then.
    ///
    /// - Parameter deviceID: the device the recorder opened (nil = the macOS default input).
    private func readInputRoute(deviceID: AudioDeviceID?) {
        inputRoute = nil
        defaultInputChanged = false
        defaultInputObserver = deviceManager.$systemDefaultDeviceUID
            .compactMap { $0 }
            .removeDuplicates()
            .dropFirst()
            .sink { [weak self] _ in self?.defaultInputChanged = true }
        let generation = recordingGeneration
        Task { [weak self] in
            let route = await offMainActor { RecordingInputRoute.read(deviceID: deviceID) }
            guard let self, self.recordingGeneration == generation else { return }
            self.inputRoute = route
        }
    }

    /// The fields of the `recorder_stop_timed_out` event (#3131). Numbers,
    /// booleans and enums only: a device name can hold a person's name.
    nonisolated static func stopTimeoutMetadata(
        recordingDuration: TimeInterval,
        recorder: RecorderStopTimeoutDiagnostics?,
        inputRoute: RecordingInputRoute?,
        defaultInputChanged: Bool
    ) -> [String: Any] {
        var fields: [String: Any] = [
            "phase": "recorder_stop_timed_out",
            "recordingDurationMs": Int(recordingDuration * 1000),
            "input_transport": inputRoute?.transport ?? "unknown",
            "default_input_changed": defaultInputChanged
        ]
        fields["input_sample_rate"] = inputRoute?.sampleRate
        fields["input_channels"] = inputRoute?.channels
        fields.merge(recorder?.metadata ?? [:]) { current, _ in current }
        return fields
    }

    /// Create `directory` (and any missing parents) off the main actor.
    ///
    /// **Why off the main actor (Sentry HYPERWHISPER-F7, "App hanging for at least
    /// 10000 ms"):** `createDirectory(at:withIntermediateDirectories:)` is a blocking
    /// filesystem syscall. The recordings folder routinely lives under iCloud Drive,
    /// Dropbox or a network share, where a `mkdir` on a cold or offline provider can stall
    /// for seconds; running it inline froze the whole app one step before the recorder
    /// even started. See `offMainActor` for why `nonisolated` alone would not have helped.
    ///
    /// **Deliberately non-throwing.** A failure here has always been non-fatal: it is
    /// logged and the recording proceeds, because `AVAudioRecorder` may still be able
    /// to write (the directory usually already exists — this call is defensive) and
    /// because a genuine write failure surfaces with a better error from the recorder
    /// itself. Do not "improve" this into a `throws`; that changes which error the
    /// user sees and sends the caller down `cleanupFailedStartArtifacts()`.
    ///
    /// The caller resolves the URL on the main actor before calling: `recordingsDirectory`
    /// is a computed property that reads `settingsManager`, so it cannot be evaluated
    /// from here.
    nonisolated private static func ensureDirectoryExists(at directory: URL) async {
        await offMainActor { () -> Void in
            do {
                try FileManager.default.createDirectory(
                    at: directory,
                    withIntermediateDirectories: true,
                    attributes: nil
                )
                // The path is NOT logged: the default recordings folder is
                // `~/Documents/hyperwhisper/recordings`, so it carries the
                // account name. Log its depth instead — enough to tell a
                // default folder from a user-chosen one.
                AppLogger.audio.debug("Recordings directory ready · depth=\(directory.pathComponents.count, privacy: .public)")
            } catch {
                AppLogger.audio.error("Failed to create recordings directory: \(error.localizedDescription)")
            }
        }
    }

    /// Schedule Core Data session persistence after the Sentry Recording Start
    /// transaction has finished. The recorder is already live at this point, so
    /// stop/cancel paths await the pending creation before updating or deleting it.
    func persistSessionForActiveRecording() {
        guard let rawURL else {
            AppLogger.audio.error("Cannot create recording session: missing raw recording URL")
            return
        }

        // SimpleRecorder always records at 16kHz mono - this is fixed.
        let deviceId = deviceManager.selectedDevice?.uid ?? "default"
        let deviceName = deviceManager.selectedDevice?.name ?? "audio.device.default".localized
        sessionManager.scheduleRecordingSessionCreation(
            deviceId: deviceId,
            deviceName: deviceName,
            sampleRate: 16000,
            channelCount: 1,
            audioFormat: "WAV PCM 16000Hz 1ch",
            audioFilePath: rawURL.path,
            startTime: recordingStartTime ?? Date()
        )
    }

    /// Raises the input volume for the recording that just went live, when the
    /// setting is on. Only a live recording does this: every one of them ends in
    /// `stopRecording()`, which puts the volume back. A start that is abandoned or
    /// fails never touches the volume (#3117).
    ///
    /// - Parameter boostDeviceID: the device the recorder opened (nil = the macOS default input).
    private func startMicBoost(boostDeviceID: AudioDeviceID?) {
        // Raises the volume of the device THIS recording opens — the chosen microphone
        // when it is pinned, else the macOS default — and restores it after recording
        // stops. A device with no settable volume is skipped silently.
        //
        // FIRE-AND-FORGET FIX FOR MAIN THREAD BLOCKING
        // ---------------------------------------------------------------------------------
        // Problem: CoreAudio API calls (AudioObjectGetPropertyData/AudioObjectSetPropertyData)
        // can hang for 10+ seconds with Bluetooth, USB, or driver-problematic audio devices.
        // This was causing 12-second UI freezes during recording startup.
        //
        // Solution: Move CoreAudio operations to a detached background task.
        // Recording starts immediately; volume adjustment happens asynchronously.
        // If the task completes before recording stops, the original volume will be restored.
        // If recording stops first, the task undoes its own boost (`claimMicVolumeSlot`).
        //
        // `originalMicVolume` IS WRITE-ONCE, AND THAT IS LOAD-BEARING
        // ---------------------------------------------------------------------------------
        // Each start launches its own independent task, so two recordings close together run two
        // read-boost-store sequences with nothing between them. The read and the write
        // straddle a blocking CoreAudio call, so the second task can read the volume the
        // first task has *already boosted* and store 0.9 as "the original". That corruption
        // is sticky and escapes the app entirely: on stop, `restoreInputVolume` writes 0.9
        // back, the next recording reads 0.9, stores 0.9, restores 0.9 — and the user's
        // input device stays pinned at 90% for every application on the machine until they
        // reset it by hand in System Settings.
        //
        // An attempt-ownership guard does not fix this, which is why there isn't one: the
        // task that reads the already-boosted 0.9 is the *newer* attempt, so it is exactly
        // the one an attempt guard would let through. What fixes it is claiming the single
        // saved-volume slot atomically on the main actor and refusing to overwrite a claim
        // that is already held. A task that cannot claim the slot does not simply give up —
        // it undoes its own boost, so no device is ever left raised with nobody holding its
        // true original.
        if settingsManager?.autoIncreaseMicVolume == true {
            beginMicBoost()

            Task.detached(priority: .userInitiated) { [weak self] in
                AppLogger.audio.info("🎚️ [ASYNC] Auto-increase mic volume task STARTED on background thread")

                guard self != nil else {
                    AppLogger.audio.warning("🎚️ [ASYNC] Task cancelled - self was deallocated")
                    return
                }

                // The pinned device the recorder opens, or the system default
                guard let deviceID = boostDeviceID ?? CoreAudioDeviceHelper.getSystemDefaultInputDeviceID() else {
                    AppLogger.audio.warning("🎚️ [ASYNC] Failed - unable to get system default device ID")
                    return
                }

                // Log device info for debugging
                let deviceName = CoreAudioDeviceHelper.copyDeviceName(for: deviceID) ?? "unknown"
                let deviceType = boostDeviceID != nil ? "pinned" : "system default"
                AppLogger.audio.info("🎚️ [ASYNC] Target device (\(deviceType, privacy: .public)): \(deviceName, privacy: .public) (ID: \(deviceID))")

                // Save original volume for restoration
                let originalVolume = CoreAudioDeviceHelper.readInputVolumeScalar(for: deviceID)
                let originalStr = originalVolume.map { String(format: "%.0f%%", $0 * 100) } ?? "nil (unsupported)"
                AppLogger.audio.info("🎚️ [ASYNC] Current volume: \(originalStr, privacy: .public)")

                // GUARD: if we can't read the current volume, we can't restore it later.
                // setInputVolumeScalar is an independent CoreAudio write that can still
                // succeed (e.g. via the channel-1 fallback) even when the read failed,
                // which would pin the device at 90% for every other app with no way back.
                // Refuse the irreversible write instead.
                guard let originalVolume = originalVolume else {
                    AppLogger.audio.warning("🎚️ [ASYNC] SKIPPED - device does not report a readable volume; not raising volume (would be unrestorable)")
                    AppLogger.audio.info("🎚️ [ASYNC] Auto-increase mic volume task COMPLETED")
                    return
                }

                guard let boostedVolume = Self.boostedMicVolume(from: originalVolume) else {
                    AppLogger.audio.info("🎚️ [ASYNC] SKIPPED - volume is already at the boost level or above")
                    return
                }

                AppLogger.audio.info("🎚️ [ASYNC] Attempting to set volume to 90%...")
                let success = CoreAudioDeviceHelper.setInputVolumeScalar(for: deviceID, volume: boostedVolume)

                if success {
                    // Verify the change actually took effect
                    let newVolume = CoreAudioDeviceHelper.readInputVolumeScalar(for: deviceID)
                    let newStr = newVolume.map { String(format: "%.0f%%", $0 * 100) } ?? "nil"
                    AppLogger.audio.info("🎚️ [ASYNC] SUCCESS - Volume changed from \(originalStr, privacy: .public) → \(newStr, privacy: .public)")

                    // Claim the single saved-volume slot on the main actor. Write-once:
                    // see the note at the top of `startMicBoost` for why an overwrite here pins the
                    // user's microphone at 90% system-wide.
                    let claimed = await MainActor.run { [weak self] () -> Bool in
                        guard let self, self.claimMicVolumeSlot(originalVolume, deviceID: deviceID) else { return false }
                        AppLogger.audio.info("🎚️ [ASYNC] Stored original volume for restoration")
                        return true
                    }

                    if !claimed {
                        // Another attempt (or another device) owns the slot, or the
                        // recording this boost was for has already ended, so nothing
                        // will ever restore OUR boost. Undo it here, off the main actor,
                        // while we still hold this device's true pre-boost volume.
                        //
                        // Same-device case: we read after the owner's boost, so
                        // `originalVolume` is already 0.9 and this write is a no-op.
                        // Different-device case: our device goes back to where we found
                        // it and the recording simply runs unboosted, which is the safe
                        // side of a "nice to have".
                        AppLogger.audio.notice("🎚️ [ASYNC] Saved-volume slot already claimed, or the recording is over - reverting this task's own boost instead of overwriting it")
                        _ = CoreAudioDeviceHelper.setInputVolumeScalar(for: deviceID, volume: originalVolume)
                    }
                } else {
                    AppLogger.audio.warning("🎚️ [ASYNC] FAILED - CoreAudio setInputVolumeScalar returned false (device may not support software volume control)")
                    SentryService.addBreadcrumb(
                        message: "Mic auto-boost failed (setInputVolumeScalar)",
                        category: "audio.recording",
                        data: ["deviceName": deviceName, "deviceType": deviceType]
                    )
                    await MainActor.run { [weak self] in
                        self?.lastMicBoostFailed = true
                    }
                }

                AppLogger.audio.info("🎚️ [ASYNC] Auto-increase mic volume task COMPLETED")
            }
        }
    }

    /// Makes a start that is opening the recorder discard it (`.superseded`).
    func cancelPendingStart() { simpleRecorder.cancelPendingStart() }

    func beginMicBoost() { micBoostAwaitsRestore = true }

    /// The volume to raise a microphone at `current` to, or nil when it is
    /// already there or higher: the setting only ever raises (#3306). 90%, not
    /// 100%, to avoid clipping at maximum volume.
    nonisolated static func boostedMicVolume(from current: Float) -> Float? {
        current < 0.9 ? 0.9 : nil
    }

    /// Saves the volume a boost found, for `restoreMicVolume()`. False when another
    /// boost holds the slot or no restore will come: the boost must undo itself.
    func claimMicVolumeSlot(_ volume: Float, deviceID: AudioDeviceID) -> Bool {
        guard micBoostAwaitsRestore, originalMicVolume == nil else { return false }
        originalMicVolume = volume
        originalMicVolumeDeviceID = deviceID
        return true
    }

    /// Undoes the microphone boost. Every stop does it.
    func restoreMicVolume() {
        micBoostAwaitsRestore = false
        guard let volume = originalMicVolume else { return }
        deviceManager.restoreInputVolume(volume, deviceID: originalMicVolumeDeviceID)
        originalMicVolume = nil
        originalMicVolumeDeviceID = nil
    }

    /// Remove raw files created before a deferred RecordingSession exists.
    /// This covers recorder-start failures where AVAudioRecorder created the
    /// `.incomplete_*.wav` file but `record()` did not successfully start.
    ///
    /// **Refuses to run while a recording is live.** `rawURL` and `isRecording` are
    /// written together in STEP 7 of `startRecording()`, so `isRecording == true` means
    /// `rawURL` is the file a recorder is writing into *right now*. A failing attempt
    /// that overlapped a successful one would otherwise delete the winner's audio and
    /// nil its URLs from underneath it — the failure handler upstream has no attempt
    /// ownership guard of its own, so the check belongs here, next to the state it
    /// protects.
    func cleanupFailedStartArtifacts() {
        guard !isRecording else {
            AppLogger.audio.warning("Skipping failed-start cleanup: a recording is live and owns these artifacts")
            return
        }

        if let rawURL, FileManager.default.fileExists(atPath: rawURL.path) {
            do {
                try FileManager.default.removeItem(at: rawURL)
                AppLogger.audio.info("Deleted raw recording file after failed start: \(rawURL.lastPathComponent, privacy: .public)")
            } catch {
                AppLogger.audio.warning("Failed to delete raw recording file after failed start: \(error.localizedDescription)")
            }
        }

        rawURL = nil
        finalURL = nil
        recordingStartTime = nil
        recordingTimer?.invalidate()
        recordingTimer = nil
        endSilentMicrophoneWatch()
    }

    /// Stop recording and optionally convert to M4A
    ///
    /// **What This Does:**
    /// 1. Stops SimpleRecorder
    /// 2. Stops duration timer
    /// 3. Renames temp WAV to final name (or converts to M4A if large)
    /// 4. Updates RecordingSession with final file path and duration
    /// 5. Cleans up temporary files and references
    /// 6. Returns final audio URL and duration
    ///
    /// **Architecture:**
    /// Stop SimpleRecorder → Rename WAV (or convert to M4A if >25MB) → Return URL
    ///
    /// **Conversion Strategy:**
    /// - Small files (<25MB): Keep as WAV for reliability
    /// - Large files (>=25MB): Convert to M4A AAC for upload compatibility
    ///
    /// **Returns:**
    /// Optional tuple containing:
    /// - `url`: Final audio file URL (WAV or M4A)
    /// - `duration`: Recording length in seconds
    /// - `conversionWarning`: Optional warning message if compression failed
    /// - `recordingSession`: Core Data session updated for this stop, if available
    /// Returns nil if not currently recording
    func stopRecording(cancelled: Bool = false) async -> (url: URL?, duration: TimeInterval, conversionWarning: String?, recordingSession: RecordingSession?)? {
        lastStopTimedOut = false

        guard isRecording else {
            // NOT NECESSARILY "nothing to stop". `isRecording` is set only after the
            // recorder comes up, so a start suspended inside CoreAudio — the
            // HYPERWHISPER-F7 condition, where `AVAudioRecorder.record()` blocks for
            // seconds on an unresponsive coreaudiod — is invisible here. A push-to-talk
            // key released during that window used to reach this `guard`, return nil,
            // and leave the start to resume and install a live recorder that nothing
            // would ever stop, holding the microphone open indefinitely.
            //
            // Telling the recorder to abandon any in-flight start turns that into a
            // clean `.superseded`, which the start flow already unwinds. Still returns
            // nil: there is genuinely no audio to hand back.
            if simpleRecorder.cancelPendingStart() {
                AppLogger.audio.notice("Stop requested while a recording start was still inside CoreAudio - the start will abandon itself")
                SentryService.addBreadcrumb(
                    message: "Stop landed inside the recording-start window",
                    category: "audio.recording",
                    level: .warning
                )
            }
            return nil
        }

        // Capture the duration before resetting
        let duration = recordingDuration

        // This recording's route, before a new one can replace it (#3131)
        let stoppedInputRoute = inputRoute
        let defaultInputChanged = defaultInputChanged
        defaultInputObserver = nil

        // Track any conversion warning to surface to the user
        var conversionWarning: String?

        // `isRecording` goes false before the recorder-stop wait below, so a second
        // stop that lands during it cannot run a second finalisation of the same file.
        self.isRecording = false

        // A media-control apply still waiting out the start chime belongs to this
        // recording: cancel it, and bump the generation so it is a no-op even if
        // it is already past its sleep.
        recordingGeneration &+= 1
        pendingMediaControlTask?.cancel()
        pendingMediaControlTask = nil

        // STEP 3 to 3.6 run BEFORE the recorder-stop wait (#1359): that wait can last
        // 5 s when a meter read is stuck, and the user's system audio, mic volume and
        // duration counter must not stay in their recording state for it.

        // STEP 3: Stop duration timer
        recordingTimer?.invalidate()
        recordingTimer = nil

        // STEP 3.5: Restore audio environment if we muted system audio
        if let state = recordingAudioEnvironmentState {
            audioSessionManager.restoreAudioEnvironment(state)
            AppLogger.audio.info("Audio environment restored after recording")
            self.recordingAudioEnvironmentState = nil
        }
        if recordingMuffledAudio {
            audioSessionManager.stopMuffle()
            recordingMuffledAudio = false
        }

        // STEP 3.6: Restore microphone input volume if we increased it
        // This restores the original volume level that was saved in startRecording()
        // when "Automatically increase microphone volume" was enabled.
        restoreMicVolume()

        // Update UI state immediately. Synchronous (this class is @MainActor), so no
        // suspension point sits between `isRecording = false` and the recorder stop
        // below, where a new start could install a recorder this stop would retire.
        self.audioLevel = 0
        self.recordingDuration = 0
        endSilentMicrophoneWatch()

        // STEP 0.5 (#1359): take ownership of this recording's file URLs and session
        // row before the first suspension. A new recording can start during the waits
        // below and writes its own `rawURL` / `finalURL` / session; from here on this
        // stop reads and clears only what it owns, never the shared fields.
        let ownedRawURL = self.rawURL
        let ownedFinalURL = self.finalURL
        self.rawURL = nil
        self.finalURL = nil
        let ownedSession = sessionManager.detachCurrentSession()

        // STEP 1: Stop SimpleRecorder. Since #1359 its `stop()` runs on the meter
        // queue behind any meter read in flight, and this waits for it off the main
        // thread, for at most 5 s.
        let recorderStopOutcome = await simpleRecorder.stopRecording()

        AppLogger.audio.info("Stopped recording - Duration: \(duration, privacy: .public)s")

        // STEP 4 (#1359): the stop timed out, so `stop()` never finalised the WAV and
        // its header may be wrong. Do not read, rename or convert it, and do not
        // transcribe (Ray, 2026-10-07). Leave the file where it is and leave its
        // session row open (no endTime): `CrashRecoveryManager` claims both on the
        // next launch, which is the path built for an unfinalised WAV.
        // This check runs BEFORE the cancelled branch below (Ray, 2026-10-13, PR #1767):
        // a cancelled stop that times out also keeps its WAV and shows the error,
        // because the recorder may still be writing a file that branch would delete.
        if recorderStopOutcome == .timedOut {
            if let session = await ownedSession.resolve() {
                AppLogger.audio.notice("Recording stop timed out - left session \(session.id?.uuidString ?? "nil", privacy: .public) open for crash recovery")
            }

            AppLogger.logAudioError(
                "Recording stop timed out",
                error: AudioError.recorderStopTimedOut,
                metadata: Self.stopTimeoutMetadata(
                    recordingDuration: duration,
                    recorder: simpleRecorder.lastStopTimeoutDiagnostics,
                    inputRoute: stoppedInputRoute,
                    defaultInputChanged: defaultInputChanged
                )
            )

            lastStopTimedOut = true
            return nil
        }

        // STEP 4: FILE FINALIZATION
        // When the recording was cancelled (e.g., validation failure like "offline + cloud mode"),
        // skip finalization entirely. The raw file contains no useful audio (just a WAV header),
        // so polling it 40 times and reporting "Audio finalization failed" to Sentry is wasteful.
        // The session row is deleted here, not by the caller: since STEP 0.5 the
        // manager's current session may belong to a recording that started meanwhile.
        if cancelled {
            // Clean up the raw file — it has no useful audio data
            if let ownedRawURL {
                try? FileManager.default.removeItem(at: ownedRawURL)
            }
            if let session = await ownedSession.resolve() {
                await sessionManager.deleteSession(session)
            }
            return (url: nil, duration: duration, conversionWarning: nil, recordingSession: nil)
        }

        // Resolved before finalisation so diagnostics name this recording's row.
        let stoppingSession = await ownedSession.resolve()
        var stoppedFileURL: URL?

        // SimpleRecorder already recorded directly to WAV at 16kHz mono
        // Check file size to decide: keep as WAV or convert to M4A
        //
        // Flow:
        // 1. Check WAV file size
        //    - < 25 MB: Rename from .incomplete to final name, use WAV for transcription
        //    - >= 25 MB: Convert WAV → M4A (retry up to 5 times)
        // 2. Background M4A conversion happens AFTER transcription (in RecordingTranscriptionFlow)
        //    if user has storeAsM4A setting enabled
        if let rawURL = ownedRawURL, let dstURL = ownedFinalURL {
            do {
                // Wait for WAV file to be ready (SimpleRecorder just stopped)
                // RECORDING TOO SHORT FIX:
                // If the file is too small (< 5KB), it means recording was stopped before
                // any meaningful audio data was written. This typically happens when:
                // 1. User pressed record and immediately pressed stop
                // 2. Audio device wasn't delivering audio (disconnected, etc.)
                // 3. AVAudioRecorder buffer hadn't flushed yet
                guard await waitForRawFileReady(rawURL) else {
                    // Get detailed file info for diagnostics
                    let fileExists = FileManager.default.fileExists(atPath: rawURL.path)
                    let fileSize = (try? FileManager.default.attributesOfItem(atPath: rawURL.path)[.size] as? Int64) ?? -1

                    AppLogger.audio.error("Raw WAV file not ready or too small: \(rawURL.lastPathComponent, privacy: .public) (exists: \(fileExists), size: \(fileSize) bytes)")

                    if AppLogger.isErrorLoggingEnabled {
                        SentryService.addBreadcrumb(
                            message: "Recording too short - WAV file not ready",
                            category: "audio.recording",
                            level: .warning,
                            data: [
                                "rawPath": rawURL.lastPathComponent,
                                "fileExists": fileExists,
                                "fileSizeBytes": fileSize,
                                "minimumSizeBytes": 5000,
                                "recordingDurationMs": Int(duration * 1000),
                                "sessionId": stoppingSession?.id?.uuidString ?? "nil"
                            ]
                        )
                    }

                    throw AudioError.recordingTooShort
                }

                try validateRawWAV(rawURL)

                if AppLogger.isErrorLoggingEnabled {
                    var breadcrumbData: [String: Any] = [
                        "rawPath": rawURL.path,
                        "destPath": dstURL.path,
                        "recordingDurationMs": Int(duration * 1_000)
                    ]
                    if let sessionId = stoppingSession?.id?.uuidString {
                        breadcrumbData["sessionId"] = sessionId
                    }
                    SentryService.addBreadcrumb(
                        message: "Processing recorded WAV file",
                        category: "audio.recording",
                        data: breadcrumbData
                    )
                }

                // STEP 4a: Check WAV file size to decide if M4A conversion is needed
                let maxWAVSizeForUpload: Int64 = 25 * 1024 * 1024  // 25 MB
                let wavSize = getFileSize(at: rawURL) ?? 0

                if wavSize < maxWAVSizeForUpload {
                    // WAV is small enough for direct upload - rename from .incomplete to final name
                    // Background M4A conversion will happen after transcription if storeAsM4A is enabled
                    let finalWavURL = dstURL.deletingPathExtension().appendingPathExtension("wav")
                    try FileManager.default.moveItem(at: rawURL, to: finalWavURL)
                    stoppedFileURL = finalWavURL
                    AppLogger.audio.info("WAV file size (\(wavSize / 1024)KB) is under 25MB - using WAV: \(finalWavURL.lastPathComponent, privacy: .public)")

                    if AppLogger.isErrorLoggingEnabled {
                        SentryService.addBreadcrumb(
                            message: "Using WAV directly (under 25MB threshold)",
                            category: "audio.recording",
                            data: [
                                "wavPath": finalWavURL.path,
                                "wavSizeBytes": wavSize,
                                "sampleRate": 16000,
                                "channels": 1
                            ]
                        )
                    }
                } else {
                    // WAV is too large - must convert to M4A for upload
                    // RELIABILITY FIX: Use two-stage fallback to prevent data loss
                    // Stage 1: Try AVAssetReader/Writer (primary, more control)
                    // Stage 2: Try AVAssetExportSession (fallback, different code path)
                    // Stage 3: Keep WAV as-is (last resort, file may be too large for some APIs)
                    AppLogger.audio.info("WAV file size (\(wavSize / (1024 * 1024))MB) exceeds 25MB - converting to M4A")

                    let m4aURL = dstURL.deletingPathExtension().appendingPathExtension("m4a")
                    let m4aResult = await performM4AConversionWithRetries(from: rawURL, to: m4aURL)

                    if m4aResult.success {
                        stoppedFileURL = m4aURL
                        // Delete WAV since M4A was created successfully
                        try? FileManager.default.removeItem(at: rawURL)

                        if let metrics = m4aResult.metrics {
                            let kbps = metrics.2 / 1000
                            AppLogger.audio.info(
                                "Compressed to M4A \(Int(metrics.0))Hz \(metrics.1)ch @ \(kbps) kbps (attempt \(m4aResult.attempts)): \(m4aURL.lastPathComponent, privacy: .public)"
                            )
                        }

                        if AppLogger.isErrorLoggingEnabled {
                            SentryService.addBreadcrumb(
                                message: "Converted large WAV to M4A",
                                category: "audio.recording",
                                data: [
                                    "m4aPath": m4aURL.path,
                                    "originalWavSizeBytes": wavSize,
                                    "attempts": m4aResult.attempts
                                ]
                            )
                        }
                    } else {
                        // PRIMARY CONVERSION FAILED - Try AVAssetExportSession fallback
                        // This uses a different code path that may succeed where the primary fails
                        AppLogger.audio.warning("Primary M4A conversion failed after \(m4aResult.attempts) attempts - trying AVAssetExportSession fallback")

                        let exportSessionResult = await performExportSessionFallback(from: rawURL, to: m4aURL)

                        if exportSessionResult.success {
                            // AVAssetExportSession succeeded!
                            stoppedFileURL = m4aURL
                            try? FileManager.default.removeItem(at: rawURL)

                            AppLogger.audio.info("AVAssetExportSession fallback succeeded: \(m4aURL.lastPathComponent, privacy: .public)")

                            if AppLogger.isErrorLoggingEnabled {
                                SentryService.addBreadcrumb(
                                    message: "AVAssetExportSession fallback succeeded for large WAV",
                                    category: "audio.recording",
                                    data: [
                                        "m4aPath": m4aURL.path,
                                        "originalWavSizeBytes": wavSize,
                                        "primaryAttempts": m4aResult.attempts
                                    ]
                                )
                            }
                        } else {
                            // BOTH CONVERSION METHODS FAILED - Keep WAV to prevent data loss
                            // The WAV may be too large for some APIs, but losing the recording is worse
                            // RecordingTranscriptionFlow will handle the oversized file appropriately
                            AppLogger.audio.warning("All M4A conversion methods failed - keeping oversized WAV to prevent data loss")

                            // Rename the temp WAV to final name
                            let finalWavURL = dstURL.deletingPathExtension().appendingPathExtension("wav")
                            try? FileManager.default.removeItem(at: finalWavURL)
                            try? FileManager.default.moveItem(at: rawURL, to: finalWavURL)
                            stoppedFileURL = finalWavURL

                            // Set warning to surface to user - the file is oversized and may cause issues
                            let sizeMB = wavSize / (1024 * 1024)
                            conversionWarning = "recording.warning.oversizedWAV".localized(arguments: String(sizeMB))

                            if AppLogger.isErrorLoggingEnabled {
                                SentryService.addBreadcrumb(
                                    message: "All M4A conversions failed - keeping oversized WAV",
                                    category: "audio.recording",
                                    level: .warning,
                                    data: [
                                        "wavPath": finalWavURL.path,
                                        "wavSizeBytes": wavSize,
                                        "primaryAttempts": m4aResult.attempts,
                                        "primaryError": m4aResult.lastError?.localizedDescription ?? "unknown",
                                        "exportSessionError": exportSessionResult.error?.localizedDescription ?? "unknown"
                                    ]
                                )
                            }
                        }
                    }
                }

            } catch {
                // Clear finalURL first — only re-set if a fallback file actually exists.
                // Without this, stopRecording() returns a stale URL pointing to a non-existent file,
                // causing downstream "Audio file missing" errors.
                stoppedFileURL = nil

                var metadata = collectDiagnostics(rawURL: rawURL, dstURL: dstURL, duration: duration, sessionID: stoppingSession?.id?.uuidString)
                metadata["phase"] = "wav_finalization_error"
                metadata["errorType"] = String(describing: type(of: error))
                metadata["errorCode"] = (error as NSError).code
                metadata["errorDescription"] = (error as NSError).localizedDescription
                metadata["recordingDurationMs"] = Int(duration * 1000)

                // ACCIDENTAL-TAP FILTER (HYPERWHISPER-F1):
                // When the user presses and releases record instantly, finalization
                // throws .recordingTooShort because the raw WAV never grew past its
                // ~4KB header. These recordings are already silently discarded
                // downstream by the 1.0s minimumRecordingDuration filter in
                // RecordingTranscriptionFlow+StopRecording.swift, so capturing them
                // in Sentry is pure noise. Skip Sentry only when the full signature
                // matches (sub-second duration AND header-only WAV); any longer
                // recording that still collapses to header-only is a real bug
                // (device dropout, buffer flush failure) and must remain visible.
                var isAccidentalTap = false
                if let audioError = error as? AudioError {
                    switch audioError {
                    case .recordingTooShort:
                        let rawSize = (metadata["rawSizeBytes"] as? Int64) ?? Int64.max
                        let durationMs = Int(duration * 1000)
                        if durationMs < 1000 && rawSize < 5000 {
                            isAccidentalTap = true
                            metadata["phase"] = "wav_file_not_ready_accidental_tap"
                        } else {
                            metadata["phase"] = "wav_file_not_ready"
                        }
                    case .noMicrophoneAvailable:
                        metadata["phase"] = "no_microphone_available"
                    default:
                        break
                    }
                }

                if isAccidentalTap {
                    // Log locally at warning level; skip Sentry capture.
                    AppLogger.audio.warning("Audio finalization: recording too short (accidental tap): \(error.localizedDescription, privacy: .public)")
                } else {
                    AppLogger.logAudioError(
                        "Audio finalization failed",
                        error: error,
                        metadata: metadata
                    )
                }

                if AppLogger.isErrorLoggingEnabled {
                    SentryService.addBreadcrumb(
                        message: "Audio finalization error",
                        category: "audio.recording",
                        level: isAccidentalTap ? .info : .error,
                        data: metadata
                    )
                }

                // Last resort: use the raw WAV if it still exists
                if FileManager.default.fileExists(atPath: rawURL.path) {
                    let finalWavURL = dstURL.deletingPathExtension().appendingPathExtension("wav")
                    do {
                        if finalWavURL != rawURL {
                            try? FileManager.default.removeItem(at: finalWavURL)
                            try FileManager.default.moveItem(at: rawURL, to: finalWavURL)
                            AppLogger.audio.warning("Using raw WAV as last resort: \(finalWavURL.lastPathComponent, privacy: .public)")
                            stoppedFileURL = finalWavURL
                        } else {
                            stoppedFileURL = rawURL
                        }
                    } catch {
                        AppLogger.audio.error("Failed to move WAV fallback file: \(error.localizedDescription)")
                        stoppedFileURL = rawURL
                    }
                }
            }
        }

        // STEP 6: Resolve the session even when finalization failed. Otherwise
        // a deferred create can leave an orphaned row pointing at an incomplete file.
        var stoppedRecordingSession: RecordingSession?
        if let session = stoppingSession {
            if let fileURL = stoppedFileURL {
                stoppedRecordingSession = session

                // Compute the human-readable audio format label for the final output.
                let formatLabel: String
                if let (sr, ch) = audioFileConverter.getAudioFormatInfo(url: fileURL) {
                    let ext = fileURL.pathExtension.lowercased()
                    let base: String
                    switch ext {
                    case "m4a":
                        base = "M4A AAC"
                    case "wav":
                        base = "WAV PCM"
                    case "caf":
                        base = "CAF PCM"
                    default:
                        base = ext.uppercased()
                    }
                    formatLabel = "\(base) \(Int(sr))Hz \(ch)ch"
                } else {
                    let ext = fileURL.pathExtension.uppercased()
                    formatLabel = ext.isEmpty ? "Audio (unknown)" : "\(ext) (unknown)"
                }

                // ONE serial write: final path + duration + endTime + audioFormat.
                await PersistenceController.shared.updateRecordingSessionOnStopInBackground(
                    sessionID: session.objectID,
                    audioFilePath: fileURL.path,
                    duration: duration,
                    audioFormat: formatLabel
                )
                AppLogger.audio.info("✅ Updated recording session: duration=\(String(format: "%.1f", duration))s, path=\(fileURL.path)")
            } else {
                await sessionManager.deleteSession(session)
            }
        }

        // STEP 7: Store for retry functionality and return. The shared URLs were
        // already cleared in STEP 0.5, so stale paths cannot reach the next recording.
        let result: (url: URL?, duration: TimeInterval, conversionWarning: String?)?
        if let fileURL = stoppedFileURL {
            lastRecordingURL = fileURL
            result = (url: fileURL, duration: duration, conversionWarning: conversionWarning)
        } else {
            result = nil
        }

        guard let result else {
            return nil
        }

        return (
            url: result.url,
            duration: result.duration,
            conversionWarning: result.conversionWarning,
            recordingSession: stoppedRecordingSession
        )
    }

    // MARK: - Conversion Helpers

    private struct ConversionRetryResult {
        let success: Bool
        let attempts: Int
        let metrics: (Double, Int, Int)?
        let lastError: Error?
    }

    /// Ensure the WAV file is readable and contains audio data before processing.
    private func validateRawWAV(_ url: URL) throws {
        let fm = FileManager.default
        guard fm.fileExists(atPath: url.path) else { throw AudioError.fileNotReadable }
        guard fm.isReadableFile(atPath: url.path) else { throw AudioError.fileNotReadable }

        let attributes = try fm.attributesOfItem(atPath: url.path)
        if let size = attributes[.size] as? NSNumber, size.int64Value == 0 {
            throw AudioError.fileNotReadable
        }

        do {
            let audioFile = try AVAudioFile(forReading: url)
            guard audioFile.length > 0 else { throw AudioError.fileNotReadable }
            let format = audioFile.processingFormat
            guard format.channelCount > 0, format.sampleRate > 0 else { throw AudioError.fileNotReadable }
        } catch {
            throw AudioError.fileNotReadable
        }
    }

    /// Collect filesystem diagnostics for telemetry logging.
    private func collectDiagnostics(rawURL: URL, dstURL: URL, duration: TimeInterval, sessionID: String?) -> [String: Any] {
        let fm = FileManager.default
        let rawExists = fm.fileExists(atPath: rawURL.path)
        let rawReadable = fm.isReadableFile(atPath: rawURL.path)
        let dstExists = fm.fileExists(atPath: dstURL.path)
        let rawSize = (try? fm.attributesOfItem(atPath: rawURL.path)[.size] as? Int64) ?? -1

        var freeBytes: Int64 = -1
        if let values = try? rawURL.resourceValues(forKeys: [.volumeAvailableCapacityForImportantUsageKey]),
           let capacity = values.volumeAvailableCapacityForImportantUsage {
            freeBytes = capacity
        }

        // The same default `StorageSettingsManager.recordingsFolder` starts
        // with (Documents/hyperwhisper/recordings), from its single source.
        let defaultRecordingsFolder = StorageSettingsManager.defaultRecordingsFolderURL

        var diagnostics: [String: Any] = [
            "rawExists": rawExists,
            "rawReadable": rawReadable,
            "dstExists": dstExists,
            "rawSizeBytes": rawSize,
            "volumeFreeBytes": freeBytes,
            "recordingDurationMs": Int(duration * 1_000),
            "sessionId": sessionID ?? "nil"
        ]

        for (key, value) in Self.pathDiagnostics(
            rawURL: rawURL,
            dstURL: dstURL,
            defaultRecordingsFolder: defaultRecordingsFolder
        ) {
            diagnostics[key] = value
        }

        for (key, value) in collectInputDeviceDiagnostics() {
            diagnostics[key] = value
        }

        return diagnostics
    }

    /// Path-derived diagnostics for the "Audio finalization failed" Sentry extras
    /// (HYPERWHISPER-F1, #1649). The extras used to carry `rawURL.path` and
    /// `dstURL.path`, and both hold the macOS account name (and, for a custom
    /// recordings folder, folder names the user chose). These values answer the
    /// same questions without any part of the path: which file kinds were
    /// involved, whether the raw file was the session temp file, and whether the
    /// destination sat in the default recordings folder. Never put a path, a
    /// trimmed path or a hash of a path in here.
    ///
    /// No key may contain "transcript", "text" or "prompt": `SentryService`
    /// turns a String under such a key into `[redacted]`. That is why the file
    /// kinds are `rawFileType` / `dstFileType` and not "...Extension", which
    /// contains "text".
    ///
    /// Pure and `nonisolated` so a test can call it off the main actor.
    nonisolated static func pathDiagnostics(
        rawURL: URL,
        dstURL: URL,
        defaultRecordingsFolder: URL?
    ) -> [String: Any] {
        let dstFolder = dstURL.deletingLastPathComponent().standardizedFileURL.path
        let dstInDefaultRecordingsFolder = defaultRecordingsFolder
            .map { $0.standardizedFileURL.path == dstFolder } ?? false

        return [
            "rawFileType": rawURL.pathExtension.lowercased(),
            "dstFileType": dstURL.pathExtension.lowercased(),
            "rawIsIncompleteName": rawURL.lastPathComponent.hasPrefix(".incomplete_"),
            "dstInDefaultRecordingsFolder": dstInDefaultRecordingsFolder
        ]
    }

    /// STILL SYNCHRONOUS ON PURPOSE. When `availableDevices` is supplied — which is
    /// what the retry-exhausted branch of `startRecording()` does — this makes no HAL
    /// calls at all beyond the transport-type lookups. The zero-argument call from
    /// `collectDiagnostics(rawURL:dstURL:duration:sessionID:)` does re-enumerate, but that is a
    /// post-failure telemetry path, not the recording-start path HYPERWHISPER-F7 is
    /// about, and its caller is a sync private helper whose own blocking filesystem
    /// reads would have to move in the same change. Left for a follow-up.
    private func collectInputDeviceDiagnostics(availableDevices: [AudioDevice]? = nil) -> [String: Any] {
        let devices = availableDevices ?? CoreAudioDeviceHelper.fetchCoreAudioInputDevices()
        let selectedDevice = deviceManager.selectedDevice
        let activeDeviceUID = deviceManager.activeInputDeviceIdentifier ?? selectedDevice?.uid ?? deviceManager.systemDefaultDeviceUID

        var diagnostics: [String: Any] = [
            "availableInputDeviceCount": devices.count,
            "availableInputDevices": summarizeDevices(devices, maxDevices: 20),
            "selectedInputDeviceName": selectedDevice?.name ?? "system_default",
            "selectedInputDeviceUID": selectedDevice?.uid ?? "system_default",
            "activeInputDeviceName": deviceManager.activeInputDeviceName,
            "activeInputDeviceUID": activeDeviceUID ?? "unknown",
            "systemDefaultInputDeviceUID": deviceManager.systemDefaultDeviceUID ?? "unknown",
            "inputVolumeScalar": deviceManager.inputVolumeScalar ?? -1
        ]

        if let selectedDevice,
           let deviceID = CoreAudioDeviceHelper.findAudioDeviceID(byUID: selectedDevice.uid) {
            diagnostics["selectedInputDeviceTransportType"] = CoreAudioDeviceHelper.transportTypeString(for: deviceID) ?? "unknown"
        }

        if let activeDeviceUID,
           let deviceID = CoreAudioDeviceHelper.findAudioDeviceID(byUID: activeDeviceUID) {
            diagnostics["activeInputDeviceTransportType"] = CoreAudioDeviceHelper.transportTypeString(for: deviceID) ?? "unknown"
        }

        return diagnostics
    }

    private func summarizeDevices(_ devices: [AudioDevice], maxDevices: Int) -> [String] {
        devices.prefix(maxDevices).map { device in
            let transport: String
            if let deviceID = CoreAudioDeviceHelper.findAudioDeviceID(byUID: device.uid),
               let transportType = CoreAudioDeviceHelper.transportTypeString(for: deviceID) {
                transport = transportType
            } else {
                transport = "unknown"
            }

            return "\(device.name) (\(transport))"
        }
    }

    /// Polls until the raw WAV file exists and has meaningful audio content.
    ///
    /// **Minimum Size Validation:**
    /// A 16kHz mono 16-bit WAV file requires:
    /// - 44 bytes for standard WAV header
    /// - 32,000 bytes per second of audio (16,000 samples × 2 bytes)
    ///
    /// We require at least 5,000 bytes (~0.15 seconds of audio) to ensure
    /// the file contains actual audio data, not just the header.
    ///
    /// **Why This Matters:**
    /// AVAudioRecorder creates the file immediately with header/buffer (often 4096 bytes),
    /// but audio data is written asynchronously. If stopRecording() is called too quickly,
    /// the file may exist but contain no audio frames.
    private func waitForRawFileReady(_ url: URL) async -> Bool {
        let fm = FileManager.default

        // Minimum file size to contain meaningful audio
        // 44 bytes header + ~0.15 seconds of 16kHz mono 16-bit audio
        let minimumAudioFileSize: Int64 = 5_000

        // Tiered backoff: 1-10 at 25ms, 11-20 at 100ms, 21-30 at 250ms
        // Total max wait ~3.75s with fewer polls than the old 40x50ms approach
        let maxAttempts = 30
        // Wall-time bound for the stalled-size early exit: if the file has a
        // nonzero but sub-threshold size that stops growing, bail once we've
        // waited this long rather than polling all the way to ~3.75s.
        let stalledExitWallMs = 400
        var totalWaitMs = 0
        var lastSize: Int64 = -1
        // Consecutive polls where the size held steady. A stalled read can just
        // be a buffer that hasn't flushed yet (one flat polling window on a slow
        // volume looks identical), so we require 3 in a row — counted only past
        // `stalledExitWallMs`, where polls are already >= 100ms apart — before
        // bailing (worst-case exit well under 1s, still far under the old
        // ~3.75s full wait).
        var stalledStableReads = 0
        var loggedTooSmall = false

        for attempt in 1...maxAttempts {
            if fm.fileExists(atPath: url.path),
               let attributes = try? fm.attributesOfItem(atPath: url.path),
               let sizeNumber = attributes[.size] as? NSNumber {
                let fileSize = sizeNumber.int64Value

                if fileSize >= minimumAudioFileSize {
                    if attempt > 1 {
                        AppLogger.audio.debug("Raw audio file ready after \(attempt) checks, \(totalWaitMs)ms (\(fileSize) bytes): \(url.lastPathComponent, privacy: .public)")
                    }
                    return true
                }

                // Log "too small" warning once when first detected
                if !loggedTooSmall && attempt >= 10 {
                    loggedTooSmall = true
                    AppLogger.audio.warning("Raw audio file still too small at check \(attempt): \(fileSize) bytes (minimum: \(minimumAudioFileSize))")
                }

                // Stalled-size early exit (wall-time bound): if the file has a
                // nonzero but sub-threshold size that hasn't grown for 3
                // consecutive polls past ~400ms (polls there are >= 100ms
                // apart, so one flat window can't fake a stall), it isn't
                // going to grow — bail now.
                if fileSize > 0, fileSize == lastSize {
                    if totalWaitMs >= stalledExitWallMs {
                        stalledStableReads += 1
                    }
                } else {
                    stalledStableReads = 0
                }
                if stalledStableReads >= 3 {
                    AppLogger.audio.warning("Raw audio file size stalled at \(fileSize) bytes past \(totalWaitMs)ms, giving up after \(attempt) attempts")
                    break
                }
                lastSize = fileSize
            }

            let sleepMs: Int
            switch attempt {
            case 1...10: sleepMs = 25
            case 11...20: sleepMs = 100
            default: sleepMs = 250
            }
            totalWaitMs += sleepMs
            try? await Task.sleep(nanoseconds: UInt64(sleepMs) * 1_000_000)
        }

        // Log final file state for diagnostics
        let fileExists = fm.fileExists(atPath: url.path)
        let finalSize: Int64
        if let attributes = try? fm.attributesOfItem(atPath: url.path),
           let sizeNumber = attributes[.size] as? NSNumber {
            finalSize = sizeNumber.int64Value
            AppLogger.audio.error("Raw audio file failed size check after \(totalWaitMs)ms: \(finalSize) bytes (minimum: \(minimumAudioFileSize))")
        } else {
            finalSize = -1
            AppLogger.audio.error("Raw audio file does not exist or unreadable: \(url.lastPathComponent, privacy: .public)")
        }

        // Add Sentry breadcrumb with detailed failure info
        if AppLogger.isErrorLoggingEnabled {
            SentryService.addBreadcrumb(
                message: "waitForRawFileReady failed",
                category: "audio.recording",
                level: .warning,
                data: [
                    "fileName": url.lastPathComponent,
                    "fileExists": fileExists,
                    "finalSizeBytes": finalSize,
                    "minimumSizeBytes": minimumAudioFileSize,
                    "attemptsUsed": maxAttempts,
                    "totalWaitMs": totalWaitMs
                ]
            )
        }

        return false
    }

    /// Get file size in bytes for a given URL
    ///
    /// - Parameter url: The file URL to check
    /// - Returns: File size in bytes, or nil if unable to determine
    private func getFileSize(at url: URL) -> Int64? {
        guard let attributes = try? FileManager.default.attributesOfItem(atPath: url.path),
              let size = attributes[.size] as? NSNumber else {
            return nil
        }
        return size.int64Value
    }

    /// Attempt M4A conversion from WAV source with up to 5 retries
    ///
    /// This is used when a WAV file exceeds 25MB and needs to be compressed
    /// for upload to transcription APIs. Uses exponential backoff between retries.
    ///
    /// - Parameters:
    ///   - sourceURL: The WAV file to convert
    ///   - destinationURL: Where to save the M4A file
    /// - Returns: ConversionRetryResult with success status and metrics
    private nonisolated func performM4AConversionWithRetries(
        from sourceURL: URL,
        to destinationURL: URL
    ) async -> ConversionRetryResult {
        let maxAttempts = 5
        var lastError: Error?

        for attempt in 1...maxAttempts {
            do {
                AppLogger.audio.info("M4A conversion attempt \(attempt)/\(maxAttempts)")

                // Remove any existing destination file
                try? FileManager.default.removeItem(at: destinationURL)

                let result = try await audioFileConverter.convertAudioToAAC(
                    from: sourceURL,
                    to: destinationURL
                )

                return ConversionRetryResult(
                    success: true,
                    attempts: attempt,
                    metrics: result,
                    lastError: nil
                )
            } catch {
                lastError = error
                AppLogger.audio.warning("M4A conversion attempt \(attempt) failed: \(error.localizedDescription, privacy: .public)")

                if attempt < maxAttempts {
                    // Exponential backoff: 100ms, 200ms, 400ms, 800ms
                    let delayMs = 100 * (1 << (attempt - 1))
                    try? await Task.sleep(nanoseconds: UInt64(delayMs) * 1_000_000)
                }
            }
        }

        AppLogger.audio.error("M4A conversion failed after \(maxAttempts) attempts")
        return ConversionRetryResult(
            success: false,
            attempts: maxAttempts,
            metrics: nil,
            lastError: lastError
        )
    }

    /// Result type for AVAssetExportSession fallback conversion
    private struct ExportSessionFallbackResult {
        let success: Bool
        let error: Error?
    }

    /// Attempt M4A conversion using AVAssetExportSession as a fallback
    ///
    /// **Purpose:**
    /// Provides a second chance for M4A conversion when the primary AVAssetReader/Writer
    /// approach fails. AVAssetExportSession uses different internal code paths and may
    /// succeed in cases where the lower-level approach fails.
    ///
    /// **Why This Fallback:**
    /// Some audio configurations can cause AVAssetWriter to fail even with valid audio.
    /// Having two independent conversion methods significantly increases reliability.
    ///
    /// - Parameters:
    ///   - sourceURL: The WAV file to convert
    ///   - destinationURL: Where to save the M4A file
    /// - Returns: ExportSessionFallbackResult with success status
    private nonisolated func performExportSessionFallback(
        from sourceURL: URL,
        to destinationURL: URL
    ) async -> ExportSessionFallbackResult {
        do {
            AppLogger.audio.info("Attempting AVAssetExportSession fallback conversion")

            // Remove any partial file from previous attempt
            try? FileManager.default.removeItem(at: destinationURL)

            _ = try await audioFileConverter.convertAudioToM4AWithExportSession(
                from: sourceURL,
                to: destinationURL
            )

            // Verify output file exists
            guard FileManager.default.fileExists(atPath: destinationURL.path) else {
                return ExportSessionFallbackResult(success: false, error: AudioError.exportFailed)
            }

            return ExportSessionFallbackResult(success: true, error: nil)
        } catch {
            AppLogger.audio.warning("AVAssetExportSession fallback failed: \(error.localizedDescription, privacy: .public)")
            return ExportSessionFallbackResult(success: false, error: error)
        }
    }

    // MARK: - Duration Timer

    /// Start timer to update recording duration
    ///
    /// **What This Does:**
    /// Creates a 0.1 second timer that updates recordingDuration based on
    /// elapsed time since recordingStartTime.
    ///
    /// **Why 0.1 seconds:**
    /// Provides smooth updates for UI without excessive timer overhead.
    private func startDurationTimer() {
        // Overlapping starts can reach STEP 7 twice. Without this, the earlier `Timer`
        // is only dropped from the property, never invalidated, so it keeps firing
        // against `recordingStartTime` forever.
        recordingTimer?.invalidate()
        recordingTimer = Timer.scheduledTimer(withTimeInterval: 0.1, repeats: true) { [weak self] _ in
            guard let self = self, let start = self.recordingStartTime else { return }
            self.recordingDuration = Date().timeIntervalSince(start)
        }
    }

    // MARK: - Silent Microphone Warning (#2411)

    /// Monotonic seconds for `silentMicWatcher`; immune to wall-clock changes.
    nonisolated private static func silentMicClock() -> TimeInterval {
        ProcessInfo.processInfo.systemUptime
    }

    /// Capture has actually started: arm the warning for this recording.
    ///
    /// Called in STEP 7 of `startRecording()`, once the recorder is live.
    func beginSilentMicrophoneWatch() {
        silentMicWatcher.start(at: Self.silentMicClock())
        publishSilentMicWarning()

        silentMicTimer?.invalidate()
        silentMicTimer = Timer.scheduledTimer(withTimeInterval: 0.1, repeats: true) { [weak self] _ in
            guard let self = self else { return }
            self.silentMicWatcher.tick(at: RecordingLifecycle.silentMicClock())
            self.publishSilentMicWarning()
            // Disarmed for the rest of this recording: nothing left to tick.
            if self.silentMicWatcher.phase == .heard {
                self.silentMicTimer?.invalidate()
                self.silentMicTimer = nil
            }
        }
    }

    /// One block's peak, from `SimpleRecorder`.
    /// Ignored while no recording is being watched.
    func observeInputPeak(dbfs: Float) {
        silentMicWatcher.observe(peakDbfs: dbfs, at: Self.silentMicClock())
        publishSilentMicWarning()
    }

    /// Stop, cancel or error: hide the warning and disarm.
    func endSilentMicrophoneWatch() {
        silentMicTimer?.invalidate()
        silentMicTimer = nil
        silentMicWatcher.stop()
        publishSilentMicWarning()
    }

    /// Publish only on change: the watcher is consulted ~40 times a second.
    private func publishSilentMicWarning() {
        let warning = silentMicWatcher.isWarning
        guard warning != isMicrophoneSilent else { return }
        isMicrophoneSilent = warning
        if warning {
            AppLogger.audio.notice("No sound from the microphone for \(SilentMicrophoneWatcher.warnAfter, privacy: .public)s of capture - showing the silent-mic warning")
        } else {
            AppLogger.audio.info("Silent-mic warning hidden")
        }
    }

    // MARK: - Background M4A Conversion

    /// Perform background WAV→M4A conversion after successful transcription
    ///
    /// **Purpose:**
    /// Converts WAV files to M4A for storage efficiency AFTER transcription completes.
    /// This ensures that transcription succeeds first (using the reliable WAV file),
    /// then we optimize storage by converting to compressed M4A.
    ///
    /// **Flow:**
    /// 1. Check if file is WAV (skip if already M4A or other format)
    /// 2. Convert WAV → M4A using AAC codec
    /// 3. On success: Update transcript's audioFilePath in Core Data, delete WAV
    /// 4. On failure: Keep WAV file (transcription already succeeded, so no data loss)
    ///
    /// **Important:**
    /// This is called from RecordingTranscriptionFlow AFTER transcription succeeds.
    /// It runs in a detached task to avoid blocking the UI.
    ///
    /// - Parameters:
    ///   - transcriptID: The Transcript object ID to update with the new file path
    ///   - wavURL: The WAV file to convert
    nonisolated func performBackgroundWAVToM4AConversion(transcriptID: NSManagedObjectID, wavURL: URL) async {
        // Only process WAV files
        guard wavURL.pathExtension.lowercased() == "wav" else {
            AppLogger.audio.debug("Skipping background M4A conversion - file is not WAV: \(wavURL.lastPathComponent, privacy: .public)")
            return
        }

        let m4aURL = wavURL.deletingPathExtension().appendingPathExtension("m4a")

        // RELIABILITY FIX: Use two-stage conversion with fallback
        // Stage 1: Try primary AVAssetReader/Writer (more control, usually works)
        // Stage 2: Try AVAssetExportSession fallback (different code path)
        // This mirrors the large-file conversion flow for consistency

        AppLogger.audio.info("Starting background WAV→M4A conversion: \(wavURL.lastPathComponent, privacy: .public)")

        // Remove any existing M4A file at destination
        try? FileManager.default.removeItem(at: m4aURL)

        // Stage 1: Try primary converter
        do {
            let (sampleRate, channels, bitrate) = try await audioFileConverter.convertAudioToAAC(
                from: wavURL,
                to: m4aURL
            )

            // Verify M4A was created successfully
            guard FileManager.default.fileExists(atPath: m4aURL.path) else {
                throw AudioError.exportFailed
            }

            // Update transcript with new path on the serial background writer.
            // A row deleted while this ran gets no M4A: it is removed (#1524).
            guard await PersistenceController.shared.adoptConvertedAudioInBackground(
                transcriptID: transcriptID,
                sourcePath: wavURL.path,
                convertedPath: m4aURL.path
            ) else {
                AppLogger.audio.info("Background WAV→M4A conversion discarded: its transcript is gone or changed")
                return
            }

            // Delete the WAV file since M4A was created successfully
            try? FileManager.default.removeItem(at: wavURL)

            let kbps = bitrate / 1000
            AppLogger.audio.info("Background WAV→M4A conversion succeeded: \(Int(sampleRate))Hz \(channels)ch @ \(kbps) kbps → \(m4aURL.lastPathComponent, privacy: .public)")

            if AppLogger.isErrorLoggingEnabled {
                SentryService.addBreadcrumb(
                    message: "Background WAV→M4A conversion succeeded",
                    category: "audio.recording",
                    data: [
                        "m4aPath": m4aURL.path,
                        "sampleRate": sampleRate,
                        "channels": channels,
                        "bitrate": bitrate
                    ]
                )
            }
            return // Success - exit early

        } catch {
            AppLogger.audio.warning("Background primary M4A conversion failed: \(error.localizedDescription, privacy: .public) - trying fallback")
        }

        // Stage 2: Try AVAssetExportSession fallback
        do {
            // Remove any partial file from failed attempt
            try? FileManager.default.removeItem(at: m4aURL)

            _ = try await audioFileConverter.convertAudioToM4AWithExportSession(
                from: wavURL,
                to: m4aURL
            )

            // Verify M4A was created successfully
            guard FileManager.default.fileExists(atPath: m4aURL.path) else {
                throw AudioError.exportFailed
            }

            // Update transcript with new path on the serial background writer.
            // A row deleted while this ran gets no M4A: it is removed (#1524).
            guard await PersistenceController.shared.adoptConvertedAudioInBackground(
                transcriptID: transcriptID,
                sourcePath: wavURL.path,
                convertedPath: m4aURL.path
            ) else {
                AppLogger.audio.info("Background WAV→M4A conversion discarded: its transcript is gone or changed")
                return
            }

            // Delete the WAV file since M4A was created successfully
            try? FileManager.default.removeItem(at: wavURL)

            AppLogger.audio.info("Background WAV→M4A conversion succeeded via fallback: \(m4aURL.lastPathComponent, privacy: .public)")

            if AppLogger.isErrorLoggingEnabled {
                SentryService.addBreadcrumb(
                    message: "Background WAV→M4A conversion succeeded (fallback)",
                    category: "audio.recording",
                    data: ["m4aPath": m4aURL.path]
                )
            }

        } catch {
            // Both methods failed - keep WAV file, transcription already succeeded
            AppLogger.audio.warning("Background M4A conversion failed (both methods), keeping WAV: \(error.localizedDescription, privacy: .public)")

            if AppLogger.isErrorLoggingEnabled {
                SentryService.addBreadcrumb(
                    message: "Background WAV→M4A conversion failed (both methods)",
                    category: "audio.recording",
                    level: .warning,
                    data: [
                        "wavPath": wavURL.path,
                        "fallbackError": error.localizedDescription
                    ]
                )
            }
        }
    }
}
