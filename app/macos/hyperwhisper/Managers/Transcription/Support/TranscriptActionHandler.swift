//
//  TranscriptActionHandler.swift
//  hyperwhisper
//
//  TRANSCRIPT ACTION HANDLER
//  Centralized handler for all transcript-related actions (retry, delete, copy, etc.)
//  This ensures consistent behavior between detail view buttons and context menu actions.
//
//  Architecture:
//  - Single source of truth for transcript operations
//  - Manages operation state (loading, error states)
//  - Coordinates with TranscriptionPipeline for retry logic
//  - Handles user confirmations and error alerts
//

import SwiftUI
import CoreData
import AppKit

/// Centralized handler for transcript actions
@MainActor
class TranscriptActionHandler: ObservableObject {
    
    // MARK: - Published Properties
    
    /// Currently retrying transcripts (by ID) to show progress indicators
    @Published var retryingTranscripts: Set<UUID> = []
    
    /// Currently deleting transcripts (by ID) to disable UI during deletion
    @Published var deletingTranscripts: Set<UUID> = []
    
    /// Error messages for display
    @Published var lastError: String?

    // MARK: - Running Retry Tasks

    /// One running retry: how to cancel it, and a token naming this run.
    private struct RunningRetry {
        let token: UUID
        let cancel: () -> Void
    }

    /// The running retry transcriptions of each row, by the row's ID: the new
    /// row of a "Retry with" (#1458), or the failed row a plain Retry reuses
    /// (#1743). A list, because History and the recording dialog each have a
    /// handler that can retry the same row at once.
    ///
    /// Deleting the row must cancel its transcription, or the job runs on for
    /// minutes with nothing to write to. Static, because History keeps its
    /// handler in `@State` (closing and reopening the window makes a new
    /// handler, and its delete must still find the task), and the recording
    /// dialog's Retry runs on a handler of its own.
    private static var retryTasks: [UUID: [RunningRetry]] = [:]

    /// Remember a running retry transcription for this row. `token` names
    /// this run, so finishing it untracks only this run, not another of the row.
    static func trackRetryTask<Success: Sendable, Failure: Error>(_ task: Task<Success, Failure>, for transcriptId: UUID, token: UUID) {
        retryTasks[transcriptId, default: []].append(RunningRetry(token: token, cancel: { task.cancel() }))
    }

    /// Forget a finished retry transcription; other runs of the row stay tracked.
    static func untrackRetryTask(for transcriptId: UUID, token: UUID) {
        guard var running = retryTasks[transcriptId] else { return }
        running.removeAll { $0.token == token }
        retryTasks[transcriptId] = running.isEmpty ? nil : running
    }

    /// True while a retry transcription for this row is tracked.
    static func hasRetryTask(for transcriptId: UUID) -> Bool {
        retryTasks[transcriptId] != nil
    }

    /// Cancel every running retry transcription of this row, if any.
    /// Cancelling the task stops the engine too (`TranscriptionPipeline.value(of:)`, #1507).
    /// It cancels only this row's own runs: a newer dictation that took the
    /// pipeline over runs in a task of its own and is left alone (#1425).
    static func cancelRetryTask(for transcriptId: UUID) {
        guard let running = retryTasks.removeValue(forKey: transcriptId) else { return }
        running.forEach { $0.cancel() }
        AppLogger.ui.info("Cancelled the retry transcription of a deleted transcript")
    }

    // MARK: - Dependencies
    
    private let transcriptionPipeline: TranscriptionPipeline
    private let persistenceController: PersistenceController
    
    // MARK: - Initialization
    
    init(transcriptionPipeline: TranscriptionPipeline, 
         persistenceController: PersistenceController = .shared) {
        self.transcriptionPipeline = transcriptionPipeline
        self.persistenceController = persistenceController
    }
    
    // MARK: - Retry Action

    /// How a plain Retry ended.
    enum RetryOutcome: Equatable {
        case succeeded
        /// It failed or could not start; `lastError` says why.
        case failed
        /// Deleting the row stopped it (#1743): a quiet cancel, not an error,
        /// and `lastError` stays nil.
        case stoppedByDelete
        /// A file job was running and the user kept it (#1425): this retry
        /// never started, the row is untouched, and `lastError` stays nil.
        case keptRunningJob
        /// A newer file job replaced it, by the user's choice (#1425). The row
        /// is back to what it was before the retry (`TranscriptionRetryController`
        /// restores it), with no alert.
        case replacedByNewerJob
    }

    /// Retry a failed transcription
    /// - Parameter transcript: The transcript to retry
    /// - Returns: Success status
    @discardableResult
    func retryTranscription(_ transcript: Transcript) async -> Bool {
        await retryTranscriptionOutcome(transcript) == .succeeded
    }

    /// Retry a failed transcription, telling a failure apart from a stop by
    /// the row's delete (the recording dialog shows no error for the latter).
    func retryTranscriptionOutcome(_ transcript: Transcript) async -> RetryOutcome {
        // VALIDATION PHASE:
        // Check if we can retry this transcript
        guard canRetry(transcript) else {
            // Say so: the History context menu has no other place to show it (#1455).
            let message = HistoryRetryAction(for: transcript) == .chooseMode
                ? TranscriptionRetryError.originalModeDeleted.localizedDescription
                : "transcripts.error.cannotRetry".localized
            lastError = message
            await showRetryErrorAlert(message)
            return .failed
        }
        
        // Check if already retrying
        guard let transcriptId = transcript.id,
              !retryingTranscripts.contains(transcriptId) else {
            return .failed
        }
        
        // UI STATE UPDATE:
        // Mark as retrying to show progress indicator
        guard let transcriptId = transcript.id else {
            lastError = "transcripts.error.invalidId".localized
            return .failed
        }
        // A retry is a file job: if one is running, ask before this one
        // replaces it, and before the row changes at all (#1425).
        let pipeline = transcriptionPipeline
        guard let fileJob = await pipeline.fileJobs.begin() else {
            return .keptRunningJob
        }
        defer { pipeline.fileJobs.end(fileJob) }
        // The same row may have been retried while the question was up.
        guard !retryingTranscripts.contains(transcriptId) else {
            return .failed
        }

        retryingTranscripts.insert(transcriptId)
        lastError = nil

        // RETRY EXECUTION:
        // Use TranscriptionPipeline's retry logic, in a task kept by the row's
        // ID so deleting the row cancels it (#1743)
        let retryTask = Task {
            try await pipeline.retryTranscription(for: transcript)
        }
        let retryToken = UUID()
        Self.trackRetryTask(retryTask, for: transcriptId, token: retryToken)
        defer { Self.untrackRetryTask(for: transcriptId, token: retryToken) }
        fileJob.onCancel { retryTask.cancel() }

        do {
            _ = try await retryTask.value

            // SUCCESS HANDLING:
            // Remove from retrying set
            retryingTranscripts.remove(transcriptId)

            // Show success feedback (optional)
            AppLogger.ui.info("Successfully retried transcription")
            
            return .succeeded
        } catch {
            // ERROR HANDLING:
            // Remove from retrying set and show error
            retryingTranscripts.remove(transcriptId)

            // A delete cancelled this retry (#1743): the row is gone, so no alert.
            if transcript.retryWasStoppedByDelete(taskCancelled: retryTask.isCancelled) {
                // A newer file job cancelled it instead (#1425). The row is still
                // here, and the retry controller already put it back as it was
                // before the retry: a completed or failed row keeps its text.
                if fileJob.isCancelled, !transcript.isDeleted, transcript.managedObjectContext != nil {
                    AppLogger.ui.info("Retry stopped: a newer file job replaced it")
                    return .replacedByNewerJob
                }
                AppLogger.ui.info("Retry stopped: its transcript was deleted")
                return .stoppedByDelete
            }

            // The row's Reason: a too-short file gets the file wording (#1836),
            // a missing model names the row's mode (#2189).
            let errorMessage = TranscriptionRetryController.failedRow(
                after: TranscriptionError.attachingMode(transcript.modeRelationship?.name ?? transcript.mode, to: error),
                audioDuration: transcript.duration
            ).failedReason
            lastError = errorMessage
            
            // Show error alert
            await showRetryErrorAlert(errorMessage)
            
            // The engine's own error: a mode name is user-typed text.
            AppLogger.ui.error("Retry failed: \(AppLogger.errorSummary(error), privacy: .public)")
            
            return .failed
        }
    }
    
    /// Retry a transcription with a specific mode (creates a new transcript)
    /// - Parameters:
    ///   - transcript: The original transcript to retry
    ///   - mode: The new mode to use for transcription
    /// - Returns: Success status
    @discardableResult
    func retryTranscription(_ transcript: Transcript, with mode: Mode) async -> Bool {
        // A menu built before the mode was deleted can still hand it over. Its
        // nil model would route the audio to Cloud (#1620), so send nothing.
        guard RetryModeChoices.isLive(mode) else {
            let message = "recording.retry.modeDeleted".localized
            lastError = message
            await showRetryErrorAlert(message)
            return false
        }

        // VALIDATION:
        // Check if audio file exists
        guard let originalAudioPath = transcript.audioFilePath,
              FileManager.default.fileExists(atPath: originalAudioPath) else {
            // Say so: nothing in History reads lastError, so a bare return
            // swallowed the click (#1455).
            let message = "transcripts.error.cannotRetry".localized
            lastError = message
            await showRetryErrorAlert(message)
            return false
        }

        // A file job is already running: ask before this one replaces it, and
        // before any audio is copied or a row is made (#1425).
        let pipeline = transcriptionPipeline
        guard let fileJob = await pipeline.fileJobs.begin() else {
            return false
        }
        // The mode can be deleted while the question is up.
        guard RetryModeChoices.isLive(mode) else {
            pipeline.fileJobs.end(fileJob)
            let message = "recording.retry.modeDeleted".localized
            lastError = message
            await showRetryErrorAlert(message)
            return false
        }

        // PREPARATION:
        // 1. Create a duplicate of the audio file
        // 2. Create a new transcript entry
        
        let originalURL = URL(fileURLWithPath: originalAudioPath)
        let fileExtension = originalURL.pathExtension
        let newFileName = UUID().uuidString + "." + fileExtension
        let newAudioURL = originalURL.deletingLastPathComponent().appendingPathComponent(newFileName)
        
        do {
            try FileManager.default.copyItem(at: originalURL, to: newAudioURL)
            AppLogger.ui.info("Duplicated audio file for retry: \(newAudioURL.lastPathComponent)")
        } catch {
            AppLogger.ui.error("Failed to duplicate audio file: \(error.localizedDescription)")
            pipeline.fileJobs.end(fileJob)
            let message = error.localizedDescription
            lastError = message
            await showRetryErrorAlert(message)
            return false
        }
        
        // Create new transcript in processing state
        let recordingID = transcript.recordingIDForCopy()
        let newTranscript = persistenceController.createProcessingTranscript(
            duration: transcript.duration,
            mode: mode.name,
            audioFilePath: newAudioURL.path,
            recordingID: recordingID
        )
        
        PersistenceController.announceHandledInHistory(audioPaths: [originalAudioPath])

        // EXECUTION:
        // Run transcription with the new mode
        let newTranscriptId = newTranscript.id
        // Read now: a mode deleted during the retry reads as nil.
        let modeName = mode.name
        let modelId = mode.model
        let audioDuration = transcript.duration
        let retryToken = UUID()
        // A newer file job cancelled this one (#1425), and the row is still
        // here: it goes to failed ("cancelled") instead of staying "processing".
        @MainActor func replacedByNewerJob() -> Bool {
            fileJob.isCancelled && !newTranscript.isDeleted && newTranscript.managedObjectContext != nil
        }
        let task = Task {
            defer {
                if let newTranscriptId {
                    Self.untrackRetryTask(for: newTranscriptId, token: retryToken)
                }
                pipeline.fileJobs.end(fileJob)
            }
            do {
                let result = try await transcriptionPipeline.transcribeWithDetails(
                    audioURL: newAudioURL,
                    mode: mode,
                    refuseDeletedMode: true,
                    jobKind: .fileJob,
                    recordingID: recordingID
                )

                // The row was deleted while the engine finished: nothing to write to.
                guard !newTranscript.retryWasStoppedByDelete() else {
                    if replacedByNewerJob() {
                        await Self.markRetryWithFailed(
                            newTranscript.objectID,
                            after: CancellationError(),
                            persistence: persistenceController
                        )
                    }
                    return
                }

                // No speech fails the row with that reason, not blank (#1429).
                try result.throwIfNoSpeech()

                // Update the transcript with the result
                await persistenceController.updateTranscriptWithTranscription(
                    newTranscript,
                    transcribedText: result.rawText,
                    postProcessedText: result.historyPostProcessedText,
                    transcriptionProvider: result.provider,
                    postProcessingProvider: result.postProcessingProvider,
                    modeLabel: result.modeLabel
                )
                
                AppLogger.ui.info("Successfully retried transcription with new mode · modeId=\(mode.id?.uuidString ?? "nil", privacy: .public) · preset=\(PresetType.reportingValue(for: mode), privacy: .public)")
                
            } catch {
                if replacedByNewerJob() {
                    AppLogger.ui.info("Retry with new mode stopped: a newer file job replaced it")
                    await Self.markRetryWithFailed(
                        newTranscript.objectID,
                        after: CancellationError(),
                        audioDuration: audioDuration,
                        persistence: persistenceController
                    )
                    return
                }
                // A delete cancelled this job (#1458): the row is gone, so leave it be.
                if newTranscript.retryWasStoppedByDelete() {
                    AppLogger.ui.info("Retry with new mode stopped: its transcript was deleted")
                    return
                }

                AppLogger.ui.error("Retry with new mode failed: \(error.localizedDescription)")

                // Update transcript to failed state
                await Self.markRetryWithFailed(
                    newTranscript.objectID,
                    after: error,
                    audioDuration: audioDuration,
                    modeName: modeName,
                    modelId: modelId,
                    persistence: persistenceController
                )
            }
        }
        if let newTranscriptId {
            Self.trackRetryTask(task, for: newTranscriptId, token: retryToken)
        }
        fileJob.onCancel { task.cancel() }

        return true
    }

    /// Marks a failed "Retry with" row failed, and replaces its "Processing
    /// transcription..." placeholder with a failure text (#1457), through the
    /// same serial-writer helper, so the list and detail pane stop reading as
    /// running.
    ///
    /// Keeps the "Transcription failed: …" text a file import used to write,
    /// except for a too-short file: its text stays empty and Reason says the
    /// file wording, as a first import does (Ray, #1427, #1836).
    ///
    /// `modeName` and `modelId` are the retry's mode: a missing model names the
    /// mode, and the row stores the engine that failed (#1518, #2189).
    static func markRetryWithFailed(
        _ transcriptID: NSManagedObjectID,
        after error: Error,
        audioDuration: TimeInterval? = nil,
        modeName: String? = nil,
        modelId: String? = nil,
        persistence: PersistenceController
    ) async {
        let failure = TranscriptionError.attachingMode(modeName, to: error)
        let text: String
        let reason: String
        if error is CancellationError {
            reason = "cancelled"
            text = "Transcription cancelled"
        } else if FileTranscriptionFlow.isTooShort(error) {
            reason = FileTranscriptionFlow.failureMessage(for: error, audioDuration: audioDuration)
            text = ""
        } else {
            reason = failure.localizedDescription
            text = "Transcription failed: \(reason)"
        }
        await persistence.markTranscriptFailedInBackground(
            transcriptID: transcriptID,
            failedReason: reason,
            errorText: text,
            transcriptionProvider: FileTranscriptionFlow.failedRowProvider(for: error, modelId: modelId)
        )
    }
    
    // MARK: - Delete Actions
    
    /// Delete a single transcript with confirmation
    /// - Parameters:
    ///   - transcript: The transcript to delete
    ///   - skipConfirmation: Skip the confirmation dialog (for programmatic deletion)
    /// - Returns: Success status
    @discardableResult
    func deleteTranscript(_ transcript: Transcript, skipConfirmation: Bool = false) async -> Bool {
        // CONFIRMATION PHASE:
        // Show confirmation dialog unless skipped
        if !skipConfirmation {
            let confirmed = await showDeleteConfirmation(for: [transcript])
            guard confirmed else { return false }
        }
        
        // Check if already deleting
        guard let transcriptId = transcript.id,
              !deletingTranscripts.contains(transcriptId) else {
            return false
        }
        
        // UI STATE UPDATE:
        // Mark as deleting to disable UI
        guard let transcriptId = transcript.id else {
            lastError = "transcripts.error.invalidId".localized
            return false
        }
        deletingTranscripts.insert(transcriptId)
        lastError = nil
        
        // DELETION EXECUTION:
        // PersistenceController's delete also stops a Retry or "Retry with"
        // still transcribing this row (#1458, #1743)
        persistenceController.deleteTranscript(transcript)
        
        // Clean up state
        if let transcriptId = transcript.id {
            deletingTranscripts.remove(transcriptId)
        }
        
        AppLogger.ui.info("Deleted transcript")
        
        return true
    }
    
    /// Delete multiple transcripts with confirmation
    /// - Parameters:
    ///   - transcripts: The transcripts to delete
    ///   - skipConfirmation: Skip the confirmation dialog (for programmatic deletion)
    /// - Returns: Number of successfully deleted transcripts
    @discardableResult
    func deleteTranscripts(_ transcripts: Set<Transcript>, skipConfirmation: Bool = false) async -> Int {
        // VALIDATION:
        // Return early if no transcripts to delete
        guard !transcripts.isEmpty else { return 0 }
        
        // CONFIRMATION PHASE:
        // Show confirmation dialog unless skipped
        if !skipConfirmation {
            let confirmed = await showDeleteConfirmation(for: Array(transcripts))
            guard confirmed else { return 0 }
        }
        
        // BATCH DELETION:
        // Track successfully deleted count
        var deletedCount = 0
        
        // Filter out any already being deleted
        let transcriptsToDelete = transcripts.filter { transcript in
            guard let id = transcript.id else { return false }
            return !deletingTranscripts.contains(id)
        }
        
        // Mark all as deleting
        for transcript in transcriptsToDelete {
            if let id = transcript.id {
                deletingTranscripts.insert(id)
            }
        }
        
        // Delete each transcript
        for transcript in transcriptsToDelete {
            persistenceController.deleteTranscript(transcript)
            deletedCount += 1
            
            // Clean up state for this transcript
            if let id = transcript.id {
                deletingTranscripts.remove(id)
            }
        }
        
        AppLogger.ui.info("Deleted \(deletedCount) transcript(s)")
        
        return deletedCount
    }
    
    // MARK: - Copy Action
    
    /// Copy transcript text to clipboard
    /// - Parameter transcript: The transcript to copy text from
    func copyTranscriptText(_ transcript: Transcript) {
        // COPY LOGIC:
        // Get the appropriate text (processed or raw)
        let textToCopy = getDisplayText(for: transcript)

        // A failed import has no text (#1427); copying "" would only empty the
        // user's clipboard. Covers the History Cmd+C and context-menu Copy.
        guard !textToCopy.isEmpty else {
            AppLogger.ui.info("Skipped copy: transcript has no text")
            return
        }

        // Copy to clipboard using AccessibilityHelper
        AccessibilityHelper.shared.copyToClipboard(textToCopy)
        
        AppLogger.ui.info("Copied transcript text to clipboard")
    }
    
    // MARK: - Helper Methods
    
    /// Plain Retry needs a failure, a mode reference and audio on disk.
    func canRetry(_ transcript: Transcript) -> Bool {
        let status = transcript.value(forKey: "status") as? String
        let hasFailedReason = (transcript.value(forKey: "failedReason") as? String)?.isEmpty == false
        
        let isFailed = status == "failed" || hasFailedReason ||
                       transcript.text?.starts(with: "Transcription failed:") == true ||
                       transcript.text?.starts(with: "Retry failed:") == true
        
        return isFailed && transcriptionPipeline.canRetryTranscript(transcript)
    }
    
    /// Check if a transcript is currently being retried
    func isRetrying(_ transcript: Transcript) -> Bool {
        guard let transcriptId = transcript.id else { return false }
        return retryingTranscripts.contains(transcriptId)
    }
    
    /// Check if a transcript is currently being deleted
    func isDeleting(_ transcript: Transcript) -> Bool {
        guard let transcriptId = transcript.id else { return false }
        return deletingTranscripts.contains(transcriptId)
    }
    
    /// Get the display text for a transcript (respecting raw/processed preference)
    private func getDisplayText(for transcript: Transcript) -> String {
        // DISPLAY TEXT LOGIC:
        // Priority order:
        // 1. postProcessedText (if available)
        // 2. text field (always present)
        
        if let postProcessed = transcript.value(forKey: "postProcessedText") as? String,
           !postProcessed.isEmpty {
            return postProcessed
        }
        
        return transcript.text ?? ""
    }
    
    // MARK: - User Dialogs
    
    /// Show delete confirmation dialog for one or more transcripts
    private func showDeleteConfirmation(for transcripts: [Transcript]) async -> Bool {
        // IMPORTANT: We're already on @MainActor, so no need for DispatchQueue.main
        // Using DispatchQueue.main.async here was causing a deadlock
        let alert = NSAlert()
        
        // DIALOG CONTENT:
        // Adapt message based on single vs multiple selection
        if transcripts.count == 1 {
            // Single transcript deletion
            alert.messageText = "transcripts.delete.single.title".localized
            alert.informativeText = "transcripts.delete.single.message".localized
        } else {
            // Multiple transcripts deletion
            alert.messageText = "transcripts.delete.multiple.title".localized(arguments: transcripts.count)
            alert.informativeText = "transcripts.delete.multiple.message".localized(arguments: transcripts.count)
        }
        
        alert.alertStyle = .warning
        // The button names the count ("Delete 4 Recordings"): "Delete All" read as
        // if it wiped the whole history when only the selection goes (#1460).
        alert.addButton(withTitle: transcripts.count == 1
            ? "common.delete".localized
            : "transcripts.delete.multiple.confirm".localized(arguments: transcripts.count))
        alert.addButton(withTitle: "common.cancel".localized)
        
        // Make delete button red
        if let deleteButton = alert.buttons.first {
            deleteButton.hasDestructiveAction = true
        }
        
        // Await the answer without runModal (issue #1734): runModal held the main
        // actor until the click, and the Local API (@MainActor) answered nothing.
        // A transcript deleted while this is open has a nil id afterwards, and
        // both callers skip a nil id.
        let response = await ModelessAlert.response(for: alert)
        return response == .alertFirstButtonReturn
    }
    
    /// Show retry error alert
    private func showRetryErrorAlert(_ error: String) async {
        // IMPORTANT: We're already on @MainActor, so no need for DispatchQueue.main
        let alert = NSAlert()
        alert.messageText = "transcripts.retry.error.title".localized
        alert.informativeText = error
        alert.alertStyle = .warning
        alert.addButton(withTitle: "common.ok".localized)
        // Modeless so the Local API keeps answering while it is open (issue #1734).
        ModelessAlert.show(alert)
    }
}
