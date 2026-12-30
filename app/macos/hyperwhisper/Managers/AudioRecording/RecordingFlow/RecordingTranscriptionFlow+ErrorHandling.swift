//
//  RecordingTranscriptionFlow+ErrorHandling.swift
//  hyperwhisper
//
//  Created by modularization refactoring
//

import CoreData
import Foundation

/// The mode the user picked for a pending-file retry, after the mode that made
/// the recording was deleted (#1617). Plain values, not the Core Data `Mode`,
/// so the pick can cross into the retry's task.
struct PendingRetryModeChoice: Equatable, Sendable {
    let id: String
    let name: String
}

extension RecordingTranscriptionFlow {

    // MARK: - Error Handling

    /// Retry transcription using a previously recorded audio file that failed before transcription started
    /// - Parameter pickedMode: the mode the user chose in the recording dialog's
    ///   picker after the session's mode turned out to be deleted (#1617);
    ///   `nil` retries with the session's own mode, as before.
    func retryPendingFile(with pickedMode: PendingRetryModeChoice? = nil, persistence: PersistenceController = .shared) {
        toggleTask?.cancel()
        // A retry is a session of its own: an older retry still in flight is
        // superseded by this one and writes nothing when it ends (#1276).
        guard let appState = appState else { return }
        appState.pendingRetryNeedsModePick = false
        let identity = PendingRetryIdentity(sessionGeneration: appState.beginTranscriptionSession())
        activePendingRetry = identity
        // #1636: a Retry is a new delivery. Paste where the user is at the
        // click, as a recording start does, not into the app that was
        // frontmost when the failed recording began (minutes ago, maybe).
        // The pill is a non-activating panel, so the click leaves that app
        // frontmost.
        capturePasteTarget()
        appState.pendingRetriesRunning += 1
        toggleTask = Task {
            defer {
                appState.pendingRetriesRunning -= 1
                if activePendingRetry == identity { activePendingRetry = nil }
            }
            await retryTranscriptionFromPendingPath(identity: identity, pickedMode: pickedMode, persistence: persistence)
        }
    }

    /// Whether the dialog cancelled this retry or a newer flow took over.
    private func isPendingRetrySuperseded(_ identity: PendingRetryIdentity) -> Bool {
        guard let appState = appState else { return true }
        let superseded = identity.isSuperseded(
            currentSessionGeneration: appState.transcriptionSessionGeneration
        )
        if superseded {
            AppLogger.audio.info("Pending-file retry superseded by a newer flow; leaving shared state to it")
        }
        return superseded || activePendingRetry != identity
    }

    /// The mode a pending-file retry transcribes with, or `nil` when the user
    /// must pick one first (#1617).
    ///
    /// Looks the mode up by id ONLY, and NEVER falls back to a mode found by
    /// name or to the default mode: on a fresh install the default is the
    /// Cloud mode "Hyper", so a deleted on-device mode would otherwise send
    /// the audio to HyperWhisper Cloud without asking. Same rule as History's
    /// Retry (`TranscriptionRetryController`, #1440). A session mode that
    /// still exists resolves by its id, as before.
    ///
    /// No name step, for the session mode or a PICKED one: if the mode was
    /// deleted, another mode with the same name (maybe a Cloud mode the user
    /// created or imported since) must not stand in for it. An empty session
    /// id (no app state, a cleared selection) has no mode to match either: a
    /// name then ("Default", or "") could only reach some other mode. `nil`
    /// opens the picker and nothing is sent.
    static func resolvePendingRetryMode(
        pickedMode: PendingRetryModeChoice?,
        sessionModeId: String,
        persistence: PersistenceController = .shared
    ) async -> Mode? {
        let id = pickedMode?.id ?? sessionModeId
        guard !id.isEmpty else { return nil }
        return await persistence.resolveTranscriptionModeInBackground(
            id: id,
            fallbackName: "",
            allowNameFallback: false,
            allowDefaultFallback: false
        )
    }

    private func retryTranscriptionFromPendingPath(
        identity: PendingRetryIdentity,
        pickedMode: PendingRetryModeChoice?,
        persistence: PersistenceController
    ) async {
        guard !isPendingRetrySuperseded(identity) else { return }

        guard
            let appState = appState,
            let path = appState.pendingRetryAudioPath
        else { return }

        let audioURL = URL(fileURLWithPath: path)
        let exists = FileManager.default.fileExists(atPath: audioURL.path)
        let readable = FileManager.default.isReadableFile(atPath: audioURL.path)

        guard exists && readable else {
            await MainActor.run {
                appState.pendingRetryAudioPath = nil
                appState.recordingState = .idle
                appState.lastTranscription = "Error: \("recording.retry.failed.missing".localized)"
                appState.lastTranscriptionIsError = true
                appState.showRecordingDialog = true
            }
            return
        }

        let resolvedMode = await Self.resolvePendingRetryMode(
            pickedMode: pickedMode,
            sessionModeId: activeSessionModeId,
            persistence: persistence
        )
        await retryAfterModeLookup(resolvedMode, audioURL: audioURL, identity: identity, persistence: persistence)
    }

    func retryAfterModeLookup(
        _ resolvedMode: Mode?,
        audioURL: URL,
        identity: PendingRetryIdentity,
        persistence: PersistenceController
    ) async {
        // The lookup suspends. History can delete the audio even if the mode
        // still exists, or a new dictation can take over the dialog.
        let path = audioURL.path
        guard !isPendingRetrySuperseded(identity), let appState, appState.pendingRetryAudioPath == path else { return }
        guard FileManager.default.fileExists(atPath: path) else {
            appState.pendingRetryAudioPath = nil
            appState.showRecordingDialog = false
            return
        }

        // #1617: the mode was deleted (or the picked one was deleted since).
        // Send nothing and ask: the dialog shows a mode picker and retries with
        // the user's pick. `pendingRetryAudioPath` is left alone, so the audio
        // is kept whether the user picks a mode or dismisses the picker.
        guard let transcriptionMode = resolvedMode else {
            AppLogger.audio.warning("Pending-file retry: its mode no longer exists; asking the user to pick one, no request sent")
            appState.pendingRetryNeedsModePick = true
            appState.showRecordingDialog = true
            return
        }

        let recordingID = await persistence.recordingIDForSend(
            of: await appState.pendingRetryFailedRowWrite?.value,
            fallback: appState.pendingRetryRecordingID
        )
        guard !isPendingRetrySuperseded(identity), !appState.pendingRetryDeleted else { return }

        // #1636: the clipboard snapshot the paste's restore writes back, taken
        // now, as a recording start takes it. The failed recording's snapshot
        // is as old as that recording: restoring it would overwrite anything
        // the user copied since. Only here, once a request will be sent: the
        // exits above paste nothing.
        await AccessibilityHelper.shared.startRecordingSession()

        // The clipboard read suspends (up to 1 s); a newer flow may own the
        // dialog now, and took its own snapshot.
        guard !isPendingRetrySuperseded(identity), !appState.pendingRetryDeleted else { return }

        appState.recordingState = .transcribing
        appState.showRecordingDialog = true
        defer {
            if appState.pendingRetryDeleted, !isPendingRetrySuperseded(identity) {
                appState.recordingState = .idle
            }
        }

        do {
            guard let transcriptionMgr = transcriptionPipeline else {
                throw AudioError.noTranscriptionPipeline
            }

            let transcriptionResult = try await transcriptionMgr.transcribeWithDetails(
                audioURL: audioURL,
                mode: transcriptionMode,
                recordingSession: nil,
                applicationContext: capturedApplicationContext,
                recordingID: recordingID
            )

            // A newer flow owns the dialog, the state and the session mode now.
            guard !isPendingRetrySuperseded(identity) else { return }
            guard !appState.pendingRetryDeleted else { return }
            try Task.checkCancellation()

            // #1636: the write of the History row saved for THIS file when it
            // could not be read. Taken before the path is cleared below (which
            // drops it); awaited by the save, so a row that has not landed yet
            // is still the one completed.
            let failedRowWrite = appState.pendingRetryAudioPath == path
                ? appState.pendingRetryFailedRowWrite
                : nil
            // A retry that hears no speech keeps the row failed, with the
            // "no speech" reason, instead of a blank completed row (#1815).
            // Nothing is delivered; the catch below saves and shows the error.
            try transcriptionResult.throwIfNoSpeech()

            // Deliver like a dictation (paste, clipboard fallback, the pill's
            // "Pasted!" only after a real paste), then save. Before #1636 the
            // retry only set the text: nothing was pasted, copied or saved.
            let pasteStart = Date()
            appState.lastTranscription = transcriptionResult.text
            appState.recordingState = .idle
            // The recording's session ended at its stop: no onboarding
            // gate of its own is left, and a newer session would have
            // superseded this retry.
            deliverBatchTranscript(
                transcriptionResult,
                transcriptionMode: transcriptionMode,
                sessionStartedSuppressed: false,
                trigger: .unknown,
                pasteStart: pasteStart
            )
            clearActiveSessionMode()

            let savedTranscriptID = await Self.savePendingRetryTranscript(
                transcriptionResult,
                failedRowWrite: failedRowWrite,
                audioURL: audioURL,
                modeName: transcriptionMode.name,
                recordingID: recordingID,
                persistence: persistence,
                canCreateFallback: { appState.pendingRetryAudioPath == path },
                wasDeleted: { appState.pendingRetryAudioPath == path && appState.pendingRetryDeleted }
            )

            // History needs the path throughout the save. A newer retry may own it now.
            if activePendingRetry == identity, appState.pendingRetryAudioPath == path {
                guard !appState.pendingRetryDeleted else { return }
                appState.pendingRetryAudioPath = nil
            }

            // Same storage step as a dictation's success: the row now holds a
            // completed transcript, so its WAV may be compressed to M4A.
            if audioURL.pathExtension.lowercased() == "wav",
               settingsManager?.storeAsM4A == true,
               let savedTranscriptID {
                Task {
                    await recordingLifecycle.performBackgroundWAVToM4AConversion(
                        transcriptID: savedTranscriptID,
                        wavURL: audioURL
                    )
                }
            }
        } catch {
            // Superseded: the newer flow's own request cancelled this one (or it
            // failed while the newer flow ran). Its error is not the user's.
            guard !isPendingRetrySuperseded(identity), !appState.pendingRetryDeleted else { return }

            // A missing model names the mode that uses it, in the row's
            // reason and the dialog (#1518).
            let failure = TranscriptionError.attachingMode(transcriptionMode.name, to: error)

            // Every failure, an empty result or an engine that threw (Whisper
            // throws `.noSpeechDetected` itself), fails the History row with
            // its reason and counts the retry (#1815).
            if !(error is CancellationError) {
                let failedRowWrite = appState.pendingRetryAudioPath == path
                    ? appState.pendingRetryFailedRowWrite
                    : nil
                let failedTranscriptID = await Self.savePendingRetryFailure(
                    failure,
                    failedRowWrite: failedRowWrite,
                    audioURL: audioURL,
                    modeName: transcriptionMode.name,
                    transcriptionProvider: FileTranscriptionFlow.failedRowProvider(
                        for: error,
                        modelId: transcriptionMode.model
                    ),
                    recordingID: recordingID,
                    persistence: persistence,
                    canCreateFallback: { appState.pendingRetryAudioPath == path },
                    wasDeleted: { appState.pendingRetryAudioPath == path && appState.pendingRetryDeleted }
                )

                // The save suspends; a newer flow may own the dialog now.
                guard !isPendingRetrySuperseded(identity), !appState.pendingRetryDeleted else { return }

                // The next Retry of this file updates the row just saved, not
                // a new one per attempt.
                if let failedTranscriptID, appState.pendingRetryAudioPath == path {
                    appState.pendingRetryFailedRowWrite = Task { failedTranscriptID }
                }
            }

            appState.recordingState = .idle
            appState.lastTranscription = "Error: \(failure.localizedDescription)"
            appState.lastTranscriptionIsError = true
            if let typed = failure as? TranscriptionError, case .modelNotDownloaded = typed {
                appState.showInlineError(typed, modelID: transcriptionMode.model)
                appState.lastTranscriptionHasModelToast = true
            }
            appState.showRecordingDialog = true
        }
    }

    /// Handle recording start failures
    func handleRecordingStartFailure(_ failure: Error) async {
        // Keep the original AudioError, NSError code and user-facing message.
        let gateFailure = failure as? RecorderStartGate.Failure
        let error: Error = gateFailure == nil ? failure : AudioError.audioSystemNotResponding
        let (message, microphoneInUse) = messageForRecordingStartError(error)

        if error is CancellationError {
            AppLogger.audio.info("Recording start cancelled")
        } else if microphoneInUse {
            AppLogger.audio.warning("Recording start blocked: microphone busy")
        } else {
            var metadata = recordingStartFailureMetadata(error: error)
            if let gateFailure { metadata.merge(gateFailure.metadata) { _, value in value } }
            // Recorder initialization errors can embed a file path in their reason.
            let reported: Error
            if case .recordingFailed? = error as? AudioError {
                reported = SentryService.identifierOnlyError(error)
            } else {
                reported = error
            }
            AppLogger.logAudioError("Failed to start recording", error: reported, metadata: metadata)
        }

        powerActivityManager.endPowerActivity()
        AccessibilityHelper.shared.endRecordingSession()
        await cleanupFailedRecordingAttempt()
        clearActiveSessionMode()

        appState?.recordingState = .idle
        appState?.showRecordingDialog = false
        appState?.showError(message)
        currentRecordingAttemptId = nil
        currentRecordingTriggerSource = .unknown
        sessionStartedWithTextDeliverySuppressed = false
    }

    private func recordingStartFailureMetadata(error: Error) -> [String: Any] {
        var metadata: [String: Any] = [:]

        metadata["recordingAttemptId"] = currentRecordingAttemptId ?? "none"
        metadata["recordingTriggerSource"] = currentRecordingTriggerSource.rawValue
        metadata["permissionStatus"] = permissionManager.currentAuthorizationStatusString()
        metadata["hasMicrophonePermission"] = permissionManager.hasMicrophonePermission
        metadata["recordingLifecycleHasPermission"] = recordingLifecycle.hasMicrophonePermission

        let selectedDevice = recordingLifecycle.deviceManager.selectedDevice
        if let uid = selectedDevice?.uid,
           let deviceID = CoreAudioDeviceHelper.findAudioDeviceID(byUID: uid) {
            metadata["selectedDeviceTransportType"] = CoreAudioDeviceHelper.transportTypeString(for: deviceID) ?? "unknown"
        }

        // PRIVACY: the folder PATH is never sent. The default is
        // `~/Documents/hyperwhisper/recordings`, so the raw string carries the
        // account name, and `SentryService.beforeSend` only redacts extras whose
        // KEY matches transcript/text/prompt — it never looks at values. The two
        // booleans below carry the diagnostic value the path was carrying:
        // "did the user move this folder, and is it off the home volume".
        let recordingsFolder = settingsManager?.recordingsFolder ?? ""
        let defaultRecordingsFolder = StorageSettingsManager.defaultRecordingsFolderURL?.path
        metadata["recordingsFolderIsDefault"] = !recordingsFolder.isEmpty && recordingsFolder == defaultRecordingsFolder
        metadata["recordingsFolderIsInHome"] = recordingsFolder.hasPrefix(NSHomeDirectory() + "/")
        if recordingsFolder.isEmpty {
            metadata["recordingsFolderWritable"] = false
            metadata["recordingsFolderExists"] = false
        } else {
            metadata["recordingsFolderWritable"] = FileManager.default.isWritableFile(atPath: recordingsFolder)
            var isDir: ObjCBool = false
            let exists = FileManager.default.fileExists(atPath: recordingsFolder, isDirectory: &isDir)
            metadata["recordingsFolderExists"] = exists
            metadata["recordingsFolderIsDirectory"] = isDir.boolValue
            if let attrs = try? FileManager.default.attributesOfFileSystem(forPath: recordingsFolder),
               let freeBytes = attrs[.systemFreeSize] as? NSNumber {
                metadata["recordingsFolderFreeBytes"] = freeBytes.int64Value
            }
        }

        metadata["recordingLifecycleIsRecording"] = recordingLifecycle.isRecording
        metadata["toggleTaskCancelled"] = toggleTask?.isCancelled ?? false
        metadata["recordingState"] = safeRecordingStateLabel(appState?.recordingState)

        let mediaControlMode = settingsManager?.audio.mediaControlMode.rawValue ?? "unknown"
        metadata["mediaControlMode"] = mediaControlMode
        metadata["autoIncreaseMicVolume"] = settingsManager?.autoIncreaseMicVolume ?? false

        let deviceManager = recordingLifecycle.deviceManager
        let systemDefaultUID = deviceManager.systemDefaultDeviceUID
        let activeUID = deviceManager.activeInputDeviceIdentifier ?? selectedDevice?.uid ?? systemDefaultUID
        metadata["activeDeviceIsDefault"] = (activeUID != nil && activeUID == systemDefaultUID)

        let activeDeviceID = activeUID
            .flatMap { CoreAudioDeviceHelper.findAudioDeviceID(byUID: $0) }
            ?? CoreAudioDeviceHelper.getSystemDefaultInputDeviceID()
        if let activeDeviceID = activeDeviceID {
            if let transport = CoreAudioDeviceHelper.transportTypeString(for: activeDeviceID) {
                metadata["activeDeviceTransportType"] = transport
            }
            if let format = CoreAudioDeviceHelper.copyInputStreamFormat(for: activeDeviceID) {
                metadata["inputSampleRateHz"] = format.sampleRate
                metadata["inputChannelCount"] = format.channels
                metadata["inputBitDepth"] = format.bitDepth
                metadata["inputIsFloat"] = format.isFloat
            }
        }

        let availableDevices = deviceManager.availableDevices
        metadata["availableInputDeviceCount"] = availableDevices.count

        metadata["recordingFailureStage"] = recordingFailureStage(for: error)

        let nsError = error as NSError
        metadata["errorDomain"] = nsError.domain
        metadata["errorCode"] = nsError.code
        return metadata
    }

    private func recordingFailureStage(for error: Error) -> String {
        if error is CancellationError {
            return "cancelled"
        }

        if let audioError = error as? AudioError {
            switch audioError {
            case .noMicrophoneAvailable:
                return "no_microphone"
            case .audioSystemNotResponding:
                return "audio_system_not_responding"
            case .recordingFailed(let reason):
                if reason == "Failed to start recording" {
                    return "record_start_failed"
                }
                return "recorder_init_failed"
            default:
                return "audio_error"
            }
        }

        return "unknown"
    }

    private func safeRecordingStateLabel(_ state: RecordingState?) -> String {
        guard let state else { return "unknown" }
        switch state {
        case .idle:
            return "idle"
        case .recording:
            return "recording"
        case .processing:
            return "processing"
        case .transcribing:
            return "transcribing"
        case .postProcessing:
            return "post_processing"
        case .complete:
            return "complete"
        case .error:
            return "error"
        }
    }

    /// Clean up after failed recording start
    ///
    /// **What This Does:**
    /// Removes all resources created during failed recording attempt:
    /// 1. Delete the RecordingSession entity from Core Data
    /// 2. Delete the incomplete .caf file from disk
    /// 3. Restore previous system default input device
    /// 4. Clear transient state (app context, PIDs)
    /// 5. Disable cancel keyboard shortcut
    ///
    /// **Why This Matters:**
    /// A failed recording start still creates a RecordingSession in Core Data
    /// and writes a temp .caf file before the engine starts. Without cleanup:
    /// - Orphaned Core Data entities trigger false crash recovery
    /// - Temp files accumulate on disk
    /// - Device override persists incorrectly
    /// - Cancel shortcut stays active when idle
    private func cleanupFailedRecordingAttempt() async {
        // STEP 1: Delete incomplete recording session from Core Data
        // This also removes the associated .incomplete_*.caf file
        await recordingLifecycle.sessionManager.deleteCurrentSession()
        recordingLifecycle.cleanupFailedStartArtifacts()

        // STEP 2: Clear transient state
        capturedApplicationContext = nil
        previousFrontmostPID = nil
        previousFrontmostBundleID = nil

        // STEP 3: Disable cancel shortcut
        CancelRecordingShortcut.setActive(false)
        appState?.showCancelConfirmation = false

        AppLogger.audio.debug("🧹 Cleaned up failed recording attempt")
    }

    /// Map errors to user-friendly messages
    private func messageForRecordingStartError(_ error: Error) -> (message: String, microphoneInUse: Bool) {
        if let audioError = error as? AudioError {
            return (audioError.localizedDescription, false)
        }

        let nsError = error as NSError
        let domain = nsError.domain

        if domain == NSOSStatusErrorDomain ||
            domain == NSPOSIXErrorDomain ||
            domain == "com.apple.coreaudio.avfaudio" ||
            domain == "AVAudioSessionErrorDomain" {
            return ("audio.error.microphoneInUse".localized, true)
        }

        return (error.localizedDescription, false)
    }

    /// Handle transcription errors with appropriate UI updates.
    ///
    /// UI state is updated on the main actor FIRST (mirroring the success path) so
    /// the error surfaces immediately even when the serial writer is busy; the
    /// failed-status write then goes to the background writer via the transcript's
    /// object ID. For the retry reference we resolve the now-failed transcript on
    /// the view context AFTER awaiting the writer (auto-merge has applied the
    /// failed status by then).
    /// - Parameter modeIdentity: the provider axis the no-speech diagnostic
    ///   groups on, snapshotted off the Core Data `Mode` by the caller (which is
    ///   where the resolved mode is in scope). Value-typed and `Sendable` so it
    ///   can cross onto the detached capture task.
    func handleTranscriptionError(
        _ error: Error,
        processingTranscriptID: NSManagedObjectID?,
        modeIdentity: NoSpeechModeIdentity?,
        attemptDiagnostics: TranscriptionAttemptDiagnostics?,
        providerFailed: Bool,
        duration: TimeInterval,
        audioURL: URL
    ) {
        // HYPERWHISPER-EX: `TranscriptionPipeline` deliberately excludes
        // `.noSpeechDetected` from Sentry capture as "user-recoverable", which
        // also hid every case where the audio DID contain speech and a provider
        // returned an empty transcript anyway. Windows measures that cohort and
        // it is real (57 backend-confirmed events / 90 days, median peak
        // -18.47 dBFS, across Deepgram and ElevenLabs); macOS reported nothing.
        //
        // `TranscriptionDiagnosticsService` is the narrow reporting path: it
        // measures the audio and skips genuine silence, so the pipeline's
        // blanket exclusion stays and the common case still produces no event.
        // It subsumes the previous mic-auto-boost-only capture — that signal
        // now rides along as the `mic_boost_failed` tag, so a quiet recording
        // caused by a failed boost stays distinguishable from a provider fault.
        // An empty successful result also fails the row, but has no provider
        // failure snapshot and must not be reported as a backend rejection.
        if providerFailed, let te = error as? TranscriptionError, case .noSpeechDetected = te {
            let micBoostFailed = recordingLifecycle.lastMicBoostFailed
            let deviceName = recordingLifecycle.deviceManager.activeInputDeviceName
            Task.detached(priority: .utility) {
                await TranscriptionDiagnosticsService.captureNoSpeechDiagnostic(
                    audioURL: audioURL,
                    fallbackDurationSeconds: duration,
                    modeIdentity: modeIdentity,
                    attemptDiagnostics: attemptDiagnostics,
                    diagnosticStage: "live_recording",
                    diagnosticSource: "provider_no_speech",
                    error: te,
                    // Reaching here means the provider itself reported no-speech:
                    // `.noSpeechDetected` is what `RustRetry` maps the provider's
                    // `.NoSpeech` to, and what `LibWhisperProvider` throws for an
                    // empty local transcript. The literal used to sit inside the
                    // classifier; it belongs here, at the site that knows.
                    //
                    // `emptyTranscriptWithoutFlag` is left at its default: the
                    // error case carries no associated value, so macOS cannot
                    // distinguish the two producers and arm 3 of the shared
                    // classifier is unreachable here. See the parameter's doc
                    // comment on `captureNoSpeechDiagnostic`.
                    backendNoSpeechDetected: true,
                    inputDeviceName: deviceName,
                    micBoostFailed: micBoostFailed
                )
            }
        }

        // Issue #1518: a missing model names the mode that uses it, in the alert,
        // the dialog and the row's reason. Read now, before the session mode is
        // cleared below. The logs keep `error`: a mode name is user-typed text.
        let failure = TranscriptionError.attachingMode(appState?.currentSessionModeName, to: error)
        // The engine the mode routes to, so the failed row shows which one
        // failed, worded as a completed row words it.
        let failedRowProvider = FileTranscriptionFlow.failedRowProvider(for: error, modelId: modeIdentity?.localEngine)

        let isNetworkOutage: Bool
        if let transcriptionError = error as? TranscriptionError, case .transientNetwork = transcriptionError {
            isNetworkOutage = true
        } else if let cloudError = error as? HyperWhisperCloudError, case .transientNetwork = cloudError {
            isNetworkOutage = true
        } else if let urlError = error as? URLError {
            switch urlError.code {
            case .notConnectedToInternet, .networkConnectionLost, .cannotFindHost, .cannotConnectToHost, .dnsLookupFailed:
                isNetworkOutage = true
            default:
                isNetworkOutage = false
            }
        } else {
            isNetworkOutage = false
        }

        // Special case: streaming interrupted - keep partial text
        if let te = error as? TranscriptionError, case .streamingInterrupted = te {
            Task {
                await MainActor.run {
                    appState?.recordingState = .idle

                    // CRITICAL: Disable cancel shortcut on error
                    CancelRecordingShortcut.setActive(false)
                    clearActiveSessionMode()

                    powerActivityManager.endPowerActivity()
                }
                if let processingTranscriptID {
                    await PersistenceController.shared.markTranscriptFailedInBackground(
                        transcriptID: processingTranscriptID,
                        failedReason: te.localizedDescription,
                        errorText: "Transcription failed: \(te.localizedDescription)",
                        transcriptionProvider: failedRowProvider
                    )
                }
            }
            AppLogger.audio.warning("⚠️ Streaming interrupted; kept partial text on screen")
        } else {
            // Handle generic transcription failure
            Task {
                await MainActor.run {
                    appState?.recordingState = .idle
                    appState?.lastTranscription = "Error: \(failure.localizedDescription)"
                    appState?.lastTranscriptionIsError = true
                    if isNetworkOutage {
                        appState?.errorMessage = ""
                        appState?.showErrorAlert = false
                    } else if let typed = failure as? TranscriptionError, case .modelNotDownloaded = typed {
                        appState?.showInlineError(typed, modelID: modeIdentity?.localEngine)
                        appState?.lastTranscriptionHasModelToast = true
                    } else {
                        appState?.showError(failure.localizedDescription)
                    }

                    // CRITICAL: Disable cancel shortcut on error
                    CancelRecordingShortcut.setActive(false)
                    clearActiveSessionMode()

                    // Sentry capture handled in TranscriptionPipeline to avoid duplicates.

                    powerActivityManager.endPowerActivity()
                }
                if let processingTranscriptID {
                    await PersistenceController.shared.markTranscriptFailedInBackground(
                        transcriptID: processingTranscriptID,
                        failedReason: failure.localizedDescription,
                        errorText: "Transcription failed: \(failure.localizedDescription)",
                        transcriptionProvider: failedRowProvider
                    )
                }
                if !isNetworkOutage, let processingTranscriptID {
                    await MainActor.run {
                        // Store reference to failed transcript for retry.
                        // Resolve on the view context AFTER awaiting the writer, so
                        // auto-merge has applied the failed status by now.
                        // NOTE: `lastFailedTranscript` currently has no readers — the
                        // Retry button uses `pendingRetryAudioPath` — but it's kept
                        // honest for the existing AppState contract.
                        if let failed = (try? PersistenceController.shared.container.viewContext.existingObject(with: processingTranscriptID)) as? Transcript {
                            appState?.lastFailedTranscript = failed
                        }
                    }
                }
            }
            let error = SentryService.identifierOnlyError(error)
            AppLogger.audio.error("❌ Transcription error: \(error)")
        }
    }
}
