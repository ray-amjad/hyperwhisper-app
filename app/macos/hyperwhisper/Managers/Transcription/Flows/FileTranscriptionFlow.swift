//
//  FileTranscriptionFlow.swift
//  hyperwhisper
//
//  Created for file import transcription feature
//

import Foundation
import AppKit
import AVFoundation
import CoreData
import UniformTypeIdentifiers
import SwiftUI

/// Manages the import and transcription of external audio files
///
/// **Purpose:**
/// Handles the complete workflow for transcribing audio files selected by the user:
/// - Opens file picker with supported audio formats
/// - Validates file size against provider limits
/// - Copies file to recordings folder
/// - Creates processing transcript entry
/// - Applies VAD silence trimming (for files >= 30 seconds when enabled)
/// - Shows progress popup during transcription
/// - Triggers transcription via TranscriptionPipeline
/// - Updates transcript and navigates to History on completion
///
/// **Progress Popup:**
/// A floating progress popup is shown during file transcription with stages:
/// - Preparing (0-15%): File copy, video extraction, VAD
/// - Transcribing (15-85%): API call (animated progress)
/// - Finishing (85-100%): Post-processing, saving
///
/// **File Size Validation:**
/// Each cloud provider has different file size limits:
/// - Local providers (LibWhisper, Parakeet): No limit
/// - HyperWhisper Cloud: 128 MB, checked on the uploaded file
/// - Deepgram: 2 GB
/// - OpenAI / Groq: 25 MB
/// - AssemblyAI: 2.2 GB
/// - ElevenLabs: 3 GB
/// - Mistral: 100 MB
///
/// **VAD Processing:**
/// When VAD is enabled in settings and the imported file is >= 30 seconds,
/// silence trimming is applied before transcription. This mirrors the behavior
/// of live recordings in RecordingTranscriptionFlow.
///
/// **Thread Safety:**
/// All public methods run on main actor for UI consistency.
@MainActor
class FileTranscriptionFlow {

    // MARK: - Dependencies

    private weak var transcriptionPipeline: TranscriptionPipeline?
    private weak var settingsManager: SettingsManager?
    private weak var appState: AppState?
    private weak var licenseManager: LicenseManager?

    /// VAD processing service for silence trimming and M4A conversion
    private let vadProcessingService = VADProcessingService()

    // MARK: - Progress Tracking

    /// Observable progress state for the file transcription popup
    let progressState = FileTranscriptionProgress()

    /// Current transcription task (cancellation handle only — see `openFilePickerAndTranscribe(for:)`)
    private var currentTranscriptionTask: Task<Void, Error>?

    /// True while a file picker opened by `openFilePickerAndTranscribe(for:)` is on screen.
    ///
    /// The picker is presented with `begin(completionHandler:)`, which returns immediately,
    /// so the menu-bar menu stays live and a second "Transcribe File" click would put a
    /// second `NSOpenPanel` on top of the first. Both flows drive the shared
    /// `FileTranscriptionPopupManager`, whose `show()` starts by dismissing whatever is on
    /// screen, so the first flow's popup would be torn down and its work left invisible and
    /// uncancellable.
    ///
    /// Type-level because the caller creates a fresh flow per click, so a per-instance flag
    /// would never see the duplicate. MainActor-isolated, so no locking is needed.
    @MainActor
    private static var isFilePickerOpen = false

    /// This import's claim on the pipeline's file-job gate (#1425). A second
    /// file job asks before it cancels this one through it.
    private var fileJob: FileJobTicket?

    /// The `recordingState` session this import took, if it took one. A
    /// dictation started meanwhile takes the state over (it begins a newer
    /// session), and this import then leaves the state alone (#1425).
    private var ownedSessionGeneration: UInt64?

    /// Path to the copied file (for cleanup on cancellation)
    private var currentCopiedFilePath: String?

    /// Paths of the intermediate files this import derived from the copied source.
    ///
    /// A video import extracts its audio track to `<name>.m4a`, and VAD writes
    /// `<name>_<ext>_trimmed.wav` beside it — plus an `.m4a` of its own when that
    /// artifact is large enough to need compressing for upload. None of them is
    /// the file the history row points at, so an import that fails before that row
    /// exists used to leave every one of them in the recordings folder (issue
    /// #612). They are tracked here so the error and cancellation paths can remove
    /// them with the copy they came from.
    ///
    /// Emptied once the history row is created: from that point the transcript
    /// references the trimmed path, so these files must survive.
    private var currentDerivedArtifactPaths: [String] = []

    /// The History row this import created, while it is still "processing".
    ///
    /// Set as soon as the row exists and cleared the moment it reaches a final
    /// status. Every error path and `cancelTranscription()` resolve it through
    /// `markProcessingTranscriptFailed(after:)`, the same way dictation does, so a
    /// failed import shows "failed" with the Retry button instead of sitting at
    /// "Processing transcription..." until the next launch repairs it.
    var processingTranscriptID: NSManagedObjectID?

    /// The failed-status write started by `cancelTranscription()`, which is
    /// synchronous. Kept so a caller (and the tests) can await it.
    private(set) var pendingFailureWrite: Task<Void, Never>?

    /// Store for the History row. `PersistenceController.shared` in the app; tests
    /// pass an in-memory controller.
    private let persistence: PersistenceController

    /// Callback to open the main window, provided by the caller (SwiftUI view)
    ///
    /// **Purpose:**
    /// Since FileTranscriptionFlow doesn't have access to SwiftUI's `openWindow(id:)`,
    /// the caller provides this callback to handle proper window creation/reuse.
    /// This ensures the main window is properly opened even when it doesn't exist yet
    /// (e.g., when app is launched minimized to menu bar only).
    private var onOpenMainWindow: (() -> Void)?

    // MARK: - Supported Audio Types

    /// Supported audio and video file types for import
    ///
    /// **Audio Files:**
    /// Most transcription providers accept: mp3, mp4, mpeg, mpga, m4a, wav
    /// Audio files are sent directly to transcription providers.
    ///
    /// **Not WebM (issue #1426):** AVFoundation cannot open WebM/Opus, so the
    /// duration read fails before any provider sees the file. A WebM picked anyway
    /// (Cmd+Shift+G) is refused with `FileTranscriptionError.webmNotSupported`.
    ///
    /// **Video Files (MP4, MOV):**
    /// Video files are supported by extracting the audio track locally before
    /// transcription. This allows transcribing video content using any provider,
    /// including local Whisper models.
    ///
    /// **Keep in sync with `CFBundleDocumentTypes` in `Info.plist` (issue #656):** files
    /// opened with Finder "Open With" or `open -a HyperWhisper` are claimed by those
    /// document types and filtered by this list in `OpenedFileRouter`.
    /// `OpenedFileRouterTests` checks that every type here is declared there.
    static let supportedAudioTypes: [UTType] = [
        // Audio formats
        .audio,           // Umbrella type for all audio
        .wav,             // Waveform Audio File Format
        .mp3,             // MPEG Audio Layer III
        .mpeg4Audio,      // M4A / AAC
        .aiff,            // Audio Interchange File Format
        UTType(filenameExtension: "ogg") ?? .audio,   // Ogg Vorbis
        UTType(filenameExtension: "flac") ?? .audio,  // Free Lossless Audio Codec
        // Video formats (audio will be extracted)
        .mpeg4Movie,      // MP4 video
        .quickTimeMovie   // MOV video (QuickTime)
    ]

    // MARK: - Initialization

    /// Creates a new FileTranscriptionFlow with required dependencies
    ///
    /// - Parameters:
    ///   - transcriptionPipeline: Manager for running transcription
    ///   - settingsManager: Manager for app settings
    ///   - appState: Shared app state for navigation and UI updates
    ///   - licenseManager: Manager for license/usage tracking
    ///   - onOpenMainWindow: Callback to open main window (required for proper window creation)
    ///   - persistence: Store for the History row (tests pass an in-memory one)
    init(
        transcriptionPipeline: TranscriptionPipeline?,
        settingsManager: SettingsManager?,
        appState: AppState?,
        licenseManager: LicenseManager?,
        onOpenMainWindow: (() -> Void)? = nil,
        persistence: PersistenceController = .shared
    ) {
        self.transcriptionPipeline = transcriptionPipeline
        self.settingsManager = settingsManager
        self.appState = appState
        self.licenseManager = licenseManager
        self.onOpenMainWindow = onOpenMainWindow
        self.persistence = persistence
    }

    // MARK: - Public API

    /// Cancel the current file transcription
    ///
    /// **What This Does:**
    /// 1. Sets the cancelled flag on progress state
    /// 2. Cancels the running transcription task
    /// 3. Dismisses the progress popup
    /// 4. Cleans up the copied file and everything derived from it
    /// 5. Resets app state
    ///
    /// **Thread Safety:**
    /// Safe to call from any context; runs on MainActor.
    func cancelTranscription() {
        AppLogger.transcription.info("❌ File transcription cancelled by user")

        // Mark as cancelled
        progressState.cancel()

        // Cancel the running task
        currentTranscriptionTask?.cancel()
        currentTranscriptionTask = nil

        // Resolve the History row now. The pipeline may not throw promptly on a
        // task cancel, and nothing else would move the row off "processing".
        // The ID is taken here, synchronously, so the task's own catch cannot
        // relabel a cancel with whatever error the cancelled request threw.
        if let transcriptID = processingTranscriptID {
            processingTranscriptID = nil
            pendingFailureWrite = Task {
                await self.writeFailedStatus(transcriptID, after: CancellationError())
            }
        }

        // Dismiss the progress popup
        FileTranscriptionPopupManager.shared.dismiss()

        // Clean up the copied file and the files derived from it. Once the row
        // exists these are no longer tracked, so the row keeps its audio for Retry.
        cleanupImportArtifacts(reason: "cancellation")

        // Reset progress state
        progressState.reset()

        // Reset app state
        releaseRecordingState()
        endFileJob()
    }

    /// Claims the pipeline's file-job gate for this import, asking first when
    /// another file job runs (#1425). `false`: the user kept that one, and
    /// this import must do nothing at all (no popup, no copy, no row).
    func beginFileJob() async -> Bool {
        guard let gate = transcriptionPipeline?.fileJobs else { return true }
        guard let ticket = await gate.begin() else { return false }
        fileJob = ticket
        ticket.onCancel { [weak self] in
            self?.cancelTranscription()
        }
        return true
    }

    private func endFileJob() {
        transcriptionPipeline?.fileJobs.end(fileJob)
        fileJob = nil
    }

    /// Sets `recordingState` back to idle, only while this import still owns it.
    private func releaseRecordingState() {
        guard let generation = ownedSessionGeneration else { return }
        ownedSessionGeneration = nil
        if appState?.transcriptionSessionGeneration == generation {
            appState?.recordingState = .idle
        }
    }

    /// Opens file picker and starts transcription for the selected file with the given mode
    ///
    /// **Flow:**
    /// 1. Show NSOpenPanel for audio file selection
    /// 2. Show progress popup
    /// 3. Validate file size against provider limits
    /// 4. Copy file to recordings folder
    /// 5. Get audio duration
    /// 6. Create "processing" transcript entry
    /// 7. Start transcription
    /// 8. Update transcript with results
    /// 9. Navigate to History view
    ///
    /// **Why begin(completionHandler:) instead of runModal (HYPERWHISPER-SZ, 4 users):**
    /// `runModal()` spins a nested modal run loop that blocks the main thread for as long
    /// as the user browses for a file, so the menu-bar app stops servicing normal-mode run
    /// loop work and Sentry's app-hang tracker fires. `begin(completionHandler:)` presents
    /// the panel and returns immediately; the response arrives on the main queue when the
    /// user picks a file or cancels.
    ///
    /// **Object lifetime — what actually owns this flow:**
    /// The caller (`MenuBarItems.transcribeFile(with:)` in `MainAppView.swift`) holds the
    /// flow only in a local, so ownership passes to two closures in turn:
    /// 1. While the panel is displayed it retains its completion handler, and that handler
    ///    captures `self` strongly — which is why the capture list is `[self]`.
    /// 2. On `.OK` the handler starts a `Task`; the Task's *operation closure* captures
    ///    `self` strongly, and that executing closure frame is what keeps the flow alive
    ///    until the work finishes.
    ///
    /// `currentTranscriptionTask` is a cancellation handle, not the owner: it is a
    /// `self -> Task` edge, so it cannot retain `self` (indeed `processSelectedFile` clears
    /// it mid-flight and keeps using `self`). Nothing leaks either — AppKit releases the
    /// handler after its single invocation, and the Task's frame goes away when the
    /// operation returns.
    ///
    /// - Parameter mode: The transcription mode to use
    func openFilePickerAndTranscribe(for mode: Mode) {
        // Re-entrancy guard: the panel is modeless, so the menu-bar menu stays live while
        // it is open and a second click would present a second picker (with a second flow —
        // the caller mints one per click) on top of this one.
        guard !Self.isFilePickerOpen else {
            AppLogger.transcription.info("📂 File picker already open — ignoring duplicate request")
            return
        }

        AppLogger.transcription.info("📂 Opening file picker · modeId=\(mode.id?.uuidString ?? "nil", privacy: .public) · preset=\(PresetType.reportingValue(for: mode), privacy: .public)")

        // STEP 1: Show file picker
        let panel = NSOpenPanel()
        panel.title = "select.audio.file".localized
        panel.allowedContentTypes = Self.supportedAudioTypes
        panel.allowsMultipleSelection = false
        panel.canChooseDirectories = false
        panel.canChooseFiles = true

        // A modal panel is brought to the front by AppKit for free; a modeless one is
        // not, and this is triggered from the menu-bar menu where the app is often not
        // the active app. Activate first so the picker can't open behind other windows.
        NSApp.activate(ignoringOtherApps: true)

        Self.isFilePickerOpen = true

        // begin() returns immediately, keeping the main thread free while the panel is
        // open; the handler runs on the main queue on "Open" (.OK) or "Cancel" (.cancel).
        // `[self]` is a deliberate STRONG capture — see the doc comment above.
        panel.begin { [self] response in
            // Released first thing on every path: the handler runs exactly once, so the
            // flag cannot get stuck true.
            Self.isFilePickerOpen = false

            guard response == .OK, let selectedURL = panel.url else {
                // Which exit, so a silent close can be told from a cancel in
                // the log (issue #1551 case B).
                let reason = response == .OK ? "OK with no URL" : "response \(response.rawValue)"
                AppLogger.transcription.info("📂 File picker cancelled (\(reason, privacy: .public))")
                return
            }

            AppLogger.transcription.info("📂 Selected file: \(selectedURL.lastPathComponent)")

            // The rest of the UI stayed live while the user browsed, so the mode may have
            // been deleted in the Modes screen in the meantime. Reading a property of a
            // deleted-and-saved managed object raises NSObjectInaccessibleException, which
            // Swift cannot catch, so bail out instead.
            guard !mode.isDeleted, mode.managedObjectContext != nil else {
                AppLogger.transcription.error("❌ Mode was deleted while the file picker was open — aborting import")
                return
            }

            // STEP 2-8: Process the file, once no other file job is in the way:
            // a running one is asked about first (#1425).
            // Store the task in currentTranscriptionTask so cancelTranscription() has a
            // handle on the running transcription.
            Task { @MainActor in
                guard await self.beginFileJob() else { return }
                guard !mode.isDeleted, mode.managedObjectContext != nil else {
                    AppLogger.transcription.error("❌ Mode was deleted while the busy question was up — aborting import")
                    self.endFileJob()
                    return
                }
                self.currentTranscriptionTask = Task {
                    await self.processSelectedFile(selectedURL, mode: mode)
                }
            }
        }
    }

    /// Transcribes a file the app was asked to open, without showing a picker (issue #656).
    ///
    /// The second entry point into file import: Finder "Open With" and
    /// `open -a HyperWhisper <file>` reach it through `OpenedFileRouter`. Everything after
    /// the file is chosen is the same `processSelectedFile` the picker runs — the same
    /// validation, copy, History row, popup, cancel and error handling — so this path
    /// proves the picker's path too.
    ///
    /// Returns once the import has finished, failed or been cancelled, so the caller can
    /// run several opened files one after another: they all share the one progress popup.
    ///
    /// **Object lifetime:** as in `openFilePickerAndTranscribe(for:)`, the Task's operation
    /// closure captures `self` strongly and is what keeps the flow alive;
    /// `currentTranscriptionTask` is only the cancellation handle. The caller awaiting
    /// this method also holds the flow until the import ends.
    ///
    /// - Parameters:
    ///   - fileURL: The opened file (outside the recordings folder; it is copied in)
    ///   - mode: The transcription mode to use
    func transcribeOpenedFile(_ fileURL: URL, mode: Mode) async {
        // The same guard the picker applies after its panel closes: a Mode deleted and
        // saved meanwhile raises NSObjectInaccessibleException on the first property read.
        guard !mode.isDeleted, mode.managedObjectContext != nil else {
            AppLogger.transcription.error("❌ Mode was deleted before the opened file could be imported — aborting import")
            return
        }

        AppLogger.transcription.info("📂 Importing opened file: \(fileURL.lastPathComponent) · modeId=\(mode.id?.uuidString ?? "nil", privacy: .public) · preset=\(PresetType.reportingValue(for: mode), privacy: .public)")

        // Another file job may be running: ask before this one replaces it (#1425).
        guard await beginFileJob() else { return }
        guard !mode.isDeleted, mode.managedObjectContext != nil else {
            endFileJob()
            return
        }

        let task: Task<Void, Error> = Task {
            await self.processSelectedFile(fileURL, mode: mode)
        }
        currentTranscriptionTask = task
        // processSelectedFile handles every error itself, so this never throws; a
        // cancel resolves through its own catch and returns normally.
        _ = try? await task.value
    }

    // MARK: - Private Methods

    /// Processes the selected audio file through the transcription pipeline
    ///
    /// **Progress Popup Flow:**
    /// This method shows a floating progress popup that tracks transcription stages:
    /// - Preparing (0-15%): File validation, copy, video extraction, VAD
    /// - Transcribing (15-85%): API call with slow animated progress
    /// - Finishing (85-100%): Post-processing, saving results
    ///
    /// **Cancellation:**
    /// User can cancel at any time via the popup's cancel button.
    /// Cancellation is checked between stages and during the transcription call.
    ///
    /// - Parameters:
    ///   - fileURL: URL of the selected audio file
    ///   - mode: The transcription mode to use
    private func processSelectedFile(_ fileURL: URL, mode: Mode) async {
        // However this import ends, the next file job no longer has to ask.
        defer { endFileJob() }
        // Replaced before it began (#1425): show nothing.
        guard fileJob?.isCancelled != true, !Task.isCancelled else { return }

        // STEP 1: Show progress popup
        progressState.beginTranscription(
            fileName: fileURL.lastPathComponent,
            modeName: mode.name ?? "Default"
        )
        FileTranscriptionPopupManager.shared.show(
            progress: progressState,
            onCancel: { [weak self] in
                self?.cancelTranscription()
            }
        )

        // Read once STEP 4 knows it, so a too-short error from the engine can
        // name the file's length (#1427).
        var importDuration: TimeInterval?

        do {
            // STEP 2a: The source must be readable, and if it is not, the alert
            // names it and the cause (issue #1551). Otherwise the first read is
            // the copy below, whose Foundation error names the recordings folder.
            progressState.animateProgress(to: 0.03, duration: 0.2)
            try Self.checkSourceReadable(fileURL)

            // STEP 2b: Validate file size against provider limits (0-5%)
            try validateFileSize(fileURL, for: mode)

            // Check for cancellation
            guard !progressState.isCancelled else { throw CancellationError() }

            // STEP 2c: Validate file format is supported by provider
            // This catches unsupported formats early with a helpful error message
            // rather than letting the API return a cryptic error after upload
            progressState.animateProgress(to: 0.05, duration: 0.2)
            // The header, not the name, says what the file is: AVFoundation picks
            // its parser by extension, so a WAV named .mp3 or with no extension
            // fails to open. The copy below is named after the real format.
            let detectedFormat = AudioContainerSniffer.detect(url: fileURL)
            if detectedFormat == .webm
                || (detectedFormat == nil && fileURL.pathExtension.lowercased() == "webm") {
                throw FileTranscriptionError.webmNotSupported
            }
            let fileExtension = AudioContainerSniffer.effectiveExtension(for: fileURL, detected: detectedFormat)
            if fileExtension != fileURL.pathExtension {
                AppLogger.transcription.info("📄 Extension .\(fileURL.pathExtension.lowercased(), privacy: .public) does not match contents; reading as .\(fileExtension, privacy: .public)")
            }
            try validateFileFormat(fileExtension: fileExtension, for: mode)

            // Check for cancellation
            guard !progressState.isCancelled else { throw CancellationError() }

            // STEP 3: Copy file to recordings folder (5-8%)
            progressState.animateProgress(to: 0.08, duration: 0.3)
            let copiedURL = try copyFileToRecordingsFolder(fileURL, fileExtension: fileExtension)
            currentCopiedFilePath = copiedURL.path

            // Check for cancellation
            guard !progressState.isCancelled else { throw CancellationError() }

            // STEP 3b: VIDEO AUDIO EXTRACTION (if needed) (8-12%)
            // For video files (MP4, MOV), we extract the audio track locally before
            // transcription. This ensures compatibility with all providers including
            // local Whisper models that only accept audio files.
            //
            // Flow:
            // - Video file → Extract audio → M4A file → Transcription
            // - Audio file → Use directly → Transcription
            var audioURL = copiedURL
            if isVideoFileType(copiedURL) {
                AppLogger.transcription.info("🎬 [FileImport] Detected video file, extracting audio...")
                progressState.animateProgress(to: 0.10, duration: 0.5)

                // Create output path for extracted audio (same name but .m4a extension)
                // No Core Data column records this file; transcript deletes find
                // it from the copied video's path through the same rule (#1513).
                let extractedAudioURL = TranscriptAudioFiles.extractedAudioURL(forVideo: copiedURL)

                // Extract audio from video using AudioFileConverter
                // This reuses the existing AVAssetReader/Writer pipeline
                let extractionResult = try await extractAudioFromVideo(
                    copiedURL,
                    to: extractedAudioURL,
                    fileName: fileURL.lastPathComponent
                )

                AppLogger.transcription.info("🎬 [FileImport] Audio extracted: \(String(format: "%.1f", extractionResult.duration))s, \(Int(extractionResult.sampleRate))Hz, \(extractionResult.channels)ch")

                // Use extracted audio for transcription
                audioURL = extractedAudioURL
                currentDerivedArtifactPaths.append(extractedAudioURL.path)
                progressState.animateProgress(to: 0.12, duration: 0.2)
            }

            // Check for cancellation
            guard !progressState.isCancelled else { throw CancellationError() }

            // STEP 4: Get audio duration (12-13%)
            progressState.animateProgress(to: 0.13, duration: 0.2)
            let duration = try await getAudioDuration(audioURL, fileName: fileURL.lastPathComponent)
            importDuration = duration

            // STEP 4b: VAD SILENCE TRIMMING (Optional) (13-15%)
            // Uses VADProcessingService to analyze audio and trim leading/trailing silence.
            // Only applies to files >= 30 seconds when VAD is enabled in settings.
            // Note: For video files, audioURL points to the extracted M4A, not the original video.
            progressState.animateProgress(to: 0.15, duration: 0.3)
            let vadResult = await vadProcessingService.processAudioForTranscription(
                audioURL: audioURL,
                duration: duration,
                vadEnabled: settingsManager?.enableVAD ?? false,
                context: .fileImport
            )
            let finalAudioURL = vadResult.finalAudioURL
            let trimResult = vadResult.trimResult

            // VAD writes its artifacts next to the input, and nothing references
            // them until the history row below exists. Track them so a failure in
            // between does not orphan them (issue #612).
            if let trimResult {
                currentDerivedArtifactPaths.append(trimResult.outputURL.path)
                if finalAudioURL != trimResult.outputURL && finalAudioURL != audioURL {
                    currentDerivedArtifactPaths.append(finalAudioURL.path)
                }
            }

            // Validate the artifact that will actually be uploaded. A long
            // source may become valid after VAD, while a stale cloud tier on a
            // BYOK mode must not apply another provider's limits.
            let uploadDuration = try await getAudioDuration(finalAudioURL, fileName: fileURL.lastPathComponent)
            if let constraint = CloudSTTCatalog.shared.uploadDurationConstraint(
                model: mode.model,
                cloudProvider: mode.cloudProvider,
                accuracyTier: mode.cloudAccuracyTier
            ), constraint.isExceeded(by: uploadDuration) {
                throw FileTranscriptionError.durationTooLong(
                    duration: uploadDuration,
                    limit: constraint.maximumSeconds,
                    providerName: constraint.providerName
                )
            }

            try validateUploadSize(finalAudioURL, for: mode)

            // Check for cancellation
            guard !progressState.isCancelled else { throw CancellationError() }

            // STEP 5: Create "processing" transcript entry
            // This makes the entry appear immediately in HistoryView with "Processing..." text
            let processingTranscript = persistence.createProcessingTranscript(
                duration: duration,
                mode: mode.name,
                audioFilePath: copiedURL.path
            )
            // From here every exit must move the row off "processing": the catch
            // blocks below and cancelTranscription() resolve it through this ID.
            processingTranscriptID = processingTranscript.objectID
            // The history row now owns the copied file for playback/retry, and the
            // trimmed artifact it is about to reference below. Neither is an orphan
            // any more, so stop tracking both for deletion.
            currentCopiedFilePath = nil
            currentDerivedArtifactPaths.removeAll()

            // STEP 5a: Save trimmed audio path if VAD was used
            // This allows users to toggle between original and trimmed audio in history view.
            if vadResult.wasProcessed, let result = trimResult {
                if await persistence.setTrimmedAudioPath(processingTranscript, trimmedPath: result.outputURL.path) {
                    AppLogger.transcription.debug("📝 [FileImport] Saved trimmed audio path to transcript")
                }
            }

            AppLogger.transcription.info("📝 Created processing transcript for file: \(copiedURL.lastPathComponent)")

            // STEP 6: Start transcription (15-85%)
            // Update progress to transcribing stage with slow animation
            progressState.updateStage(.transcribing)
            // Start a slow animation that will be cut short when transcription completes.
            // No engine reports real progress here, so a job longer than the 60 s ramp
            // turns the bar indeterminate instead of freezing at 85% (#1437).
            progressState.animateProgress(to: 0.85, duration: 60.0, thenIndeterminate: true)

            guard let transcriptionPipeline = transcriptionPipeline else {
                AppLogger.transcription.error("❌ TranscriptionPipeline not available")
                throw FileImportFailure.pipelineUnavailable
            }

            // Update app state to show transcribing status. This flow now owns
            // `recordingState`, so an in-flight pending-file retry must not write
            // its outcome over it (#1276). Only when nothing else shows in it:
            // a dictation recording or transcribing keeps it (#1425).
            if appState?.recordingState == .idle {
                ownedSessionGeneration = appState?.beginTranscriptionSession()
                appState?.recordingState = .transcribing
            }

            // Use finalAudioURL which may be VAD-trimmed if VAD was enabled
            let result = try await transcriptionPipeline.transcribeWithDetails(
                audioURL: finalAudioURL,
                vadTrimmed: vadResult.wasProcessed,
                mode: mode,
                recordingSession: nil,
                applicationContext: nil,
                audioDurationSeconds: uploadDuration,
                jobKind: .fileJob,
                recordingID: processingTranscript.recordingID
            )

            // Check for cancellation after transcription. `cancelTranscription()`
            // resets `progressState`, which clears `isCancelled`, so the task's own
            // cancelled flag is the check that still holds here.
            guard !progressState.isCancelled, !Task.isCancelled else { throw CancellationError() }

            // A file with no speech fails the row with the "no speech" reason and
            // shows the error alert, instead of a blank completed row (#1429).
            try result.throwIfNoSpeech()

            // STEP 7: Finishing stage (85-100%)
            progressState.updateStage(.finishing)
            progressState.animateProgress(to: 0.95, duration: 0.3)

            // Update transcript with results
            persistence.updateTranscriptWithTranscription(
                processingTranscript,
                transcribedText: result.rawText,
                postProcessedText: result.historyPostProcessedText,
                transcriptionProvider: result.provider,
                postProcessingProvider: result.postProcessingProvider,
                modeLabel: result.modeLabel
            )
            // The row is final now. A cancel during the short delay below must
            // not turn a finished transcript into a failed one.
            processingTranscriptID = nil

            // No local usage recording — local transcription is unlimited (open source).

            // Complete progress animation
            progressState.animateProgress(to: 1.0, duration: 0.2)

            AppLogger.transcription.info("✅ File transcription completed: \(copiedURL.lastPathComponent)")

            // STEP 8: Brief delay for visual feedback, then dismiss and navigate
            try await Task.sleep(nanoseconds: 500_000_000) // 0.5s

            FileTranscriptionPopupManager.shared.dismiss()
            progressState.reset()
            currentCopiedFilePath = nil
            currentTranscriptionTask = nil

            // Navigate to History view. An automatic jump: an open mode editor
            // keeps the page and its sheet; the row is in History either way
            // (issue #1525).
            appState?.requestNavigation(to: .history, trigger: .automatic)
            openMainWindowWithHistory()

            // Reset state after completion
            releaseRecordingState()

        } catch where Self.isCancel(error, taskCancelled: Task.isCancelled) {
            // User cancelled - cleanup was already done by cancelTranscription(),
            // which also resolved the row. This resolves it only when the task was
            // cancelled some other way.
            AppLogger.transcription.info("📂 File transcription cancelled")
            currentTranscriptionTask = nil
            releaseRecordingState()
            await markProcessingTranscriptFailed(after: CancellationError())
        } catch let error as FileTranscriptionError {
            // Handle known errors with appropriate UI
            FileTranscriptionPopupManager.shared.dismiss()
            progressState.reset()
            cleanupImportArtifacts(reason: "import error")
            currentTranscriptionTask = nil
            releaseRecordingState()
            await markProcessingTranscriptFailed(after: error)
            handleError(error)
        } catch {
            // Handle unexpected errors
            FileTranscriptionPopupManager.shared.dismiss()
            progressState.reset()
            cleanupImportArtifacts(reason: "unexpected error")
            currentTranscriptionTask = nil
            // A missing model names the mode that uses it in the row's reason
            // and the alert (#1518). The log keeps the engine's error: a mode
            // name is user-typed text.
            let failure = TranscriptionError.attachingMode(mode.name, to: error)
            // Before the alert, so History already shows the failed row with
            // Retry behind it.
            await markProcessingTranscriptFailed(
                after: failure,
                audioDuration: importDuration,
                transcriptionProvider: Self.failedRowProvider(for: error, modelId: mode.model)
            )
            AppLogger.transcription.error("❌ File transcription failed: \(error.localizedDescription)")
            // The error decides the buttons: a missing local model also
            // offers "Open Model Library" (issue #2035).
            showErrorAlert(
                title: "transcribe.file.error.title".localized,
                message: Self.failureMessage(for: failure, audioDuration: importDuration),
                error: failure
            )
            releaseRecordingState()
        }
    }

    /// Throws the error that names why `fileURL` cannot be read, if the cause
    /// is one the user can act on (issue #1551). A missing file or another
    /// errno passes, and the next step's own error reports it.
    nonisolated static func checkSourceReadable(_ fileURL: URL) throws {
        let access = SourceFileAccess.probe(path: fileURL.path)
        if let error = sourceAccessError(for: access, fileName: fileURL.lastPathComponent) {
            AppLogger.transcription.error("❌ Source file not readable: \(String(describing: access), privacy: .public)")
            throw error
        }
    }

    /// The alert error for a probe result, or `nil` when there is none to give.
    nonisolated static func sourceAccessError(for access: SourceFileAccess, fileName: String) -> FileTranscriptionError? {
        switch access {
        case .fileDenied:
            return .sourcePermissionDenied(fileName: fileName)
        case .folderInPathDenied:
            return .sourceFolderPermissionDenied(fileName: fileName)
        case .privacyBlocked:
            return .sourcePrivacyBlocked(fileName: fileName)
        case .readable, .missing, .isFolder, .unreadable:
            return nil
        }
    }

    /// Validates that the file size doesn't exceed the provider's limit
    ///
    /// - Parameters:
    ///   - fileURL: URL of the file to validate
    ///   - mode: The transcription mode (determines provider)
    /// - Throws: FileTranscriptionError.emptyFile for a 0-byte file,
    ///   FileTranscriptionError.fileTooLarge if file exceeds limit
    func validateFileSize(_ fileURL: URL, for mode: Mode) throws {
        // Get file size
        let attributes = try FileManager.default.attributesOfItem(atPath: fileURL.path)
        guard let fileSize = attributes[.size] as? Int64 else {
            throw FileTranscriptionError.cannotReadFile
        }

        // A 0-byte file has no audio for any engine. Say so here, before
        // AVFoundation fails on it with a bare "Operation Stopped" (#1428).
        if fileSize == 0 {
            throw FileTranscriptionError.emptyFile(fileName: fileURL.lastPathComponent)
        }

        // Determine if using cloud provider
        let isCloudMode = mode.model?.lowercased() == "cloud"

        if isCloudMode {
            // Cloud mode: check provider-specific limit
            guard let providerRaw = mode.cloudProvider,
                  let provider = CloudProvider.parse(providerRaw) else {
                // If no provider specified, assume default (OpenAI with 25MB limit)
                let defaultLimit: Int64 = 25 * 1024 * 1024
                if fileSize > defaultLimit {
                    throw FileTranscriptionError.fileTooLarge(
                        fileSize: fileSize,
                        limit: defaultLimit,
                        providerName: "Cloud Provider"
                    )
                }
                return
            }

            // Muse's 32 MiB limit applies to the normalized WAV. Permit a
            // bounded source container here, then MetaMuseProvider re-stats the
            // final canonical artifact immediately before request construction.
            let limit = provider == .meta
                ? MetaMuseProvider.maxSourceBytes
                : provider.maxSourceFileSizeBytes
            if fileSize > limit {
                throw FileTranscriptionError.fileTooLarge(
                    fileSize: fileSize,
                    limit: limit,
                    providerName: provider.displayName
                )
            }
        }
        // Local providers have no file size limit - validation passes automatically

        let fileSizeMB = Double(fileSize) / (1024 * 1024)
        AppLogger.transcription.info("📊 File size: \(String(format: "%.2f", fileSizeMB)) MB - validation passed")
    }

    /// Checks the cloud provider's size cap on the file that will be uploaded:
    /// the extracted audio of a video, or VAD's output. `validateFileSize`
    /// checks the source only against `maxSourceFileSizeBytes`, because the
    /// upload can be much smaller than the source (#2030). Meta Muse re-stats
    /// its own normalized WAV in `MetaMuseProvider`.
    func validateUploadSize(_ uploadURL: URL, for mode: Mode) throws {
        guard mode.model?.lowercased() == "cloud",
              let provider = CloudProvider.parse(mode.cloudProvider),
              provider != .meta else { return }
        let attributes = try FileManager.default.attributesOfItem(atPath: uploadURL.path)
        guard let fileSize = attributes[.size] as? Int64 else {
            throw FileTranscriptionError.cannotReadFile
        }
        let limit = provider.maxFileSizeBytes
        if fileSize > limit {
            throw FileTranscriptionError.fileTooLarge(
                fileSize: fileSize,
                limit: limit,
                providerName: provider.displayName
            )
        }
    }

    /// Validates that the file format is supported by the provider
    ///
    /// **Purpose:**
    /// Different cloud providers support different audio formats. This validation
    /// catches unsupported formats early with a helpful error message, rather than
    /// letting the API return a cryptic error after the file is uploaded.
    ///
    /// **Provider Format Support:**
    /// - OpenAI/Groq: mp3, mp4, mpeg, mpga, m4a, wav, webm
    /// - Deepgram/HyperWhisper Cloud: Broad support including flac, ogg, aac, opus
    /// - Local providers (LibWhisper/Parakeet): Any format AVFoundation can decode
    ///
    /// **Behavior:**
    /// - Local modes skip validation (AVFoundation handles format conversion)
    /// - Cloud modes validate against provider's supported formats
    /// - If no provider is specified, validation is skipped
    ///
    /// - Parameters:
    ///   - fileExtension: The file's extension as read from its header
    ///     (`AudioContainerSniffer.effectiveExtension`), not its name
    ///   - mode: The transcription mode (determines provider)
    /// - Throws: FileTranscriptionError.unsupportedFormat if format not supported
    private func validateFileFormat(fileExtension rawExtension: String, for mode: Mode) throws {
        let fileExtension = rawExtension.lowercased()

        // STEP 1: Check if this is a cloud mode
        // Local providers (LibWhisper, Parakeet) support any format AVFoundation can decode
        let isCloudMode = mode.model?.lowercased() == "cloud"
        guard isCloudMode else {
            AppLogger.transcription.info("📄 Format validation skipped (local mode accepts all formats)")
            return
        }

        // STEP 2: Get the cloud provider
        // If no provider specified, skip validation (will use default provider settings)
        guard let providerRaw = mode.cloudProvider,
              let provider = CloudProvider.parse(providerRaw) else {
            AppLogger.transcription.info("📄 Format validation skipped (no provider specified)")
            return
        }

        // STEP 3: Check if file extension is in the provider's supported formats
        let supportedFormats = provider.supportedAudioExtensions
        if !supportedFormats.contains(fileExtension) {
            AppLogger.transcription.warning("⚠️ Unsupported format: .\(fileExtension) for \(provider.displayName)")
            throw FileTranscriptionError.unsupportedFormat(
                format: fileExtension,
                providerName: provider.displayName,
                supportedFormats: Array(supportedFormats).sorted()
            )
        }

        AppLogger.transcription.info("📄 Format .\(fileExtension) is supported by \(provider.displayName)")
    }

    /// Copies the selected file to the recordings folder with a unique name
    ///
    /// - Parameters:
    ///   - sourceURL: URL of the source file
    ///   - fileExtension: Extension for the copy, matching the file's contents
    /// - Returns: URL of the copied file in the recordings folder
    /// - Throws: FileTranscriptionError if copy fails
    private func copyFileToRecordingsFolder(_ sourceURL: URL, fileExtension ext: String) throws -> URL {
        let recordingsDirectory = getRecordingsDirectory()

        // Ensure recordings directory exists
        try FileManager.default.createDirectory(
            at: recordingsDirectory,
            withIntermediateDirectories: true,
            attributes: nil
        )

        // Generate unique filename: imported_<timestamp>_<original_name>.<ext>
        let newFileName = Self.importedCopyFileName(
            originalName: sourceURL.deletingPathExtension().lastPathComponent,
            fileExtension: ext,
            timestamp: Int(Date().timeIntervalSince1970)
        )
        let destinationURL = recordingsDirectory.appendingPathComponent(newFileName)

        // Copy file. Foundation's copy error names the destination folder even
        // when the source is what cannot be read, so a failure re-checks the
        // source first (issue #1551): it may have changed since STEP 2a.
        do {
            try FileManager.default.copyItem(at: sourceURL, to: destinationURL)
        } catch {
            try Self.checkSourceReadable(sourceURL)
            throw error
        }

        AppLogger.transcription.info("📁 Copied file to: \(destinationURL.lastPathComponent)")
        return destinationURL
    }

    /// Longest name, in UTF-8 bytes, given to the copy of an imported file.
    ///
    /// APFS allows 255 bytes, and the prefix adds 20 to the source name, so a
    /// long source name used to fail the copy (issue #1554). The files derived
    /// from the copy add more: a video's extracted `.m4a`, then VAD's
    /// `_m4a_trimmed.wav` (+17 bytes at most). 200 leaves room for all of them.
    nonisolated static let importedCopyNameMaxBytes = 200

    /// Name for the recordings-folder copy of an imported file:
    /// `imported_<timestamp>_<original name>.<ext>`, with the original name
    /// shortened (on a character boundary) so the whole name fits
    /// `importedCopyNameMaxBytes`.
    nonisolated static func importedCopyFileName(originalName: String, fileExtension ext: String, timestamp: Int) -> String {
        // A file with no extension and an unknown header keeps no extension,
        // rather than gaining a trailing dot.
        func fileName(_ stem: Substring) -> String {
            ext.isEmpty ? "imported_\(timestamp)_\(stem)" : "imported_\(timestamp)_\(stem).\(ext)"
        }
        // The file system stores names decomposed, which can take more bytes
        // than the precomposed form (é is 2 bytes, e + U+0301 is 3).
        func byteCount(_ name: String) -> Int {
            max(name.utf8.count, name.decomposedStringWithCanonicalMapping.utf8.count)
        }

        var stem = Substring(originalName)
        while !stem.isEmpty && byteCount(fileName(stem)) > importedCopyNameMaxBytes {
            stem = stem.dropLast()
        }
        return fileName(stem)
    }

    /// Gets the configured recordings directory or the legacy fallback location.
    ///
    /// - Returns: URL of the recordings directory
    private func getRecordingsDirectory() -> URL {
        RecordingsDirectory.resolve(configuredPath: settingsManager?.recordingsFolder)
    }

    /// Delete everything this import wrote into the recordings folder.
    ///
    /// That is the copy of the source file, plus the audio extracted from a video
    /// and the VAD artifacts derived from it. All of them are only tracked while
    /// no history row references them, so this never deletes a file a transcript
    /// points at.
    private func cleanupImportArtifacts(reason: String) {
        if let path = currentCopiedFilePath {
            try? FileManager.default.removeItem(atPath: path)
            currentCopiedFilePath = nil
            AppLogger.transcription.debug("🗑️ Cleaned up copied file after \(reason): \(path)")
        }

        for path in currentDerivedArtifactPaths {
            try? FileManager.default.removeItem(atPath: path)
            AppLogger.transcription.debug("🗑️ Cleaned up derived import file after \(reason): \(path)")
        }
        currentDerivedArtifactPaths.removeAll()
    }

    /// Extracts the audio track of a video import (.mp4, .mov) into `outputURL`.
    ///
    /// `AudioFileConverter` reports "no audio track" both for a real video with no
    /// sound and for a file AVFoundation cannot open at all (its track check
    /// swallows the open error). A text file named `notes.mp4` showed "No Audio
    /// in Video" (#1849). So on that answer this asks whether the file opens as
    /// media with any track: only then is it a silent video; otherwise it is not
    /// valid audio, named as the user picked it (#1428). The header sniffer is no
    /// judge of this: legacy QuickTime .mov files need not start with `ftyp`.
    ///
    /// - Parameters:
    ///   - videoURL: The copied video in the recordings folder
    ///   - outputURL: Where the extracted audio is written
    ///   - fileName: The name the user picked, for the alert
    /// - Throws: `videoHasNoAudio`, `unreadableAudio`, `CancellationError`, or the
    ///   converter's own error
    func extractAudioFromVideo(
        _ videoURL: URL,
        to outputURL: URL,
        fileName: String
    ) async throws -> (sampleRate: Double, channels: Int, duration: TimeInterval) {
        do {
            return try await AudioFileConverter().extractAudioFromVideo(from: videoURL, to: outputURL)
        } catch AudioError.noAudioTrack {
            let tracks: [AVAssetTrack]
            do {
                tracks = try await AVURLAsset(url: videoURL).load(.tracks)
            } catch is CancellationError {
                throw CancellationError()
            } catch {
                let nsError = error as NSError
                AppLogger.transcription.error("❌ Cannot open video: errorDomain=\(nsError.domain, privacy: .public) errorCode=\(nsError.code, privacy: .public)")
                throw FileTranscriptionError.unreadableAudio(fileName: fileName)
            }
            // A cancel while the tracks loaded must stay a cancel, not an alert.
            try Task.checkCancellation()
            guard !tracks.isEmpty else {
                AppLogger.transcription.error("❌ Video opened with no tracks: \(videoURL.lastPathComponent)")
                throw FileTranscriptionError.unreadableAudio(fileName: fileName)
            }
            // Video has no audio track - show user-friendly error
            throw FileTranscriptionError.videoHasNoAudio
        }
        // Other errors (e.g., exportFailed) bubble up naturally
    }

    /// Gets the duration of an audio file
    ///
    /// - Parameters:
    ///   - url: URL of the audio file
    ///   - fileName: The name the user picked, for the alert. `url` is the
    ///     renamed copy, or audio extracted from it.
    /// - Returns: Duration in seconds
    /// - Throws: Error if duration cannot be determined
    func getAudioDuration(_ url: URL, fileName: String) async throws -> TimeInterval {
        let asset = AVURLAsset(url: url)
        let duration: CMTime
        do {
            duration = try await asset.load(.duration)
        } catch is CancellationError {
            throw CancellationError()
        } catch {
            // AVFoundation's own text here is a bare "Cannot Open" or
            // "Operation Stopped" (issues #1426, #1428).
            let nsError = error as NSError
            AppLogger.transcription.error("❌ Cannot open audio: errorDomain=\(nsError.domain, privacy: .public) errorCode=\(nsError.code, privacy: .public)")
            throw FileTranscriptionError.unreadableAudio(fileName: fileName)
        }

        // Reject invalid/indefinite durations so a non-finite value never escapes
        // this helper. For some files (fragmented/streamable MP4s, indefinite tracks)
        // AVFoundation cannot resolve the duration and CMTimeGetSeconds returns NaN
        // without throwing. That NaN would later trap at Int(duration.rounded()) and
        // corrupt persisted duration via max(_, NaN), so we surface a clean error here.
        // Whichever way AVFoundation fails, the user hears the file is not
        // audio it can read, by name (#1428).
        guard duration.isValid, !duration.flags.contains(.indefinite) else {
            AppLogger.transcription.error("❌ Audio duration is invalid/indefinite: \(url.lastPathComponent)")
            throw FileTranscriptionError.unreadableAudio(fileName: fileName)
        }

        let seconds = CMTimeGetSeconds(duration)
        guard seconds.isFinite, seconds >= 0 else {
            AppLogger.transcription.error("❌ Audio duration is not finite or is negative: \(url.lastPathComponent)")
            throw FileTranscriptionError.unreadableAudio(fileName: fileName)
        }
        return seconds
    }

    /// Marks this import's History row failed, if it is still "processing".
    ///
    /// Called from every catch in `processSelectedFile`. A failure before the row
    /// exists finds no ID and writes nothing. The ID is cleared before the write,
    /// so a second caller (a cancel racing an error) cannot write twice.
    ///
    /// - Parameters:
    ///   - error: Why the import stopped. `CancellationError` is a cancel.
    ///   - audioDuration: The file's length, when the import read it.
    ///   - transcriptionProvider: The engine that failed, from
    ///     `failedRowProvider(for:modelId:)` (#1518). `nil` writes none.
    func markProcessingTranscriptFailed(
        after error: Error,
        audioDuration: TimeInterval? = nil,
        transcriptionProvider: String? = nil
    ) async {
        guard let transcriptID = processingTranscriptID else { return }
        processingTranscriptID = nil
        await writeFailedStatus(
            transcriptID,
            after: error,
            audioDuration: audioDuration,
            transcriptionProvider: transcriptionProvider
        )
    }

    /// Writes the failed status, so HistoryView shows the row as failed and
    /// offers Retry (canRetry = failed + audio file on disk).
    private func writeFailedStatus(
        _ transcriptID: NSManagedObjectID,
        after error: Error,
        audioDuration: TimeInterval? = nil,
        transcriptionProvider: String? = nil
    ) async {
        let outcome = Self.failureOutcome(for: error, audioDuration: audioDuration)
        await persistence.markTranscriptFailedInBackground(
            transcriptID: transcriptID,
            failedReason: outcome.failedReason,
            errorText: outcome.errorText,
            transcriptionProvider: transcriptionProvider
        )
        let kind = error is CancellationError ? "cancelled" : "error"
        AppLogger.transcription.info("📝 [FileImport] Marked processing transcript failed (\(kind, privacy: .public))")
    }

    /// Whether an import that stopped with `error` was a cancel, not a failure.
    ///
    /// A cancelled task is a cancel whatever the engine threw on the way out:
    /// local Whisper reports its abort as `streamingInterrupted` (#1743), and
    /// that must not show the error alert (#1871).
    nonisolated static func isCancel(_ error: Error, taskCancelled: Bool) -> Bool {
        error is CancellationError || taskCancelled
    }

    /// The `failedReason` and row text for an import that stopped with `error`.
    ///
    /// The text is empty: a failed import has no transcript, and the reason
    /// lives only in `failedReason` (Ray, #1427). Writing the error as the text
    /// made the row preview read as a transcript and Copy copy the error.
    static func failureOutcome(
        for error: Error,
        audioDuration: TimeInterval? = nil
    ) -> (failedReason: String, errorText: String) {
        if error is CancellationError {
            return ("cancelled", "")
        }
        return (failureMessage(for: error, audioDuration: audioDuration), "")
    }

    /// What the alert and the row's Reason say for an import that failed with
    /// `error`.
    ///
    /// A too-short file gets the file wording, with its length, instead of the
    /// engine's dictation wording ("record for longer"), which makes no sense
    /// for a file the user picked (#1427). A History Retry or "Retry with..."
    /// re-runs a saved file too, so it says the same (Ray, #1836).
    static func failureMessage(for error: Error, audioDuration: TimeInterval?) -> String {
        if isTooShort(error) {
            let seconds = (audioDuration ?? 0).formatted(.number.precision(.fractionLength(1)))
            return "transcribe.file.error.tooShort".localized(arguments: seconds)
        }
        return error.localizedDescription
    }

    /// True when an engine refused the audio as too short to transcribe.
    nonisolated static func isTooShort(_ error: Error) -> Bool {
        if case .audioTooShort? = error as? TranscriptionError { return true }
        return false
    }

    // MARK: - Failed row's engine (issue #1518)

    /// The `transcriptionProvider` a failed History row stores, so History
    /// shows which engine failed, or `nil` to leave the column empty.
    ///
    /// Only a `TranscriptionError` (an engine or pipeline failure) names an
    /// engine; a cancel, an import error or any other failure does not. The
    /// engine is the one the mode's model id routes to, worded as a completed
    /// row words it (`localEngineName(forModelId:)`). When the id names no
    /// local engine, a missing model's own name is used.
    ///
    /// - Parameter modelId: the mode's `model` (`Mode.model`). Empty or
    ///   `"cloud"` is a cloud mode, which this does not name.
    nonisolated static func failedRowProvider(for error: Error, modelId: String?) -> String? {
        guard let transcriptionError = error as? TranscriptionError else { return nil }
        return localEngineName(forModelId: modelId) ?? transcriptionError.missingModelName
    }

    /// The name a completed row stores as `transcriptionProvider` for a local
    /// model id, which is the engine's `TranscriptionProvider.name`: the
    /// whisper.cpp model's display name ("Tiny (Multilingual)"), else the
    /// engine's name ("Parakeet TDT"). `nil` for a cloud mode or an id no
    /// engine takes.
    ///
    /// Same order and the same tests as
    /// `TranscriptionProviderRouter.selectLocalProvider`, so it names the
    /// engine that id reaches.
    nonisolated static func localEngineName(forModelId modelId: String?) -> String? {
        let id = (modelId ?? "").trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        guard !id.isEmpty, id != "cloud" else { return nil }
        if let whisper = mapModelIdToWhisperModel(id) {
            return LibWhisperProvider.modelDisplayName(for: whisper.rawValue)
        }
        if id == "apple-speech-analyzer" {
            #if canImport(Speech)
            if #available(macOS 26.0, *) {
                return AppleSpeechAnalyzerProvider.engineName
            }
            #endif
            return nil
        }
        if id == Qwen3AsrModelManager.Constants.modelId {
            if #available(macOS 15.0, *) {
                return Qwen3AsrProvider.engineName
            }
            return nil
        }
        if id.hasPrefix("nemotron-asr-3.5-") {
            return NemotronProvider.engineName
        }
        if CohereTranscribeModels.isCohereModel(id) {
            return CohereTranscribeProvider.engineName
        }
        if id.hasPrefix("parakeet-tdt-") {
            return ParakeetProvider.engineName
        }
        return nil
    }

    /// Handles file transcription errors with appropriate UI
    ///
    /// **Purpose:**
    /// Displays user-friendly error alerts for known file transcription errors.
    /// Each error type has a specific title and message with actionable guidance.
    ///
    /// **Error Handling:**
    /// - fileTooLarge: Shows file size vs limit and provider name
    /// - unsupportedFormat: Lists supported formats for the provider
    /// - cannotReadFile: Generic file access error
    /// - copyFailed: Recording folder access error
    ///
    /// - Parameter error: The error to handle
    private func handleError(_ error: FileTranscriptionError) {
        releaseRecordingState()

        switch error {
        case .fileTooLarge(let fileSize, let limit, let providerName):
            let fileSizeStr = formatFileSize(fileSize)
            let limitStr = formatFileSize(limit)
            showErrorAlert(
                title: "transcribe.file.error.size.title".localized,
                message: String(
                    format: "transcribe.file.error.size.message".localized,
                    fileSizeStr,
                    limitStr,
                    providerName
                )
            )

        case .unsupportedFormat(let format, let providerName, let supportedFormats):
            // Format the supported extensions list: .mp3, .wav, .m4a, etc.
            let formatsStr = supportedFormats.map { ".\($0)" }.joined(separator: ", ")
            showErrorAlert(
                title: "transcribe.file.error.format.title".localized,
                message: String(
                    format: "transcribe.file.error.format.message".localized,
                    format.uppercased(),
                    providerName,
                    formatsStr
                )
            )

        case .durationTooLong(_, let limit, let providerName):
            showErrorAlert(
                title: "transcribe.file.error.title".localized,
                message: "\(providerName) supports audio up to \(Int(limit / 60)) minutes."
            )

        case .cannotReadFile:
            showErrorAlert(
                title: "transcribe.file.error.title".localized,
                message: "transcribe.file.error.read".localized
            )

        case .copyFailed:
            showErrorAlert(
                title: "transcribe.file.error.title".localized,
                message: "transcribe.file.error.copy".localized
            )

        case .webmNotSupported:
            showErrorAlert(
                title: "transcribe.file.error.format.title".localized,
                message: "transcribe.file.error.webm".localized
            )

        case .unreadableAudio, .emptyFile, .sourcePermissionDenied,
             .sourceFolderPermissionDenied, .sourcePrivacyBlocked:
            showErrorAlert(
                title: "transcribe.file.error.title".localized,
                message: error.localizedDescription
            )

        case .videoHasNoAudio:
            showErrorAlert(
                title: "transcribe.file.error.video.title".localized,
                message: "transcribe.file.error.video.noAudio".localized
            )
        }
    }

    /// Checks if a URL points to a video file type that requires audio extraction
    ///
    /// **Purpose:**
    /// Determines whether an imported file is a video container (MP4, MOV) that
    /// needs audio extraction before transcription, versus an audio file that
    /// can be sent directly to the transcription provider.
    ///
    /// **Supported Video Types:**
    /// - MP4 (.mp4, .m4v) - MPEG-4 Part 14 container
    /// - MOV (.mov) - QuickTime container
    ///
    /// - Parameter url: URL of the file to check
    /// - Returns: `true` if file is a video type requiring audio extraction
    private func isVideoFileType(_ url: URL) -> Bool {
        TranscriptAudioFiles.isVideoFile(url)
    }

    /// Shows an error alert to the user
    ///
    /// **Why ModelessAlert instead of runModal (issue #1539):** `runModal()` held the
    /// main actor until OK, and the Local API (`@MainActor`) answered nothing — not even
    /// `/health` — for as long as the alert stayed open. Same hazard as the open panel
    /// above (HYPERWHISPER-SZ).
    ///
    /// **Open Model Library (issue #2035):** when `error` is a missing local model,
    /// the alert also offers "Open Model Library", which brings the main window
    /// forward on that page, where the fix is one download click. Every other
    /// error keeps the single OK button.
    ///
    /// - Parameters:
    ///   - title: Alert title
    ///   - message: Alert message
    ///   - error: The error behind the alert, when the caller has one. It
    ///     decides the buttons (`errorAlertButtons(for:)`).
    private func showErrorAlert(title: String, message: String, error: Error? = nil) {
        let alert = NSAlert()
        alert.messageText = title
        alert.informativeText = message
        alert.alertStyle = .warning
        let buttons = Self.errorAlertButtons(for: error)
        for button in buttons {
            alert.addButton(withTitle: button.title)
        }
        if buttons.count > 1, let okIndex = buttons.firstIndex(of: .ok) {
            // OK is not the first (Return) button here, so give it Escape:
            // AppKit maps Escape only to a button titled "Cancel".
            alert.buttons[okIndex].keyEquivalent = "\u{1b}"
        }
        // Strong on purpose: the import task ends, and its caller drops the
        // flow, while the modeless alert is still open. A weak capture is nil
        // by the click and the button would do nothing. `ModelessAlert` drops
        // the completion once the alert closes, so the flow lives only as
        // long as its alert.
        ModelessAlert.show(alert) { response in
            Self.performErrorAlertAction(for: response, buttons: buttons) {
                self.openModelLibrary()
            }
        }
    }

    /// A button on the Transcription Error alert (issue #2035).
    enum ErrorAlertButton: Equatable {
        case openModelLibrary
        case ok

        var title: String {
            switch self {
            case .openModelLibrary: return "transcription.error.openModelLibrary".localized
            case .ok: return "common.ok".localized
            }
        }
    }

    /// The alert's buttons for `error`, in the order they are added (the first
    /// is the default, Return button).
    ///
    /// A missing local model gets "Open Model Library" first, then OK: the
    /// codebase's other action alerts (Accessibility "Open Settings" / Cancel)
    /// put the action first, and the fix is the likely next step. Anything
    /// else, or no error, gets OK alone, as before.
    nonisolated static func errorAlertButtons(for error: Error?) -> [ErrorAlertButton] {
        // Matched with no payload binding: the model and mode names (#1518)
        // do not change the buttons.
        if case .modelNotDownloaded? = error as? TranscriptionError {
            return [.openModelLibrary, .ok]
        }
        return [.ok]
    }

    /// Runs the action of the button the user clicked. OK only closes the
    /// alert, which `ModelessAlert` has already done.
    ///
    /// - Parameters:
    ///   - response: `.alertFirstButtonReturn`, … for the clicked button.
    ///   - buttons: The buttons as `errorAlertButtons(for:)` returned them.
    ///   - openModelLibrary: What "Open Model Library" does; tests pass a spy.
    static func performErrorAlertAction(
        for response: NSApplication.ModalResponse,
        buttons: [ErrorAlertButton],
        openModelLibrary: () -> Void
    ) {
        let index = response.rawValue - NSApplication.ModalResponse.alertFirstButtonReturn.rawValue
        guard buttons.indices.contains(index) else { return }
        switch buttons[index] {
        case .openModelLibrary:
            openModelLibrary()
        case .ok:
            break
        }
    }

    /// "Open Model Library" on the error alert: show the main window, then go
    /// to Model Library as the menu bar's History and Settings items do.
    private func openModelLibrary() {
        Self.openModelLibrary(appState: appState) {
            self.openMainWindowWithHistory()
        }
    }

    /// The click is the user's own choice of page, so it is `.userChosen`: an
    /// open mode editor with unsaved changes asks "Discard unsaved changes?"
    /// first, exactly as a sidebar or menu-bar pick does (issue #1525).
    ///
    /// - Parameters:
    ///   - appState: Where the page lives.
    ///   - bringMainWindowForward: Activates the app and orders the main window
    ///     front (or creates it); tests pass a spy.
    static func openModelLibrary(appState: AppState?, bringMainWindowForward: () -> Void) {
        bringMainWindowForward()
        appState?.requestNavigation(to: .modelLibrary, trigger: .userChosen)
    }

    /// Opens the main window and navigates to History view
    ///
    /// **Purpose:**
    /// Ensures the main window is visible and showing the History view when file
    /// transcription starts. This provides immediate feedback to the user.
    ///
    /// **Window Creation:**
    /// - If a main window already exists, it's brought to front
    /// - If no window exists (e.g., app launched minimized), uses the `onOpenMainWindow`
    ///   callback to create one via SwiftUI's `openWindow(id:)`
    ///
    /// **Why a callback?**
    /// This manager doesn't have access to SwiftUI's Environment, so it can't call
    /// `openWindow(id:)` directly. The callback is provided by the caller (a SwiftUI view)
    /// which does have access to the environment.
    private func openMainWindowWithHistory() {
        let methodStart = CFAbsoluteTimeGetCurrent()
        AppLogger.transcription.debug("📋 [FileTranscription] openMainWindowWithHistory() started")

        // A dropped/picked audio file is a deliberate request for the History
        // window, so `launchMinimized` must not order it out 0.3s later — on a
        // login-item launch this can be the first main-window appearance of the
        // process. Marked here as well as in the STEP 3 callback because STEPs 1
        // and 2 below re-use an existing window, which the pending launch hide
        // would still take.
        HyperWhisperApp.suppressLaunchMinimizedHide()

        // Activate the app so it comes to foreground
        NSApp.activate(ignoringOtherApps: true)
        let activateElapsed = (CFAbsoluteTimeGetCurrent() - methodStart) * 1000
        AppLogger.transcription.debug("📋 [FileTranscription] NSApp.activate completed in \(String(format: "%.2f", activateElapsed))ms")

        // STEP 1: Check the stored window reference first (most reliable)
        // This avoids timing issues where the window exists but hasn't had its identifier set yet
        if let mainWindow = MainWindowStore.window {
            let findElapsed = (CFAbsoluteTimeGetCurrent() - methodStart) * 1000
            AppLogger.transcription.debug("📋 [FileTranscription] Found main window via MainWindowStore in \(String(format: "%.2f", findElapsed))ms, bringing to front...")
            mainWindow.makeKeyAndOrderFront(nil)
            let totalElapsed = (CFAbsoluteTimeGetCurrent() - methodStart) * 1000
            AppLogger.transcription.debug("📋 [FileTranscription] openMainWindowWithHistory() completed (reused stored window) in \(String(format: "%.2f", totalElapsed))ms")
            return
        }

        // STEP 2: Fallback - search by identifier (for edge cases where WindowConfigurator hasn't run)
        let windowCount = NSApplication.shared.windows.count
        AppLogger.transcription.debug("📋 [FileTranscription] MainWindowStore.window is nil, searching \(windowCount) windows by identifier...")

        if let mainWindow = NSApplication.shared.windows.first(where: { window in
            window.identifier == .hyperwhisperMainWindow
        }) {
            let findElapsed = (CFAbsoluteTimeGetCurrent() - methodStart) * 1000
            AppLogger.transcription.debug("📋 [FileTranscription] Found existing main window by identifier in \(String(format: "%.2f", findElapsed))ms, bringing to front...")
            mainWindow.makeKeyAndOrderFront(nil)
            let totalElapsed = (CFAbsoluteTimeGetCurrent() - methodStart) * 1000
            AppLogger.transcription.debug("📋 [FileTranscription] openMainWindowWithHistory() completed (reused window by identifier) in \(String(format: "%.2f", totalElapsed))ms")
            return
        }

        let findElapsed = (CFAbsoluteTimeGetCurrent() - methodStart) * 1000
        AppLogger.transcription.debug("📋 [FileTranscription] No existing main window found after \(String(format: "%.2f", findElapsed))ms")

        // STEP 3: No existing window found - use callback to create one
        // This handles the case when app is launched minimized (menu bar only)
        // and no main window exists yet
        if let openWindow = onOpenMainWindow {
            AppLogger.transcription.debug("📋 [FileTranscription] Calling onOpenMainWindow callback...")
            openWindow()
            let totalElapsed = (CFAbsoluteTimeGetCurrent() - methodStart) * 1000
            AppLogger.transcription.debug("📋 [FileTranscription] openMainWindowWithHistory() completed (created window) in \(String(format: "%.2f", totalElapsed))ms")
        } else {
            // Fallback: If no callback provided, log a warning
            // The window might be created later when user interacts with the app
            AppLogger.transcription.warning("⚠️ No main window found and no callback to create one")
        }
    }
}

// MARK: - Error Types

/// An import that stopped after its History row exists, for a reason that is not
/// a `FileTranscriptionError` (those are all raised before the row exists).
enum FileImportFailure: Error, LocalizedError {
    /// The flow lost its `TranscriptionPipeline` (it is held weakly).
    case pipelineUnavailable

    var errorDescription: String? {
        switch self {
        case .pipelineUnavailable:
            return "Transcription manager unavailable"
        }
    }
}

/// Errors that can occur during file transcription
///
/// **Purpose:**
/// Provides structured error handling for the file transcription workflow with
/// user-friendly error messages that include actionable guidance.
///
/// **Error Cases:**
/// - `fileTooLarge`: File exceeds provider's size limit (e.g., OpenAI's 25 MB limit)
/// - `unsupportedFormat`: File format not supported by the selected provider
/// - `cannotReadFile`: Unable to access or read the selected file
/// - `copyFailed`: Failed to copy file to the recordings folder
/// - `videoHasNoAudio`: Video file contains no audio track to extract
enum FileTranscriptionError: Error, LocalizedError {
    /// File size exceeds the provider's maximum allowed size
    case fileTooLarge(fileSize: Int64, limit: Int64, providerName: String)

    /// Audio format is not supported by the selected cloud provider
    /// - Parameters:
    ///   - format: The file extension that was attempted (e.g., "flac")
    ///   - providerName: Display name of the provider (e.g., "OpenAI")
    ///   - supportedFormats: List of formats the provider accepts
    case unsupportedFormat(format: String, providerName: String, supportedFormats: [String])

    /// Known duration exceeds the selected provider's hard limit.
    case durationTooLong(duration: TimeInterval, limit: TimeInterval, providerName: String)

    /// Cannot read or access the selected file
    case cannotReadFile

    /// Failed to copy file to recordings folder
    case copyFailed

    /// Video file does not contain an audio track
    /// This occurs when importing a video file (MP4, MOV) that has no audio,
    /// such as a screen recording without microphone input.
    case videoHasNoAudio

    /// The file is WebM (by header or, failing that, by name). AVFoundation has
    /// no WebM/Opus decoder, and none is added (issue #1426).
    case webmNotSupported

    /// AVFoundation could not open the audio, whatever the file is called.
    /// `fileName` is the name the user picked.
    case unreadableAudio(fileName: String)

    /// The picked file is 0 bytes (#1428).
    case emptyFile(fileName: String)

    /// The picked file's own permissions forbid reading it (EACCES on open,
    /// issue #1551).
    case sourcePermissionDenied(fileName: String)

    /// A folder in the picked file's path cannot be entered (EACCES on stat,
    /// issue #1551).
    case sourceFolderPermissionDenied(fileName: String)

    /// macOS privacy protection blocked the read (EPERM, issue #1551). The one
    /// case where Full Disk Access is the fix.
    case sourcePrivacyBlocked(fileName: String)

    var errorDescription: String? {
        switch self {
        case .fileTooLarge(_, _, let providerName):
            return "File exceeds \(providerName) size limit"
        case .unsupportedFormat(let format, let providerName, _):
            return "\(providerName) does not support .\(format) files"
        case .durationTooLong(_, _, let providerName):
            return "File exceeds \(providerName) duration limit"
        case .cannotReadFile:
            return "Cannot read file"
        case .copyFailed:
            return "Failed to copy file"
        case .videoHasNoAudio:
            return "Video has no audio track"
        case .webmNotSupported:
            return "transcribe.file.error.webm".localized
        case .unreadableAudio(let fileName):
            return "transcribe.file.error.notAudio".localized(arguments: fileName)
        case .emptyFile(let fileName):
            return "transcribe.file.error.empty".localized(arguments: fileName)
        case .sourcePermissionDenied(let fileName):
            return "transcribe.file.error.permission".localized(arguments: fileName)
        case .sourceFolderPermissionDenied(let fileName):
            return "transcribe.file.error.folderPermission".localized(arguments: fileName)
        case .sourcePrivacyBlocked(let fileName):
            return "transcribe.file.error.privacy".localized(arguments: fileName)
        }
    }
}
