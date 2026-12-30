//
//  AutoDeleteCleanupService.swift
//  hyperwhisper
//
//  AUTO-DELETE CLEANUP SERVICE
//  Handles automatic deletion of old recordings and transcripts based on user settings.
//
//  RESPONSIBILITIES:
//  - Perform cleanup on app launch
//  - Run periodic cleanup based on timer
//  - Delete transcripts older than the configured duration
//  - Delete associated audio files (original, trimmed, and the derived `.m4a`
//    files no column records — see `TranscriptAudioFiles`, #1513)
//
//  CLEANUP FLOW:
//  1. Read the settings once, off the main actor, and check if auto-delete is enabled
//  2. Calculate the cutoff date from that same read (time unit and value)
//  3. In ONE uninterrupted serial-writer transaction: fetch transcripts older than the
//     cutoff date, collect every audio file path to remove (original + trimmed +
//     derived, via `PersistenceController.audioFilePathsToDelete`),
//     delete those transcripts from Core Data, and save
//  4. If the fetch or save fails, abort — nothing is unlinked
//  5. Delete those files from disk in one batch, off the main actor
//  6. Back on the main actor: tally the stats, log them, record them
//
//  WHY THE CORE DATA WORK COMES FIRST:
//  Step 3 runs on the same long-lived writer as transcript path rewrites. The
//  fetch, snapshot, deletes, and save cannot interleave with another writer
//  operation. Only a plain Sendable value containing `[String]` paths and a count
//  crosses back to the main actor; managed objects never leave their context.
//
//  THE TRADE-OFF, DELIBERATELY ACCEPTED:
//  A pass interrupted between the save and the unlink — quit, crash, force-kill —
//  leaves audio files on disk that no Core Data row references, and NOTHING in
//  the app sweeps them up. `CrashRecoveryManager.scanForUnclaimedWAVCandidates`
//  is not that sweep: it matches only `.incomplete_*.wav` files and only
//  synthesizes stub `RecordingSession` rows, freeing no disk. Auto-delete removes
//  only finalized files — `recording_<uuid>.wav`, converted `.m4a`,
//  `<name>_trimmed.<ext>` — none of which carry that prefix. So those bytes leak
//  permanently. The pre-reorder order was self-healing here: the unlink came
//  first and the single trailing save meant an interrupted pass discarded its
//  pending deletes, and the next tick redid the work.
//
//  We take the leak anyway. The other order corrupts the user's data instead —
//  a surviving row pointing at a file that is already gone, which the History UI
//  renders as a playable recording that silently fails — and it reopens the
//  snapshot races above. Leaked bytes are invisible and recoverable; a dead
//  History row is neither. A persisted, retryable deletion queue would close both
//  and is deliberately out of scope for this change.
//
//  SCHEDULING:
//  - Runs immediately on app launch (if enabled)
//  - Runs periodically based on the configured time unit:
//    - Minutes: checks every 1 minute
//    - Hours: checks every 5 minutes
//    - Days: checks every 1 hour
//  - Can be triggered manually via performCleanup()
//

import Foundation
import Combine
import os

// MARK: - Off-Main-Actor Settings Reads

/// Serial queue for the timer's settings reads (HYPERWHISPER-Y0, #880).
///
/// A plain UserDefaults read can still wait on cfprefsd. On this queue that wait
/// parks one GCD thread, never the main thread and never a Swift
/// concurrency pool thread (`Task.detached` would park a pool thread on every
/// tick for as long as cfprefsd stays slow). Serial, so a stuck cfprefsd queues
/// later ticks behind one read instead of fanning out.
private let autoDeleteSettingsReadQueue = DispatchQueue(
    label: "com.hyperwhisper.autoDelete.settingsRead",
    qos: .utility
)

/// Runs `read` on `autoDeleteSettingsReadQueue` and returns its result, so the
/// calling actor is suspended, not blocked, while the read waits.
private func readSettingOffMainActor<T: Sendable>(_ read: @escaping @Sendable () -> T) async -> T {
    await withCheckedContinuation { continuation in
        autoDeleteSettingsReadQueue.async {
            continuation.resume(returning: read())
        }
    }
}

// MARK: - Auto-Delete Cleanup Service

/// Service responsible for automatically deleting old recordings based on user settings
///
/// USAGE:
/// ```swift
/// let service = AutoDeleteCleanupService(
///     settingsManager: autoDeleteSettings,
///     persistenceController: PersistenceController.shared
/// )
/// service.startPeriodicCleanup()
/// ```
///
/// THREAD SAFETY:
/// - All cleanup Core Data operations happen on the serial background writer
/// - File system operations happen on background threads: the blocking deletes
///   run in `FileDeletion.deleteFiles(at:)`, which does its work on a detached
///   task (HYPERWHISPER-HF)
/// - Timer fires on main thread to coordinate with Core Data
@MainActor
class AutoDeleteCleanupService: ObservableObject {

    // MARK: - Logger

    /// Logger for cleanup operations
    private let logger = Logger(subsystem: "com.hyperwhisper.app", category: "AutoDeleteCleanup")

    // MARK: - Dependencies

    /// Settings manager that holds auto-delete configuration
    private let settingsManager: AutoDeleteSettingsManager

    /// Core Data persistence controller for transcript operations
    private let persistenceController: PersistenceController
    private weak var appState: AppState?

    // MARK: - State

    /// Timer for periodic cleanup
    private var cleanupTimer: Timer?

    /// Combine cancellables for observing settings changes
    private var cancellables = Set<AnyCancellable>()

    /// Tracks the last time unit to detect changes and reschedule timer
    private var lastTimeUnit: AutoDeleteTimeUnit?

    /// Whether a cleanup operation is currently in progress
    @Published private(set) var isCleanupInProgress: Bool = false

    /// Whether a pass is waiting on its off-main-actor settings read (#880).
    /// While it is, a new pass returns at once instead of queueing another read,
    /// so a stuck cfprefsd holds one waiting pass, not one per timer tick.
    private var isSettingsReadInFlight = false

    /// Statistics from the last cleanup operation
    @Published private(set) var lastCleanupStats: CleanupStats?

    /// Date of the last cleanup operation
    @Published private(set) var lastCleanupDate: Date?

    /// Date of the next scheduled cleanup operation
    @Published private(set) var nextCleanupDate: Date?

    // MARK: - Cleanup Statistics

    /// Statistics from a cleanup operation
    struct CleanupStats {
        /// Number of transcripts deleted
        let transcriptsDeleted: Int
        /// Number of audio files deleted
        let audioFilesDeleted: Int
        /// Total bytes freed from disk
        let bytesFreed: Int64
        /// Duration of the cleanup operation
        let durationSeconds: TimeInterval

        /// Human-readable summary of the cleanup
        var summary: String {
            if transcriptsDeleted == 0 {
                return NSLocalizedString(
                    "history.autoDelete.cleanup.noItems",
                    value: "No recordings to delete",
                    comment: ""
                )
            }

            let format = NSLocalizedString(
                "history.autoDelete.cleanup.summary",
                value: "Deleted %d recording(s) and freed %@",
                comment: "Format: Deleted [count] recording(s) and freed [size]"
            )
            return String(format: format, transcriptsDeleted, ByteCountFormatter.string(fromByteCount: bytesFreed, countStyle: .file))
        }
    }

    // MARK: - Initialization

    /// Creates a new cleanup service
    ///
    /// - Parameters:
    ///   - settingsManager: The auto-delete settings manager
    ///   - persistenceController: The Core Data persistence controller
    init(
        settingsManager: AutoDeleteSettingsManager,
        persistenceController: PersistenceController = .shared,
        appState: AppState? = nil
    ) {
        self.appState = appState
        self.settingsManager = settingsManager
        self.persistenceController = persistenceController

        // OBSERVE TIME UNIT CHANGES:
        // When the user changes the time unit (minutes/hours/days), we need to
        // reschedule the cleanup timer to use the appropriate interval.
        // This ensures cleanup frequency matches user expectations.
        settingsManager.objectWillChange
            .receive(on: RunLoop.main)
            .sink { [weak self] _ in
                self?.checkAndRescheduleIfNeeded()
            }
            .store(in: &cancellables)

        logger.info("AutoDeleteCleanupService initialized")
    }

    /// Checks if the time unit has changed and reschedules the timer if needed
    private func checkAndRescheduleIfNeeded() {
        let currentUnit = settingsManager.autoDeleteTimeUnit

        // Only reschedule if time unit changed and timer is active
        if let lastUnit = lastTimeUnit, lastUnit != currentUnit, cleanupTimer != nil {
            logger.info("Time unit changed from \(lastUnit.rawValue, privacy: .public) to \(currentUnit.rawValue, privacy: .public), rescheduling timer")
            scheduleCleanupTimer(for: currentUnit)
        }

        lastTimeUnit = currentUnit
    }

    deinit {
        cleanupTimer?.invalidate()
    }

    // MARK: - Public Methods

    /// Starts periodic cleanup with the configured interval
    /// Cleanup runs immediately on start, then at intervals based on the time unit setting
    func startPeriodicCleanup() {
        // Track current time unit for change detection. Read once here and
        // handed to the scheduler, so starting does one settings read, not three.
        let timeUnit = settingsManager.autoDeleteTimeUnit
        lastTimeUnit = timeUnit

        // Run cleanup immediately on start
        Task {
            await performCleanup()
        }

        // Schedule cleanup based on time unit setting
        scheduleCleanupTimer(for: timeUnit)

        let intervalDescription = AutoDeleteCleanupService.cleanupIntervalDescription(for: timeUnit)
        logger.info("Periodic cleanup started (interval: \(intervalDescription, privacy: .public))")
    }

    /// Schedules the cleanup timer based on the current time unit setting
    ///
    /// INTERVAL LOGIC:
    /// - Minutes: check every 1 minute (60s) - for quick deletion needs
    /// - Hours: check every 5 minutes (300s) - reasonable responsiveness
    /// - Days: check every 1 hour (3600s) - no need for frequent checks
    ///
    /// - Parameter timeUnit: The unit the caller has just read. Taking it as a
    ///   parameter keeps this method free of settings reads of its own.
    private func scheduleCleanupTimer(for timeUnit: AutoDeleteTimeUnit) {
        cleanupTimer?.invalidate()

        let interval = AutoDeleteCleanupService.cleanupInterval(for: timeUnit)
        nextCleanupDate = Date().addingTimeInterval(interval)

        cleanupTimer = Timer.scheduledTimer(withTimeInterval: interval, repeats: true) { [weak self] _ in
            Task { @MainActor in
                await self?.performCleanup()
                // Update next cleanup date after each run from the timer's own
                // schedule, with no settings read: this runs on every tick
                // (#880). A unit change replaces this timer, and the new one's
                // fire date is the right answer then too.
                guard let self else { return }
                self.nextCleanupDate = self.cleanupTimer?.fireDate ?? Date().addingTimeInterval(interval)
            }
        }
    }

    /// Returns the appropriate cleanup interval in seconds for a time unit
    private static func cleanupInterval(for timeUnit: AutoDeleteTimeUnit) -> TimeInterval {
        switch timeUnit {
        case .minutes:
            return 60       // Check every 1 minute
        case .hours:
            return 300      // Check every 5 minutes
        case .days:
            return 3600     // Check every 1 hour
        }
    }

    /// Human-readable description of the cleanup interval for logging
    private static func cleanupIntervalDescription(for timeUnit: AutoDeleteTimeUnit) -> String {
        switch timeUnit {
        case .minutes:
            return "every 1 minute"
        case .hours:
            return "every 5 minutes"
        case .days:
            return "every 1 hour"
        }
    }

    /// Performs a cleanup operation based on current settings.
    ///
    /// See the CLEANUP FLOW note at the top of this file for the ordering and why
    /// the Core Data work has to finish before the off-actor file deletion.
    ///
    /// - Returns: The cleanup statistics, or `nil` when no cleanup happened —
    ///   another pass is still waiting on its settings read, auto-delete is
    ///   disabled, a pass is already running, no cutoff date could
    ///   be calculated, or the Core Data save did not commit (in which case the
    ///   pending deletes are rolled back and no file is touched). A fetch failure
    ///   also returns `nil` and leaves files and success state untouched.
    @discardableResult
    func performCleanup() async -> CleanupStats? {
        // Early exit if disabled or already running.
        //
        // Every setting this pass needs (enabled, unit, value) is read ONCE, off
        // the main actor, straight from UserDefaults, on every call
        // (HYPERWHISPER-Y0, #880). The gate and the cutoff both come from that
        // one snapshot. Reading them through the @AppStorage-backed properties
        // here put synchronous cfprefsd round trips on the main thread once a
        // minute, with auto-delete off or on, and a slow cfprefsd froze the app.
        //
        // If an earlier pass is still waiting on its read (a stuck cfprefsd),
        // this pass skips instead of queueing a second read behind it.
        guard !isSettingsReadInFlight else {
            logger.debug("Auto-delete settings read still in flight, skipping cleanup")
            return nil
        }
        isSettingsReadInFlight = true
        let settingsManager = self.settingsManager
        let settings = await readSettingOffMainActor {
            settingsManager.settingsSnapshotFromDefaults()
        }
        isSettingsReadInFlight = false

        guard settings.enabled else {
            logger.debug("Auto-delete is disabled, skipping cleanup")
            return nil
        }

        guard !isCleanupInProgress else {
            logger.warning("Cleanup already in progress, skipping")
            return nil
        }

        // Get the cutoff date from the same snapshot (no main-actor read)
        guard let cutoffDate = settings.deletionCutoffDate() else {
            logger.warning("Could not calculate cutoff date, skipping cleanup")
            return nil
        }

        isCleanupInProgress = true
        // Placed immediately AFTER the flag is set, never at the top of the
        // function: a top-level defer would also fire on the `guard
        // !isCleanupInProgress` early return above and clear the flag out from
        // under the cleanup that is actually running. This body now has a
        // suspension point (the file-deletion hop), so every exit path has to
        // clear the flag exactly once.
        defer { isCleanupInProgress = false }
        let startTime = CFAbsoluteTimeGetCurrent()

        logger.info("Starting auto-delete cleanup. Cutoff date: \(cutoffDate, privacy: .public)")

        // STEP 1 (serial writer): fetch, snapshot paths, delete rows, and save as
        // one uninterrupted transaction. Only plain values return to this actor.
        guard var transaction = await persistenceController.deleteTranscriptsOlderThanInBackground(cutoffDate) else {
            logger.error("Auto-delete aborted: Core Data transaction failed; no audio files were deleted.")
            SentryService.captureMessage(
                "Auto-delete aborted: Core Data transaction failed",
                level: .error,
                tags: ["component": "AutoDeleteCleanupService"]
            )
            return nil
        }

        guard transaction.transcriptsDeleted > 0 else {
            lastCleanupDate = Date()

            let stats = CleanupStats(
                transcriptsDeleted: 0,
                audioFilesDeleted: 0,
                bytesFreed: 0,
                durationSeconds: CFAbsoluteTimeGetCurrent() - startTime
            )
            lastCleanupStats = stats

            logger.info("No transcripts older than cutoff date found")
            return stats
        }

        // Each Core Data transaction has at most 100 rows. Yield between batches
        // so stop-flow writes can enter the shared writer and quit only waits for
        // one bounded transaction.
        var transcriptsDeleted = 0
        var audioFilesDeleted = 0
        var bytesFreed: Int64 = 0
        var failedDeletionCount = 0
        var pathsAttempted = 0

        while true {
            logger.info("Found \(transaction.transcriptsDeleted, privacy: .public) transcripts to delete in this batch")
            transcriptsDeleted += transaction.transcriptsDeleted

            // The path list is deliberately not de-duplicated. Duplicate entries
            // preserve the existing sequential deletion and stats behavior.
            let paths = transaction.audioPaths
            // A newer row can still own the audio. Prefer the failed row's
            // identity, falling back to unowned files if its write failed.
            if let appState, let pending = appState.pendingRetryAudioPath {
                let write = appState.pendingRetryFailedRowWrite
                let id = await write?.value
                if appState.pendingRetryAudioPath == pending, appState.pendingRetryFailedRowWrite == write,
                   id.map({ transaction.deletedObjectIDs.contains($0) }) ?? paths.contains(pending) {
                    if appState.pendingRetriesRunning > 0 {
                        appState.clearPendingRetry(handledInHistory: [pending], deleted: true)
                    } else {
                        appState.pendingRetryAudioPath = nil
                        if appState.recordingState == .idle { appState.showRecordingDialog = false }
                    }
                }
            }
            pathsAttempted += paths.count
            let results = await FileDeletion.deleteFiles(at: paths)

            for result in results {
                if result.deleted {
                    audioFilesDeleted += 1
                    bytesFreed += result.bytesFreed
                    logger.debug("Deleted audio file")
                } else if result.failureDescription != nil {
                    failedDeletionCount += 1
                    logger.error("Failed to delete audio file")
                }
            }

            guard transaction.hasMore else { break }
            await Task.yield()
            guard let next = await persistenceController.deleteTranscriptsOlderThanInBackground(cutoffDate) else {
                // Earlier batches are already committed and their files are
                // already handled, so report truthful partial success.
                logger.error("Auto-delete stopped after a later Core Data batch failed")
                break
            }
            transaction = next
        }

        // One event per pass, not one per file: a failing volume fails every
        // path in the batch, and this is the only signal that auto-delete is
        // silently leaking disk in production. Keep paths out of both logs and reports.
        if failedDeletionCount > 0 {
            SentryService.captureMessage(
                "Auto-delete could not remove some audio files",
                level: .warning,
                extras: [
                    "failedDeletions": failedDeletionCount,
                    "pathsAttempted": pathsAttempted
                ],
                tags: ["component": "AutoDeleteCleanupService"]
            )
        }

        let duration = CFAbsoluteTimeGetCurrent() - startTime
        lastCleanupDate = Date()

        let stats = CleanupStats(
            transcriptsDeleted: transcriptsDeleted,
            audioFilesDeleted: audioFilesDeleted,
            bytesFreed: bytesFreed,
            durationSeconds: duration
        )
        lastCleanupStats = stats

        logger.info("""
            Auto-delete cleanup complete:
            - Transcripts deleted: \(stats.transcriptsDeleted, privacy: .public)
            - Audio files deleted: \(stats.audioFilesDeleted, privacy: .public)
            - Bytes freed: \(stats.bytesFreed, privacy: .public)
            - Duration: \(stats.durationSeconds, format: .fixed(precision: 2))s
            """)

        // Report to Sentry for diagnostics (non-error, just breadcrumb)
        if AppLogger.isErrorLoggingEnabled {
            SentryService.addBreadcrumb(
                message: "Auto-delete cleanup completed",
                category: "auto-delete",
                data: [
                    "transcriptsDeleted": stats.transcriptsDeleted,
                    "audioFilesDeleted": stats.audioFilesDeleted,
                    "bytesFreed": stats.bytesFreed
                ]
            )
        }

        return stats
    }

}
