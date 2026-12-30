//
//  AppState.swift
//  hyperwhisper
//
//  Created by Rehman Amjad on 16/08/2025.
//
//  CENTRAL APPLICATION STATE MANAGER
//  This class serves as the single source of truth for the app's UI state.
//  It uses the ObservableObject protocol to notify SwiftUI views of changes.
//  
//  Design Pattern: This follows the MVVM (Model-View-ViewModel) pattern where
//  this class acts as a ViewModel, managing state between the Model (data) and View (UI).

import SwiftUI
import Combine  // For advanced reactive programming features
import CoreData
import AppKit  // For app activation checks
import os  // For structured logging with Logger

// MARK: - Navigation Item Enum

/// Represents the different sections in the sidebar navigation
/// Using an enum ensures type safety - we can't accidentally navigate to a non-existent section
enum NavigationItem: String, CaseIterable, Identifiable {
    case home = "Home"
    case modes = "Modes"
    case vocabulary = "Vocabulary"
    case modelLibrary = "Model Library"
    case history = "History"
    case settings = "Settings"

    /// Identifiable conformance allows this to be used in SwiftUI ForEach
    var id: String { self.rawValue }

    /// Stable, locale-free id for UI tests: "sidebar.<id>" and "page.<id>".
    var accessibilityID: String {
        switch self {
        case .home: return "home"
        case .modes: return "modes"
        case .vocabulary: return "vocabulary"
        case .modelLibrary: return "modelLibrary"
        case .history: return "history"
        case .settings: return "settings"
        }
    }

    /// SF Symbol icon for each navigation item
    /// These are Apple's built-in scalable icons that look great at any size
    var icon: String {
        switch self {
        case .home:
            return "house.fill"  // Filled house icon for home
        case .modes:
            return "square.stack.3d.up.fill"  // Stack icon for multiple modes
        case .vocabulary:
            return "character.book.closed.fill"  // Book icon for vocabulary
        case .modelLibrary:
            return "books.vertical.fill"
        case .history:
            return "clock.fill"  // Clock icon for history
        case .settings:
            return "gearshape.fill"  // Gear icon for settings
        }
    }

    /// Localized title for display in the UI
    var localizedTitle: String {
        switch self {
        case .home: return "sidebar.home".localized
        case .modes: return "sidebar.modes".localized
        case .vocabulary: return "sidebar.vocabulary".localized
        case .modelLibrary: return "sidebar.modelLibrary".localized
        case .history: return "sidebar.history".localized
        case .settings: return "sidebar.settings".localized
        }
    }

    /// Help text shown when hovering over the navigation item
    var helpText: String {
        switch self {
        case .home:
            return "sidebar.home.help".localized
        case .modes:
            return "sidebar.modes.help".localized
        case .vocabulary:
            return "sidebar.vocabulary.help".localized
        case .modelLibrary:
            return "sidebar.modelLibrary.help".localized
        case .history:
            return "sidebar.history.help".localized
        case .settings:
            return "sidebar.settings.help".localized
        }
    }
}

// MARK: - Page change gate wiring (issue #1672)
//
// An extension here, beside NavigationItem, so the setters of
// `displayedNavigationItem` and `pageSheetDismissalRequest` stay private to
// this file. The rules are in `PageChangeGate`; pages report and close their
// presentations through `PagePresentations`.

@MainActor
extension AppState {

    /// Whether a sheet that a page owns is up on the main window. A sheet no
    /// page change removes (MainAppView's alerts, the auto-paste NSAlert, an
    /// AppKit file panel) does not count, so it neither holds nor cancels
    /// navigation.
    var mainWindowHasPageSheet: Bool {
        if let override = pageSheetPresenceOverride { return override() }
        // The onboarding sheet belongs to MainAppView itself, not to a page,
        // so a page change does not remove it. Holding the page for it would
        // only delay onboarding's own page changes.
        if showOnboarding { return false }
        return PagePresentations.shared.pageOwnsAttachedSheet
    }

    /// Every write to `selectedNavigationItem` comes here (its `didSet`), so
    /// the menu bar, the sidebar, `navigate(to:)` and every direct write are
    /// all covered by one rule.
    func routePageChange(to item: NavigationItem) {
        if item != .modelLibrary, modelLibraryFocus != nil { modelLibraryFocus = nil }
        switch pageChangeGate.request(item, sheetPresented: mainWindowHasPageSheet) {
        case .show(let page):
            // Inside the caller's transaction, so `navigate(to:)` still animates.
            stopPageChangeWait()
            displayedNavigationItem = page
        case .waitForSheet:
            AppLogger.ui.info("Page change to \(item.rawValue, privacy: .public) waits for the open sheet to close (#1672)")
            pageSheetDismissalRequest &+= 1
            PagePresentations.shared.requestClose()
            startPageChangeWait()
        case .cancelled:
            // `request` never cancels; only `recheck` does.
            stopPageChangeWait()
        case .unchanged:
            // The gate has dropped any held page (the shown page was asked for).
            stopPageChangeWait()
        }
    }

    /// Checks a held page change. Shows the page once the sheet has gone.
    /// Never while the sheet is still attached: past the wait limit the held
    /// page change is cancelled and the selection goes back to the shown page.
    /// - Returns: true while the page is still held.
    @discardableResult
    func recheckPendingPageChange(now: Date = Date()) -> Bool {
        let limitPassed = pageChangeWaitDeadline.map { now >= $0 } ?? true
        let held = pageChangeGate.pending
        switch pageChangeGate.recheck(sheetPresented: mainWindowHasPageSheet, waitLimitPassed: limitPassed) {
        case .show(let page):
            stopPageChangeWait()
            displayedNavigationItem = page
            return false
        case .waitForSheet:
            return true
        case .cancelled(let shown):
            let heldName = held?.rawValue ?? "none"
            AppLogger.ui.warning("Page change to \(heldName, privacy: .public) cancelled: the sheet did not close within the wait limit, staying on \(shown.rawValue, privacy: .public) (#1672)")
            stopPageChangeWait()
            // Put the sidebar back on the page the window shows. The gate has
            // already dropped the held page and still shows `shown`, so this
            // write routes to `.unchanged` and is never held again.
            selectedNavigationItem = shown
            return false
        case .unchanged:
            stopPageChangeWait()
            return false
        }
    }

    /// Polls on later run-loop turns, never inside the update that closed the
    /// sheet: the page is removed only after AppKit has detached the sheet.
    private func startPageChangeWait() {
        guard pageChangeWaitTask == nil else { return }
        pageChangeWaitDeadline = Date().addingTimeInterval(PageChangeGate.sheetWaitLimit)
        let interval = UInt64(PageChangeGate.sheetPollInterval * 1_000_000_000)
        pageChangeWaitTask = Task { @MainActor [weak self] in
            while !Task.isCancelled {
                try? await Task.sleep(nanoseconds: interval)
                guard let self, !Task.isCancelled else { return }
                if !self.recheckPendingPageChange() { return }
            }
        }
    }

    private func stopPageChangeWait() {
        pageChangeWaitTask?.cancel()
        pageChangeWaitTask = nil
        pageChangeWaitDeadline = nil
    }
}

// MARK: - Recording State Enum

/// Represents the different states of the recording process
/// This helps us manage the UI and logic flow during recording
enum RecordingState: Equatable {
    case idle  // Not recording
    case recording  // Currently recording audio
    case processing  // Processing the recorded audio
    case transcribing  // Converting audio to text
    case postProcessing  // AI post-processing the transcribed text
    case complete(String)  // Transcription complete with result
    case error(String)  // An error occurred
    
    /// Human-readable description of the current state
    var description: String {
        switch self {
        case .idle:
            return "recording.state.ready".localized
        case .recording:
            return "recording.state.recording".localized
        case .processing:
            return "recording.state.processing".localized
        case .transcribing:
            return "recording.state.transcribing".localized
        case .postProcessing:
            return "recording.state.postprocessing".localized
        case .complete(let text):
            return "recording.state.complete".localized(arguments: text)
        case .error(let message):
            return "recording.state.error".localized(arguments: message)
        }
    }
    
}

// MARK: - Mode Preparation Keys

// Issue #318. Model preparation used to be keyed on `selectedModeId`, which is
// an *identity*, not a *value*. Onboarding's source commit
// (`LiveOnboardingSourceCommitter.apply`) reconfigures the existing Default Mode
// **in place** and re-selects the same UUID, so an id-keyed `removeDuplicates()`
// swallowed the emission and the model never re-prepared. The two keys below
// replace that id with the Mode content each half of preparation reads.
//
// They are TWO keys, not one, because the two halves have disjoint inputs:
//
//   - `TranscriptionModelManager.prepareModel` reads the Mode's `model` and
//     `extractLanguage(from:)`. It cancels in-flight transcription work and
//     drives `modelReadyState` (the status bar's left indicator).
//   - `TranscriptionModelManager.prepareLocalRuntime` reads
//     `postProcessingMode`, `postProcessingProvider` and `languageModel`. It
//     starts or stops llama-server and drives the local-runtime indicator.
//
// Fusing them into one key would make every post-processing edit tear down and
// reload the ASR model — a visible "(Loading…)" flicker in the Modes editor,
// and a wholly wasted reload. Neither key includes `name`, `sortOrder`,
// `enableScreenOCR`, `cloudProvider` or the accuracy tier: a rename must not
// tear down a resident model, and the cloud branch of `prepareModel` reports
// `.ready(name: "Cloud")` regardless of which cloud provider or tier is
// selected.
//
// Keying on content is also what makes `ModePreparationGate` below necessary.
// Under the old id key an in-place edit of the ALREADY-SELECTED Mode could not
// reach preparation at all, so neither prepare function ever ran against a Mode
// the user was, at that moment, dictating with. Now both can — see the gate.

/// What `prepareModel` reads off the selected Mode.
struct ASRPreparationKey: Equatable, Sendable {
    /// Kept in the key so switching between two Modes that happen to share a
    /// transcription signature still re-prepares.
    let modeId: String
    let model: String
    /// Normalized by `ModeSnapshot.effectiveLanguage(_:)` — the same function
    /// `extractLanguage(from:)` calls before handing the language to a provider
    /// — so this key changes when, and only when, the value that actually
    /// reaches a provider changes. Calling the shared function rather than
    /// restating the rule is the point: a key that normalizes differently from
    /// the code it is a key FOR silently stops re-preparing (#318).
    ///
    /// It is a preparation input because
    /// `preloadExclusively(_:language:preferEnglishOptimized:)` swaps to a
    /// different weights file for English-only models.
    let language: String?

    init?(_ snapshot: ModeSnapshot?) {
        guard let snapshot else { return nil }
        self.modeId = snapshot.id.uuidString
        self.model = snapshot.model
        self.language = ModeSnapshot.effectiveLanguage(snapshot.language)
    }
}

/// What `prepareLocalRuntime` reads off the selected Mode.
///
/// `postProcessingProvider` is read from `rawPostProcessingProvider` rather than
/// the defaulted `postProcessingProvider`, so "unset" and "explicitly set to the
/// default" stay distinguishable.
struct LocalRuntimePreparationKey: Equatable, Sendable {
    /// Kept in the key so switching between two Modes that happen to share a
    /// post-processing signature still re-prepares.
    let modeId: String
    let postProcessingMode: Int16
    let postProcessingProvider: String?
    let languageModel: String?

    init?(_ snapshot: ModeSnapshot?) {
        guard let snapshot else { return nil }
        self.modeId = snapshot.id.uuidString
        self.postProcessingMode = snapshot.postProcessingMode
        self.postProcessingProvider = snapshot.rawPostProcessingProvider
        self.languageModel = snapshot.languageModel
    }
}

// MARK: - Mode Preparation Gate

/// Whether a model-preparation pass may run against a given pipeline state.
///
/// Both halves of preparation tear down a resource an in-flight dictation may
/// still be using:
///
///   - `prepareModel` calls `cancelTranscription()` unconditionally
///     (`TranscriptionModelManager.swift`), which cancels
///     `TranscriptionPipeline.runningTasks` — and each task spans
///     transcription AND post-processing, so cancelling it during
///     `.postProcessing` loses the AI cleanup and, on the rethrowing branch,
///     the transcript with it.
///   - `prepareLocalRuntime` takes no state at all and falls through to
///     `llamaServerController.stop(...)` — a `SIGTERM` at
///     `LlamaServerController.swift` — or to an `ensureRunning` that restarts
///     the server when the model URL moved. Either kills the chat-completion
///     request a local post-processing pass is waiting on, and the user gets
///     un-post-processed text via `.localRuntimeUnavailable`.
///
/// So the answer is stated here, once, for both halves, rather than borrowed
/// from `TranscriptionPipeline.state_isReadyForTranscription()`: that function
/// answers "may a NEW transcription start", which happens to have the same
/// truth table today, and `prepareModel`'s own `if case .transcribing` bail-out
/// answers a THIRD question and gets it wrong — it does not cover
/// `.postProcessing`. Widening that bail-out was rejected: it is shared by four
/// other callers, and it would still leave `prepareLocalRuntime`, which has no
/// bail-out to widen, unprotected.
///
/// The `switch` is exhaustive on purpose. A new `TranscriptionState` case must
/// not compile until someone decides which side of this gate it falls on.
enum ModePreparationGate {

    /// - Parameter state: the transcription pipeline's current state, or `nil`
    ///   when no pipeline is wired yet. `nil` allows preparation: at launch the
    ///   sinks fire before `bootstrapAppServices()` wires the pipeline, where
    ///   preparation is a no-op on the optional anyway, and nothing would ever
    ///   replay a request deferred against a pipeline that does not exist.
    static func allowsPreparation(during state: TranscriptionState?) -> Bool {
        guard let state else { return true }
        switch state {
        case .idle, .error:
            return true
        case .transcribing, .postProcessing:
            return false
        }
    }
}

// MARK: - Main App State Class

/// ObservableObject allows SwiftUI to watch for changes
/// @MainActor ensures all UI updates happen on the main thread
@MainActor
class AppState: ObservableObject {

    // MARK: - Logger

    /// Structured logger for AppState operations
    /// Uses subsystem identifier and category for filtering logs in Console.app
    private let logger = Logger(subsystem: "com.hyperwhisper.app", category: "AppState")

    // MARK: - Published Properties
    // @Published creates a publisher that emits when the value changes
    // SwiftUI automatically re-renders views that depend on these values
    
    /// Currently selected navigation item in the sidebar: the page the user or
    /// the app ASKED FOR. The window shows `displayedNavigationItem`, which
    /// follows this at once unless a sheet is up (issue #1672).
    @Published var selectedNavigationItem: NavigationItem = .home {
        willSet {
            MainActorHangTrace.shared.recordUIUpdateRequest(
                property: .selectedNavigationItem,
                state: newValue.mainActorUIState
            )
        }
        didSet { routePageChange(to: selectedNavigationItem) }
    }

    /// The page `MainAppView` shows. It lags `selectedNavigationItem` only
    /// while the shown page still presents a sheet: removing a page in the
    /// same update as its open sheet crashes AppKit (issue #1672). See
    /// `PageChangeGate`.
    @Published private(set) var displayedNavigationItem: NavigationItem = .home

    /// Counts the page changes that waited for a page's sheet. Each one also
    /// sends `PagePresentations.closeRequests`, which every page that presents
    /// a sheet or alert closes it on (`closesPresentationsOnPageChange`).
    private(set) var pageSheetDismissalRequest: Int = 0

    /// Holds a page change while a sheet closes (issue #1672). Only
    /// `routePageChange(to:)` and `recheckPendingPageChange(now:)` change it.
    private(set) var pageChangeGate = PageChangeGate(displayed: .home)

    /// The run-loop poll that shows a held page once the sheet has gone.
    private var pageChangeWaitTask: Task<Void, Never>?

    /// When the held page stops waiting for the sheet.
    private var pageChangeWaitDeadline: Date?

    /// Tests set this to stand in for the main window's sheet. nil in the app.
    var pageSheetPresenceOverride: (() -> Bool)?

    /// Current state of the recording process
    @Published var recordingState: RecordingState = .idle {
        willSet {
            MainActorHangTrace.shared.recordUIUpdateRequest(
                property: .recordingState,
                state: newValue.mainActorUIState
            )
        }
    }
    
    /// Whether the app is currently recording
    /// This is computed from recordingState for convenience
    var isRecording: Bool {
        if case .recording = recordingState {
            return true
        }
        return false
    }
    
    /// Whether to show the mini recording window
    @Published var showMiniWindow: Bool = false
    
    /// Whether to show the recording dialog
    @Published var showRecordingDialog: Bool = false {
        willSet {
            MainActorHangTrace.shared.recordUIUpdateRequest(
                property: .showRecordingDialog,
                state: newValue ? .booleanTrue : .booleanFalse
            )
        }
    }

    /// Whether to show the cancel recording confirmation dialog
    @Published var showCancelConfirmation: Bool = false {
        willSet {
            MainActorHangTrace.shared.recordUIUpdateRequest(
                property: .showCancelConfirmation,
                state: newValue ? .booleanTrue : .booleanFalse
            )
        }
    }
    
    /// Whether to show the onboarding flow.
    ///
    /// Mirrored into `TextDeliveryGate` so every transcript-delivery sink
    /// suppresses pasting/typing into other apps for the whole sheet lifetime —
    /// onboarding shows transcripts inline only.
    @Published var showOnboarding: Bool = false {
        willSet {
            MainActorHangTrace.shared.recordUIUpdateRequest(
                property: .showOnboarding,
                state: newValue ? .booleanTrue : .booleanFalse
            )
        }
        didSet { TextDeliveryGate.setSuppressed(showOnboarding) }
    }
    
    /// Track onboarding completion state
    @Published var hasCompletedOnboarding: Bool = UserDefaults.standard.bool(forKey: "hasCompletedOnboarding")
    
    /// Currently selected mode ID (Core Data UUID string)
    ///
    /// Seeded here with the well-known Default Mode id and **no matching
    /// snapshot** — `selectedModeSnapshot` below starts `nil` on purpose. The
    /// seed still reaches model preparation, just indirectly (#318): `@Published`
    /// replays its current value to a new subscriber, so the `$selectedModeId`
    /// sink in `setupSubscriptions()` fires on the seeded id at construction and
    /// back-fills `selectedModeSnapshot`, which is what the preparation triggers
    /// are keyed on. That back-fill is therefore load-bearing — see the sink
    /// comments below before removing it.
    @Published var selectedModeId: String = "00000000-0000-0000-0000-000000000001"
    
    /// Currently selected mode name (for display)
    ///
    /// The pre-load placeholder for `selectedModeId` above, which is the seeded
    /// mode's id — so it has to read as the seeded mode's name. `"Hyper"` is
    /// literal here on purpose: this is a `@Published` initial value on a
    /// `@MainActor` type, and calling into the shared core to build it would run
    /// the FFI during `AppState`'s stored-property initialisation. It is
    /// overwritten by the real name on the first `selectMode`.
    @Published var selectedModeName: String = "Hyper"

    /// Thread-safe snapshot of the selected Mode's properties.
    /// Fed by a background fetch on selectedModeId change or a filtered
    /// NSManagedObjectContextDidSave notification that affects this Mode.
    /// Views consume this instead of calling fetchMode on the main thread.
    /// Fixes Sentry HYPERWHISPER-KP (DB on Main Thread during Recording Start).
    @Published var selectedModeSnapshot: ModeSnapshot?

    // A shortcut can beat the first draw or the windowless launch fallback.
    // Consume this once so it never records or cycles from the seeded mode.
    var pendingLaunchModeRestoration: (@MainActor () -> Void)?

    func restoreLaunchModeIfNeeded() {
        guard let restore = pendingLaunchModeRestoration else { return }
        pendingLaunchModeRestoration = nil
        restore()
    }

    /// The publisher the ASR-preparation sink is keyed on (#318).
    ///
    /// Stored so there is exactly one *definition* of this chain, named once and
    /// subscribed to by name. It is deliberately NOT shared: there is no
    /// `.share()`/`.multicast()`, so every subscriber gets its own `Map` and its
    /// own `RemoveDuplicates` state, and the test that observes it neither sees
    /// nor perturbs production's dedup. That is the property we want — `share()`
    /// would drop the `@Published` current-value replay a late subscriber
    /// depends on. What storedness buys is therefore an identity a test can name,
    /// not a shared subscription; the source-text test is what pins that
    /// `setupSubscriptions()` really subscribes to this property.
    ///
    /// `private(set)` shuts the setter while leaving the getter internal, which
    /// is all `@testable import` needs. `lazy` because the chain reads
    /// `$selectedModeSnapshot` off `self`.
    private(set) lazy var asrPreparationTrigger: AnyPublisher<ASRPreparationKey?, Never> =
        $selectedModeSnapshot
            .map { ASRPreparationKey($0) }
            .removeDuplicates()
            .eraseToAnyPublisher()

    /// The publisher the local-runtime-preparation sink is keyed on (#318).
    /// Separate from `asrPreparationTrigger` on purpose — see the key types for
    /// why the two halves of preparation must not share one trigger. Same
    /// storedness and sharing notes apply.
    private(set) lazy var localRuntimePreparationTrigger: AnyPublisher<LocalRuntimePreparationKey?, Never> =
        $selectedModeSnapshot
            .map { LocalRuntimePreparationKey($0) }
            .removeDuplicates()
            .eraseToAnyPublisher()

    private let isOnline: () -> Bool

    /// Cached list of all modes sorted by sortOrder as value snapshots. Seeded
    /// synchronously once at launch, then refreshed off-main on Mode saves.
    /// Recording UI reads this instead of Mode managed objects so SwiftUI
    /// re-evaluation cannot fault-fill Core Data on the main thread.
    @Published private(set) var cachedSortedModeSnapshots: [ModeSnapshot] = []

    /// Mode pinned to the current recording/transcription session.
    /// This prevents stop/retry flows from drifting when the user changes
    /// the selected mode while a session is already in flight.
    @Published var activeSessionModeId: String?
    @Published var activeSessionModeName: String?
    
    /// Search query for history view
    @Published var historySearchQuery: String = ""

    /// Whether the settings window is open
    @Published var showSettings: Bool = false

    /// Tracks whether the toggle recording shortcut keys are currently held down
    @Published var isToggleRecordingShortcutHeld: Bool = false
    
    /// Audio level for visual feedback (0.0 to 1.0)
    @Published var currentAudioLevel: Float = 0.0
    
    /// Last transcribed text
    @Published var lastTranscription: String = "" {
        didSet {
            lastTranscriptionIsError = false
            lastTranscriptionHasModelToast = false
        }
    }

    /// Whether `lastTranscription` is a failure message. The user's own words
    /// can start with "Error:" too, so the text cannot tell (#3016). Every new
    /// text resets it: a failure sets the text first, then this.
    var lastTranscriptionIsError = false
    var lastTranscriptionHasModelToast = false

    /// Whether auto-paste did not occur and the dialog should offer manual copy.
    @Published var transcriptionPasteFailed: Bool = false

    /// A failed paste can reopen the dialog after it missed the loading state.
    var transcriptForManualCopy: String? {
        guard recordingState == .idle, transcriptionPasteFailed, !lastTranscriptionIsError,
              !lastTranscription.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else { return nil }
        return lastTranscription
    }

    /// Whether AI post‑processing is currently streaming
    @Published var isStreaming: Bool = false

    /// Dedicated high-frequency object for the post-processing preview text. Kept off
    /// `AppState`'s own `@Published` storage so rapid streaming deltas don't
    /// invalidate every view observing `AppState` — see `StreamingLiveText` for the
    /// full rationale (HYPERWHISPER-F7).
    let liveStreamingText = StreamingLiveText()

    /// Partial text produced by streaming post‑processing.
    /// Computed passthrough to `liveStreamingText` for backward compatibility — reads
    /// and writes still work everywhere, but this no longer republishes through
    /// `AppState.objectWillChange`. Views needing reactive updates as streaming text
    /// changes should observe `liveStreamingText` directly via `@EnvironmentObject`.
    var streamingText: String {
        get { liveStreamingText.text }
        set { liveStreamingText.text = newValue }
    }

    /// Error message to display (nil if no error)
    @Published var errorMessage: String?
    
    /// Whether to show the error alert
    @Published var showErrorAlert: Bool = false

    /// The most recent failed transcript (for error alert retry button)
    /// This allows the RecordingDialog to reference the failed transcript when showing error alerts
    /// and provide a retry button that navigates to History and retries the transcription
    @Published var lastFailedTranscript: Transcript?

    /// Pending audio file path to retry transcription if the initial attempt fails before processing
    @Published var pendingRetryAudioPath: String? {
        didSet {
            // A different pending file (or none) is a different question:
            // never carry a mode picker over to it (#1617), nor the History
            // row of the file before it (#1636).
            if pendingRetryAudioPath != oldValue {
                deferredHistoryPath = nil
                pendingRetryDeleted = false
                pendingRetryNeedsModePick = false
                pendingRetryFailedRowWrite = nil
                pendingRetryRecordingID = nil
            }
        }
    }

    /// The write of the History row ("Audio file could not be read") saved
    /// for the file in `pendingRetryAudioPath`; its value is the row's id, or
    /// `nil` when the write failed. A successful pending-file Retry awaits it
    /// and completes THAT row in place, so the transcript is not lost and no
    /// second row appears (#1636). Kept as the write itself, not its id, so a
    /// Retry that finishes before the write lands still waits for it rather
    /// than saving a row of its own beside the failed one. Set in the same
    /// main-actor turn as `pendingRetryAudioPath`; dropped whenever the
    /// pending file changes or is cleared (see its `didSet`).
    /// Not `@Published`: no view reads it.
    var pendingRetryFailedRowWrite: Task<NSManagedObjectID?, Never>?

    /// The pending file's recording id (`RecordingID`), for a retry whose
    /// History row could not be saved.
    var pendingRetryRecordingID: String?

    /// Set when a pending-file retry found that the mode which made the
    /// recording was deleted (#1617). No request was sent; the recording dialog
    /// shows a mode picker, and the retry runs again only with the user's pick.
    /// The pending file is kept either way.
    @Published var pendingRetryNeedsModePick = false

    /// Pill Retries that have not ended. `recordingState` says so only once the
    /// mode is looked up. A count, because a second click supersedes the first.
    var pendingRetriesRunning = 0 {
        didSet {
            guard pendingRetriesRunning == 0, let path = deferredHistoryPath else { return }
            deferredHistoryPath = nil
            clearPendingRetry(handledInHistory: [path])
        }
    }

    private var deferredHistoryPath: String?
    private(set) var pendingRetryDeleted = false

    /// History retried or deleted the rows of these audio files (#1923). When
    /// one is the pending file, the "Ready to retry" pill has nothing left to
    /// offer: clear it and close the dialog.
    ///
    /// A pill Retry owns the file from its click. Remember a History action
    /// during lookup, and suppress delivery and saving if the row is deleted
    /// while the provider is still working.
    func clearPendingRetry(handledInHistory audioPaths: [String], deleted: Bool = false) {
        guard let path = pendingRetryAudioPath, audioPaths.contains(path) else { return }
        if pendingRetriesRunning > 0, deleted || recordingState == .idle {
            deferredHistoryPath = path
            if deleted { pendingRetryDeleted = true }
            return
        }
        guard recordingState == .idle else { return }
        pendingRetryAudioPath = nil
        showRecordingDialog = false
    }

    /// Bumped by every flow that takes over `recordingState` and the recording
    /// dialog: a dictation start or stop, a pending-file retry, a file
    /// transcription. A pending-file retry that finds it moved on since it began
    /// writes no shared state when it ends (#1276). Not `@Published`: no view
    /// reads it.
    private(set) var transcriptionSessionGeneration: UInt64 = 0

    /// Marks the start of a flow that takes over `recordingState` and the
    /// recording dialog, and returns that flow's generation.
    @discardableResult
    func beginTranscriptionSession() -> UInt64 {
        restoreLaunchModeIfNeeded()
        transcriptionSessionGeneration &+= 1
        return transcriptionSessionGeneration
    }

    /// Whether to show the API key setup alert
    @Published var showAPIKeyAlert: Bool = false
    
    /// Missing API keys that need to be configured
    @Published var missingAPIKeys: [MissingAPIKey] = []
    
    /// Whether only post-processing keys are missing (non-blocking)
    @Published var postProcessingKeyMissing: Bool = false
    
    /// Whether to show the local mode suggestion in API key alert (for new installs)
    @Published var showLocalModeSuggestion: Bool = false

    /// One-shot model lookup from a transcription error, including a deferred editor jump.
    @Published var modelLibraryFocus: String?

    /// One-shot request consumed by ModelLibraryView to present the API keys manager.
    @Published var shouldOpenModelLibraryAPIKeys: Bool = false


    /// Currently selected section in the Settings view
    @Published var selectedSettingsSection: String = "general"
    
    // MARK: - Private Properties
    
    /// Cancellables for Combine subscriptions
    /// These need to be stored to keep the subscriptions alive
    private var cancellables = Set<AnyCancellable>()

    /// The ASR-preparation key that has been requested but not run yet (#318).
    ///
    /// Non-nil means one of two things: the two triggers fired in the same main-
    /// actor turn and the run has not started yet, or `ModePreparationGate`
    /// deferred the work because a dictation was in flight. Either way it is a
    /// promise: `runPendingModePreparation()` clears it only by running it, and
    /// `requeueModePreparation(asr:localRuntime:)` puts it back if it could not.
    /// Dropping it instead would leave the status bar advertising a source the
    /// selected Mode no longer uses — which is #318 itself.
    private var pendingASRPreparationKey: ASRPreparationKey?

    /// The local-runtime-preparation key that has been requested but not run
    /// yet (#318). Same contract as `pendingASRPreparationKey` above.
    private var pendingLocalRuntimePreparationKey: LocalRuntimePreparationKey?

    /// Prevents SwiftUI body reads from queueing duplicate mode-cache refreshes
    /// while the initial background fetch is still in flight.
    private var isRefreshingModeCache = false

    /// Records a missed refresh request while a background refresh is running.
    private var needsModeCacheRefresh = false
    
    // MARK: - Initialization
    
    init(
        initialModes: [ModeSnapshot]? = nil,
        isOnline: @escaping () -> Bool = { NetworkStatus.shared.isOnline }
    ) {
        self.isOnline = isOnline

        // Set up any initial subscriptions or observers
        setupSubscriptions()

        // Warm the sorted-mode snapshot cache synchronously, once, at launch.
        // This runs on the uncontended main thread during init — never inside
        // the "Recording Start" transaction. Subsequent mode edits refresh the
        // cache off-main via the save subscription above.
        cachedSortedModeSnapshots = initialModes ?? PersistenceController.shared.fetchAllModes().map(ModeSnapshot.init)
        
        // Load saved state from UserDefaults if needed
        loadSavedState()
    }
    
    // MARK: - Public Methods
    
    /// Navigate to a specific section
    /// - Parameter item: The navigation item to select
    /// - Parameter trigger: who asked. Defaults to `.automatic`: a call that is
    ///   not a click on the page itself must not close an open mode editor
    ///   (issue #1525).
    /// - Returns: false when an open mode editor kept the page where it is.
    @discardableResult
    func navigate(to item: NavigationItem, trigger: NavigationTrigger = .automatic) -> Bool {
        guard modeEditorAllowsPageChange(to: item, trigger: trigger) else { return false }

        // Add animation for smooth transition
        withAnimation(.easeInOut(duration: 0.2)) {
            selectedNavigationItem = item
        }

        // Log navigation for analytics (optional)
        logNavigation(to: item)
        return true
    }

    /// Navigate to a specific configuration section
    /// - Parameters:
    ///   - section: The configuration section to select (e.g., "apikeys", "general", "shortcuts")
    func navigateToSettings(section: String) {
        // First navigate to the settings view
        guard navigate(to: .settings) else { return }

        // Then set the selected section
        withAnimation(.easeInOut(duration: 0.2)) {
            selectedSettingsSection = section
        }
    }

    /// Navigate to Model Library and open the centralized API keys manager.
    func navigateToModelLibraryAPIKeys(trigger: NavigationTrigger = .automatic) {
        // Checked first, so a kept page does not leave the flag set for the
        // next Model Library visit.
        guard modeEditorAllowsPageChange(to: .modelLibrary, trigger: trigger) else { return }
        shouldOpenModelLibraryAPIKeys = true
        navigate(to: .modelLibrary, trigger: trigger)
    }
    
    /// Show an error message to the user
    ///
    /// **What This Does:**
    /// - Shows a compact, auto-dismissing error pill above the recording dialog (if open)
    /// - Or positions it at the default location if no recording dialog is visible
    /// - Auto-dismisses after 8 second countdown
    ///
    /// **Note:**
    /// This now uses the inline error toast instead of the large modal ErrorToastManager.
    /// The inline toast is less intrusive and doesn't require user interaction to dismiss.
    ///
    /// - Parameter message: The error message to display
    func showError(_ message: String) {
        // Ensure UI mutations happen on the main thread
        if !Thread.isMainThread {
            DispatchQueue.main.async { [weak self] in
                self?.showError(message)
            }
            return
        }

        errorMessage = message

        // Determine if we should show settings button based on message content.
        // Show for errors the user can fix in settings (API keys, auth, credits,
        // billing).
        //
        // Five hand-written predicates once missed most of these — "exceeded
        // your current quota" is not "quota exceeded" — which left the app
        // deciding a fault was the user's to fix and then hiding where to fix it.
        let settingsActionableMarkers = [
            "api key",
            "api_key",
            "unauthorized",
            "authentication failed",
            "authentication_error",
            "forbidden",
            "permission denied",
            "permission_denied",
            "credit balance exhausted",
            "no credits remaining",
            "insufficient credits",
            "insufficient quota",
            "insufficient_quota",
            "quota exceeded",
            "exceeded your current quota",
            "billing",
            "payment required",
            "account is not active",
            // `TranscriptionError.cloudAccountRequired` — the client-side
            // HyperWhisper Cloud entitlement refusal (HYPERWHISPER-T2). Its
            // message says "requires an account key", which matched none of the
            // markers above, so the new error arrived with NO settings button at
            // all where the `.unauthorized` it replaced had one.
            //
            // Scope of that fix, stated plainly: the button comes back in
            // English only. Every entry in this list is an English literal, but
            // `message` reaches us already localized, so in the other 39 locales
            // nothing here matches at all — the German string reads "erfordert
            // einen Kontoschlüssel" and still gets no button. A typed,
            // locale-independent answer already exists and is simply bypassed on
            // this path: `TranscriptionError.showSettingsButton`, reached via
            // `showInlineError(_ error: TranscriptionError)` →
            // `InlineErrorToastManager.show(error:)`. Both call sites that raise
            // this error throw the typed value away and hand over only
            // `error.localizedDescription` (`RecordingTranscriptionFlow+ErrorHandling`
            // and the dialog's own matcher), leaving the message as the only
            // evidence available to decide on. So this is parity with the
            // `.unauthorized` case it replaces — the same English-only behaviour,
            // not a regression introduced here — and routing those call sites
            // through the typed overload, not lengthening this list, is the
            // actual fix. Deliberately not attempted in this change.
            //
            "account key"
        ]
        let showSettings = settingsActionableMarkers.contains { message.localizedCaseInsensitiveContains($0) }

        // Show the inline error toast (compact, auto-dismissing)
        // KEEP recording dialog open if it's visible - the toast appears ABOVE it
        InlineErrorToastManager.shared.show(
            message: message,
            showSettingsButton: showSettings,
            appState: self
        )

        // Do not show the main alert (avoid duplicates)
        showErrorAlert = false
    }

    /// Show a warning message to the user without interrupting the current flow
    ///
    /// **What This Does:**
    /// - Shows a compact, auto-dismissing warning pill above the recording dialog
    /// - Does NOT close the recording dialog
    /// - Auto-dismisses after 8 second countdown
    ///
    /// **Use For:**
    /// - Non-blocking warnings (e.g., compression failed but transcription continues)
    /// - User is informed but the operation proceeds
    ///
    /// - Parameter message: The warning message to display
    func showWarning(_ message: String) {
        // Ensure UI mutations happen on the main thread
        if !Thread.isMainThread {
            DispatchQueue.main.async { [weak self] in
                self?.showWarning(message)
            }
            return
        }

        // Show the inline toast WITHOUT closing the recording dialog
        // This allows transcription to continue while the user sees the warning
        InlineErrorToastManager.shared.show(
            message: message,
            showSettingsButton: false,
            appState: self
        )
    }

    /// Show an inline error toast above the recording dialog
    ///
    /// **What This Does:**
    /// - Shows a compact, auto-dismissing error pill above the recording dialog
    /// - Recording dialog stays open (does NOT close)
    /// - Toast auto-dismisses after 5 second countdown
    /// - Optional "Open Settings" button for actionable errors
    ///
    /// **Use For:**
    /// - Transcription errors that occur during recording/transcription flow
    /// - Errors like "No speech detected", "API key missing", etc.
    ///
    /// **Difference from showError:**
    /// - `showError` shows a large modal toast and closes the recording dialog
    /// - `showInlineError` shows a compact pill above the recording dialog which stays open
    ///
    /// - Parameter error: The TranscriptionError to display
    func showInlineError(_ error: TranscriptionError, modelID: String? = nil) {
        // Ensure UI mutations happen on the main thread
        if !Thread.isMainThread {
            DispatchQueue.main.async { [weak self] in
                self?.showInlineError(error, modelID: modelID)
            }
            return
        }

        // KEEP recording dialog open - do NOT set showRecordingDialog = false
        // The inline toast appears ABOVE the dialog

        // Show the compact inline toast using the error's own properties
        InlineErrorToastManager.shared.show(error: error, modelID: modelID, appState: self)

        // Store the error message for reference
        errorMessage = error.localizedDescription

        // Do not show the main alert (avoid duplicates)
        showErrorAlert = false
    }

    /// Show an inline error toast with a custom message and settings button flag
    ///
    /// **Use For:**
    /// - Generic error messages that don't map to a TranscriptionError case
    /// - Custom error scenarios
    ///
    /// - Parameters:
    ///   - message: The error message to display
    ///   - showSettingsButton: Whether to show the "Open Settings" button
    func showInlineError(message: String, showSettingsButton: Bool) {
        // Ensure UI mutations happen on the main thread
        if !Thread.isMainThread {
            DispatchQueue.main.async { [weak self] in
                self?.showInlineError(message: message, showSettingsButton: showSettingsButton)
            }
            return
        }

        // KEEP recording dialog open - do NOT set showRecordingDialog = false
        // The inline toast appears ABOVE the dialog

        // Show the compact inline toast
        InlineErrorToastManager.shared.show(
            message: message,
            showSettingsButton: showSettingsButton,
            appState: self
        )

        // Store the error message for reference
        errorMessage = message

        // Do not show the main alert (avoid duplicates)
        showErrorAlert = false
    }

    /// Ensures the main window is visible and in front (even if minimized or hidden).
    func bringMainWindowToFront() {
        let windows = NSApplication.shared.windows

        // Try to find our main window by identifier or content type
        let mainWindow = windows.first(where: { window in
            if window.identifier == .hyperwhisperMainWindow {
                return true
            }
            if let hosting = window.contentViewController as? NSHostingController<MainAppView> {
                return hosting.rootView is MainAppView
            }
            return false
        }) ?? windows.first

        guard let window = mainWindow else { return }

        if window.isMiniaturized {
            window.deminiaturize(nil)
        }

        window.makeKeyAndOrderFront(nil)
        window.orderFrontRegardless()
    }

    /// Expose a helper for the toast action to take the user to Settings.
    func openSettingsFromErrorToast() {
        requestNavigation(to: .settings, trigger: .automatic)
        bringMainWindowToFront()
    }

    // MARK: - Mode editor page guard (issue #1525)
    //
    // The Edit and Create Mode sheets belong to `ModesView`, and
    // `MainAppView.contentView` switches on `selectedNavigationItem`. So any
    // page change drops the sheet and the unsaved edit with it. The open
    // editor registers here, and page changes from outside the Modes page go
    // through `requestNavigation(to:trigger:)` (or `navigate(to:)`), which
    // applies `modeEditorNavigationDecision`.

    /// Token of the open mode editor sheet (Edit or Create); nil when none is
    /// open. A token, not a Bool, so a closing editor's late `onDisappear`
    /// cannot clear the registration of an editor opened after it.
    private(set) var openModeEditorSession: UUID?

    /// Whether the open editor holds values that differ from what it opened with.
    private(set) var modeEditorHasUnsavedChanges = false

    /// A user-chosen page held back by the open editor's "Discard unsaved
    /// changes?" prompt. The editor presents the prompt while this is set.
    @Published private(set) var pendingModeEditorNavigation: NavigationItem?

    var isModeEditorOpen: Bool { openModeEditorSession != nil }

    func modeEditorDidOpen(session: UUID) {
        openModeEditorSession = session
        modeEditorHasUnsavedChanges = false
        pendingModeEditorNavigation = nil
    }

    func modeEditorDidClose(session: UUID) {
        guard openModeEditorSession == session else { return }
        if pendingModeEditorNavigation == .modelLibrary { modelLibraryFocus = nil }
        openModeEditorSession = nil
        modeEditorHasUnsavedChanges = false
        pendingModeEditorNavigation = nil
    }

    func modeEditor(session: UUID, hasUnsavedChanges: Bool) {
        guard openModeEditorSession == session else { return }
        modeEditorHasUnsavedChanges = hasUnsavedChanges
    }

    /// The rule Ray set for issue #1525. Pure, so tests call it directly.
    nonisolated static func modeEditorNavigationDecision(
        editorOpen: Bool,
        hasUnsavedChanges: Bool,
        trigger: NavigationTrigger
    ) -> ModeEditorNavigationDecision {
        guard editorOpen else { return .navigate }
        switch trigger {
        case .automatic:
            // The user did not ask to leave: keep the sheet and the page.
            return .keepEditor
        case .userChosen:
            // Honour the click, but never drop an edit without asking. A clean
            // editor closes as it always has.
            return hasUnsavedChanges ? .askToDiscard : .navigate
        case .fromModeEditor:
            // The editor's own link, which has already dismissed the sheet.
            return .navigate
        }
    }

    /// True when the page may change to `item` now. When it may not, this
    /// either leaves everything as it is (automatic) or stages the page for the
    /// editor's discard prompt (user-chosen, unsaved changes).
    func modeEditorAllowsPageChange(to item: NavigationItem, trigger: NavigationTrigger) -> Bool {
        // Staying on the current page does not rebuild ModesView.
        if item == selectedNavigationItem { return true }
        switch Self.modeEditorNavigationDecision(
            editorOpen: isModeEditorOpen,
            hasUnsavedChanges: modeEditorHasUnsavedChanges,
            trigger: trigger
        ) {
        case .navigate:
            return true
        case .keepEditor:
            logger.info("Page change to \(item.rawValue, privacy: .public) skipped: a mode editor is open")
            return false
        case .askToDiscard:
            pendingModeEditorNavigation = item
            return false
        }
    }

    /// Change the page unless an open mode editor holds it (issue #1525).
    /// - Returns: true when the page changed (or was already `item`).
    @discardableResult
    func requestNavigation(to item: NavigationItem, trigger: NavigationTrigger) -> Bool {
        guard modeEditorAllowsPageChange(to: item, trigger: trigger) else { return false }
        selectedNavigationItem = item
        return true
    }

    /// "Discard" in the editor's prompt: go to the page that was held back.
    /// The page change removes ModesView, which closes the sheet.
    func discardModeEditorAndNavigate() {
        guard let item = pendingModeEditorNavigation else { return }
        pendingModeEditorNavigation = nil
        selectedNavigationItem = item
    }

    /// "Keep Editing" in the editor's prompt: forget the held-back page.
    func keepEditingModeEditor() {
        modelLibraryFocus = nil
        pendingModeEditorNavigation = nil
    }
    
    // MARK: - API Key Alert Properties
    
    /// Dynamic title for the API key alert based on number of missing keys
    var apiKeyAlertTitle: String {
        if missingAPIKeys.isEmpty {
            return "api.key.required".localized
        } else if missingAPIKeys.count == 1 {
            // Special case for offline
            if case .offline = missingAPIKeys[0].context {
                return "api.key.internet.required".localized
            }
            return "api.key.required".localized
        } else {
            return "api.keys.required".localized
        }
    }
    
    /// Dynamic message for the API key alert listing all missing keys
    var apiKeyAlertMessage: String {
        guard !missingAPIKeys.isEmpty else {
            return "alerts.api.configure.generic".localized
        }

        // Special case for offline
        if missingAPIKeys.count == 1, case .offline = missingAPIKeys[0].context {
            return "alerts.api.internet.offline".localized
        }

        // Build message with provider names and contexts
        var message = missingAPIKeys.count > 1 ? "alerts.api.configure.header.multiple".localized : "alerts.api.configure.header.single".localized
        message += "\n\n"
        
        // Check for deduplication - if same provider is used for both transcription and post-processing
        var processedProviders = Set<String>()
        var dedupedKeys: [String] = []
        
        for key in missingAPIKeys {
            let providerName = key.providerName
            
            // Check if we've already processed this provider
            if !processedProviders.contains(providerName) {
                processedProviders.insert(providerName)
                
                // Check if this provider is used for both transcription and post-processing
                let isUsedForBoth = missingAPIKeys.contains { otherKey in
                    otherKey.providerName == providerName && otherKey.context != key.context
                }
                
                let bulletLabel = isUsedForBoth ? providerName : key.displayName
                dedupedKeys.append("alerts.api.configure.bullet".localized(arguments: bulletLabel))
            }
        }

        message += dedupedKeys.joined(separator: "\n")
        message += "\n\n"
        message += "alerts.api.configure.footer".localized

        return message
    }
    
    /// Switch to the local default mode (for new installs)
    /// This is called when user chooses "Use Local Mode" from the API key alert
    func switchToLocalDefault() {
        // Find the local default mode by its well-known UUID
        if let localDefault = PersistenceController.shared.fetchMode(withId: "00000000-0000-0000-0000-000000000002") {
            // Use centralized mode selection method
            selectMode(localDefault, persist: true)
            
            // Dismiss the API key alert
            showAPIKeyAlert = false
            
            AppLogger.ui.info("Switched to local default mode")
        } else {
            AppLogger.ui.warning("Local default mode not found")
        }
    }
    
    /// Reset the app to initial state
    func reset() {
        recordingState = .idle
        currentAudioLevel = 0.0
        lastTranscription = ""
        errorMessage = nil
        showErrorAlert = false
        showMiniWindow = false
    }
    
    // Mode selection handled through selectedModeId and selectedModeName properties
    
    // Reference to transcription manager (set during app initialization)
    weak var transcriptionPipeline: TranscriptionPipeline?
    
    // Reference to settings manager (set during app initialization)
    weak var settingsManager: SettingsManager?
    
    /// Get available modes filtered by network status
    /// When offline, excludes modes that require cloud services
    /// - Returns: Array of mode snapshots that are available in current network state
    func getAvailableModes() -> [ModeSnapshot] {
        if cachedSortedModeSnapshots.isEmpty {
            refreshCachedSortedModes()
        }
        return Self.availableModes(cachedSortedModeSnapshots, isOnline: isOnline())
    }

    static func availableModes(_ allModes: [ModeSnapshot], isOnline: Bool) -> [ModeSnapshot] {
        // If online, return all modes
        guard !isOnline else {
            return allModes
        }

        // When offline, filter out cloud-dependent modes
        return allModes.filter { mode in
            // Mode is offline-capable if:
            // 1. NOT using cloud model AND
            // 2. NOT using cloud post-processing
            let isCloudModel = mode.model.lowercased() == "cloud"
            let processingMode = PostProcessingMode(rawValue: mode.postProcessingMode) ?? .off
            let hasCloudPostProcessing = processingMode.requiresInternet
            return !isCloudModel && !hasCloudPostProcessing
        }
    }
    
    /// Select a mode and optionally persist to settings
    /// This centralizes mode selection logic to prevent drift between UI components
    /// - Parameters:
    ///   - mode: The Mode entity to select
    ///   - persist: Whether to persist to SettingsManager (default: true)
    func selectMode(_ mode: Mode, persist: Bool = true) {
        // Update AppState properties
        selectedModeId = mode.id?.uuidString ?? ""
        selectedModeName = mode.name ?? "Default"
        selectedModeSnapshot = ModeSnapshot(mode)

        // While the user is still actively recording, keep the in-flight session
        // aligned with the latest selected mode regardless of whether the change
        // came from the global shortcut or a manual click in the Modes view.
        if recordingState == .recording {
            beginActiveSessionMode(id: selectedModeId, name: selectedModeName)
        }
        
        // Persist to settings if requested
        if persist, let settingsManager = settingsManager {
            settingsManager.currentModeId = mode.id?.uuidString ?? ""
            settingsManager.currentMode = mode.name ?? "Default"
        }
        
        // Log the selection for debugging
        AppLogger.ui.debug("Mode selected: source=managed_object persist=\(persist, privacy: .public)")
    }

    /// Select a mode from a value snapshot without materializing a Core Data
    /// object on the main context. Used by recording UI and menu mode selectors.
    func selectMode(_ snapshot: ModeSnapshot, persist: Bool = true) {
        selectedModeId = snapshot.id.uuidString
        selectedModeName = snapshot.name
        selectedModeSnapshot = snapshot

        if recordingState == .recording {
            beginActiveSessionMode(id: selectedModeId, name: selectedModeName)
        }

        if persist, let settingsManager = settingsManager {
            settingsManager.currentModeId = snapshot.id.uuidString
            settingsManager.currentMode = snapshot.name
        }

        AppLogger.ui.debug("Mode selected: source=snapshot persist=\(persist, privacy: .public)")
    }

    /// Counterpart to `selectMode` for when the selected Mode no longer exists.
    /// Leaving a stale id behind would point the app at a deleted row, so callers
    /// that delete the selected Mode without a replacement must clear it here.
    func clearModeSelection() {
        selectedModeId = ""
        selectedModeName = ""
        selectedModeSnapshot = nil

        if let settingsManager = settingsManager {
            settingsManager.currentModeId = ""
            settingsManager.currentMode = ""
        }
    }

    /// Move the selection off a mode that was just deleted (issue #1439).
    ///
    /// When `deletedModeId` is the selected mode, select the first of
    /// `remainingModes` (pass them sorted by `sortOrder`, as `fetchAllModes()`
    /// returns them) and persist it, so the status bar, the menu-bar Select Mode
    /// checkmark, the Modes page highlight and the `currentModeId` /
    /// `currentMode` defaults all move together. With nothing left, clear the
    /// selection. A delete of any other mode leaves the selection alone.
    ///
    /// The caller passes the id it read BEFORE the delete: a Core Data object
    /// that was deleted and saved no longer gives attribute values, so
    /// `mode.id` read afterwards is nil and never matches.
    ///
    /// - Returns: `true` when the deleted mode was the selected one.
    @discardableResult
    func reconcileSelectionAfterDeletingMode(id deletedModeId: String, remainingModes: [Mode]) -> Bool {
        guard !deletedModeId.isEmpty, selectedModeId == deletedModeId else { return false }

        if let firstMode = remainingModes.first(where: { $0.id?.uuidString != deletedModeId }) {
            selectMode(firstMode, persist: true)
            AppLogger.ui.info("Deleted selected mode, switched to first remaining mode · modeId=\(firstMode.id?.uuidString ?? "nil", privacy: .public) · preset=\(PresetType.reportingValue(for: firstMode), privacy: .public)")
        } else {
            clearModeSelection()
            AppLogger.ui.warning("Deleted last mode, cleared mode selection")
        }
        return true
    }

    /// The mode currently relevant to the active recording/transcription session.
    /// Falls back to the selected mode when no session is active.
    var currentSessionModeName: String {
        activeSessionModeName ?? selectedModeName
    }

    var currentSessionModeId: String {
        activeSessionModeId ?? selectedModeId
    }

    func beginActiveSessionMode(id: String, name: String) {
        activeSessionModeId = id
        activeSessionModeName = name
    }

    func clearActiveSessionMode() {
        activeSessionModeId = nil
        activeSessionModeName = nil
    }
    
    /// Cycle to the next available mode (used when recording dialog is open)
    /// This method fetches available modes (filtered by network status), finds the current one, and selects the next
    /// If at the end of the list, it wraps around to the first mode
    func cycleToNextMode() {
        restoreLaunchModeIfNeeded()

        // STEP 1: Get only available modes (filtered by network status)
        let modes = getAvailableModes()

        // STEP 2: Ensure we have modes to cycle through
        guard !modes.isEmpty else {
            AppLogger.ui.warning("No available modes to cycle through in current network state")
            return
        }

        // STEP 3: Find the index of the currently selected mode
        let currentIndex = modes.firstIndex(where: { $0.id.uuidString == selectedModeId })

        // STEP 4: Calculate the next index with wraparound
        let nextIndex: Int
        if let currentIndex = currentIndex {
            // Move to next mode, wrap to 0 if at the end
            nextIndex = (currentIndex + 1) % modes.count
        } else {
            // If current mode not found (might be filtered out), start with the first available mode
            nextIndex = 0
        }

        // STEP 5: Select the next mode using centralized method
        let nextMode = modes[nextIndex]
        selectMode(nextMode, persist: true)

        // STEP 6: Log the cycle action
        AppLogger.ui.info("Mode selection cycled")
    }
    
    // MARK: - Private Methods
    
    /// Set up Combine subscriptions for reactive updates
    private func setupSubscriptions() {
        // Example: Subscribe to recording state changes
        $recordingState
            .sink { [weak self] state in
                // Perform actions based on state changes
                self?.handleRecordingStateChange(state)
            }
            .store(in: &cancellables)
        
        // Example: Debounce search query to avoid too many updates
        $historySearchQuery
            .debounce(for: .milliseconds(300), scheduler: RunLoop.main)
            .sink { [weak self] query in
                // Perform search with debounced query
                self?.performHistorySearch(query)
            }
            .store(in: &cancellables)

        // Preload the ASR model ASAP when the selected Mode's TRANSCRIPTION
        // inputs change.
        //
        // Keyed on `asrPreparationTrigger` — the Mode's CONTENT — and not on
        // `$selectedModeId`, because the id is an identity and this sink cares
        // about a value. Issue #318: onboarding's source commit reconfigures the
        // seeded Default Mode in place and re-selects the same UUID, so an
        // id-keyed `removeDuplicates()` swallowed the emission, `prepareModel`
        // never re-ran, and the status bar kept advertising the pre-onboarding
        // source until the next launch.
        //
        // The local runtime has its OWN key and its own sink below. Do not merge
        // the KEYS: `prepareModel` tears down and reloads the ASR model, so it
        // must not run for an edit that only touched post-processing. See the
        // key types for the full argument.
        //
        // Both sinks only RECORD what needs preparing and hand off to
        // `scheduleModePreparation()`, which owns the two things neither sink
        // can decide alone:
        //   - whether it is safe to prepare at all right now
        //     (`ModePreparationGate` — a dictation may be in flight), and
        //   - that a Mode SWITCH, which moves both keys in the same main-actor
        //     turn, resolves the Mode once instead of twice and runs the two
        //     halves in a defined order.
        //
        // A nil key means no Mode is selected. Nothing prepares for a nil Mode
        // today (`clearModeSelection()` leaves the llama server running — a
        // pre-existing hole, tracked separately), so assigning the nil through
        // is exactly right: it must not START anything, and it MUST cancel a
        // queued request for the Mode that just went away.
        //
        // Two consequences worth stating so they don't read as accidents:
        //   1. At launch the first key arrives from the snapshot back-fill the
        //      `$selectedModeId` sink below kicks off (the seeded id ships with a
        //      nil snapshot), with the explicit prepare in
        //      `initializeSelectedModeLightweight()` covering the branch where
        //      that back-fill lands before the pipeline is wired. Both are
        //      load-bearing now; neither may be removed.
        //   2. In-place edits made in the Modes editor now reach preparation too,
        //      via the save notification below → `refreshSelectedModeSnapshot`.
        //      That is deliberate: an editor edit that changes the model or the
        //      language has to reload the model, which under the old id key it
        //      never did. It is also why the gate exists — that same edit can be
        //      saved while the Mode is mid-dictation.
        asrPreparationTrigger
            .sink { [weak self] key in
                guard let self else { return }
                self.pendingASRPreparationKey = key
                self.scheduleModePreparation()
            }
            .store(in: &cancellables)

        // Start or stop the local LLM runtime when the selected Mode's
        // POST-PROCESSING inputs change — a disjoint set of fields from the one
        // above, which is why this is a second key rather than more fields on
        // the first (#318).
        //
        // This is what stops the local-runtime indicator showing a green llama
        // server for a Mode that no longer uses local post-processing:
        // `prepareLocalRuntime` is the only thing that stops the server, and
        // under the old id key an in-place edit never reached it.
        localRuntimePreparationTrigger
            .sink { [weak self] key in
                guard let self else { return }
                self.pendingLocalRuntimePreparationKey = key
                self.scheduleModePreparation()
            }
            .store(in: &cancellables)

        // Keep a background-fetched ModeSnapshot of the selected Mode in sync.
        // Refresh on selectedModeId change, and on viewContext saves that
        // actually touch the selected Mode object (filtered, not blanket).
        $selectedModeId
            .removeDuplicates()
            .sink { [weak self] modeId in
                self?.refreshSelectedModeSnapshot(for: modeId)
            }
            .store(in: &cancellables)

        NotificationCenter.default
            .publisher(for: .NSManagedObjectContextDidSave,
                       object: PersistenceController.shared.container.viewContext)
            .sink { [weak self] note in
                guard let self else { return }
                if self.saveTouchesSelectedMode(note) {
                    self.refreshSelectedModeSnapshot(for: self.selectedModeId)
                }
                if self.saveTouchesAnyMode(note) {
                    self.refreshCachedSortedModes()
                }
            }
            .store(in: &cancellables)

        // Posted on the main thread by History's retry and delete paths.
        NotificationCenter.default
            .publisher(for: .transcriptAudioHandledInHistory)
            .sink { [weak self] note in
                self?.clearPendingRetry(
                    handledInHistory: note.object as? [String] ?? [],
                    deleted: note.userInfo?["deleted"] as? Bool == true
                )
            }
            .store(in: &cancellables)
    }

    // MARK: - Mode Preparation (#318)

    /// True when no dictation is in flight, so preparation may run now.
    private func canRunModePreparationNow() -> Bool {
        ModePreparationGate.allowsPreparation(during: transcriptionPipeline?.state)
    }

    /// Runs whatever the two triggers have left pending, if it is safe to.
    ///
    /// Called synchronously by both sinks, and again by
    /// `resumeModePreparationIfPending()` when the pipeline goes back to idle.
    /// Cheap and idempotent: with nothing pending it returns immediately, which
    /// is what makes the second of two sinks firing in the same turn free.
    private func scheduleModePreparation() {
        guard pendingASRPreparationKey != nil || pendingLocalRuntimePreparationKey != nil else { return }

        guard canRunModePreparationNow() else {
            // Deferred, NOT dropped. The keys stay pending and the pipeline's
            // `state` observer calls `resumeModePreparationIfPending()` the
            // moment the dictation ends.
            AppLogger.models.info("Mode preparation deferred: a dictation is in flight. It will run when the pipeline goes idle.")
            return
        }

        Task { @MainActor in
            await self.runPendingModePreparation()
        }
    }

    /// Entry point for `TranscriptionPipeline`: a dictation just ended (or
    /// failed), so anything the gate held back may run now (#318).
    ///
    /// Safe to call on every state change — it costs one nil check when there is
    /// nothing pending.
    func resumeModePreparationIfPending() {
        scheduleModePreparation()
    }

    /// Resolves the pending Mode once and runs the halves that asked for it.
    ///
    /// One fetch, not two: both keys carry `modeId`, so a plain Mode switch
    /// moves both of them and would otherwise open two background contexts for
    /// the same row. And one `await` chain, not two: `prepareModel` can preload
    /// multi-gigabyte whisper weights while `prepareLocalRuntime` spawns
    /// llama-server and loads a GGUF, and there is no reason to make the machine
    /// do both at once.
    private func runPendingModePreparation() async {
        // Claim the work up front. Anything that arrives from here on lands in a
        // fresh pending key and is picked up by its own `scheduleModePreparation`
        // pass, so no request can be lost behind this one, and this function
        // always terminates.
        let asrKey = pendingASRPreparationKey
        let runtimeKey = pendingLocalRuntimePreparationKey
        pendingASRPreparationKey = nil
        pendingLocalRuntimePreparationKey = nil

        guard let modeId = asrKey?.modeId ?? runtimeKey?.modeId, !modeId.isEmpty else { return }
        guard canRunModePreparationNow() else {
            requeueModePreparation(asr: asrKey, localRuntime: runtimeKey)
            return
        }

        // Resolve the Mode on a background context so the SQL fetch doesn't land
        // inside the recording start transaction on the main thread. A missing
        // row is dropped rather than requeued: the Mode is gone, and retrying
        // would never resolve it.
        guard let mode = await PersistenceController.shared.fetchModeInBackground(withId: modeId) else { return }

        // The fetch above suspends, so ask the gate again — a dictation can have
        // started inside that window.
        guard canRunModePreparationNow() else {
            requeueModePreparation(asr: asrKey, localRuntime: runtimeKey)
            return
        }

        if let asrKey, asrKey.modeId == modeId {
            let modelId = (mode.model ?? "").isEmpty ? "base" : (mode.model ?? "base")
            AppLogger.models.info("Preparing ASR model: model=\(modelId, privacy: .public)")
            await transcriptionPipeline?.prepareModel(for: mode)
        }

        if let runtimeKey, runtimeKey.modeId == modeId {
            // `prepareModel` above can take seconds, which is long enough for a
            // recording to finish and a dictation to start behind it.
            guard canRunModePreparationNow() else {
                requeueModePreparation(asr: nil, localRuntime: runtimeKey)
                return
            }
            let postProcessing = String(runtimeKey.postProcessingMode)
            AppLogger.models.info("Preparing local runtime: post_processing_mode=\(postProcessing, privacy: .public)")
            await transcriptionPipeline?.prepareLocalRuntime(for: mode)
        }
    }

    /// Puts claimed-but-unrun preparation back, without clobbering a newer key.
    ///
    /// A key that arrived while this pass was suspended is by definition more
    /// current than the one being handed back, so a non-nil pending key always
    /// wins.
    private func requeueModePreparation(
        asr: ASRPreparationKey?,
        localRuntime: LocalRuntimePreparationKey?
    ) {
        if pendingASRPreparationKey == nil {
            pendingASRPreparationKey = asr
        }
        if pendingLocalRuntimePreparationKey == nil {
            pendingLocalRuntimePreparationKey = localRuntime
        }
    }

    /// Kicks off a background fetch and publishes the resulting snapshot on main.
    private func refreshSelectedModeSnapshot(for modeId: String) {
        guard !modeId.isEmpty else {
            selectedModeSnapshot = nil
            return
        }
        Task { [weak self] in
            let snapshot = await PersistenceController.shared.fetchModeSnapshotInBackground(withId: modeId)
            await MainActor.run {
                guard let self else { return }
                // Ignore stale responses if the selection changed mid-flight.
                guard modeId == self.selectedModeId else { return }
                self.selectedModeSnapshot = snapshot
            }
        }
    }

    /// Refreshes the sorted mode cache without executing the sorted Mode fetch
    /// on the main context. The cache backs mode cycling and the recording
    /// dialog's mode picker during recording start.
    private func refreshCachedSortedModes() {
        guard !isRefreshingModeCache else {
            needsModeCacheRefresh = true
            return
        }
        isRefreshingModeCache = true
        needsModeCacheRefresh = false

        Task { [weak self] in
            let snapshots = await PersistenceController.shared.fetchAllModeSnapshotsInBackground()
            await MainActor.run {
                guard let self else { return }
                self.cachedSortedModeSnapshots = snapshots
                self.isRefreshingModeCache = false
                if self.needsModeCacheRefresh {
                    self.refreshCachedSortedModes()
                }
            }
        }
    }

    /// Returns true if the save notification includes any Mode entity change.
    private func saveTouchesAnyMode(_ note: Notification) -> Bool {
        let keys: [String] = [
            NSInsertedObjectsKey,
            NSUpdatedObjectsKey,
            NSRefreshedObjectsKey,
            NSDeletedObjectsKey
        ]
        for key in keys {
            guard let objects = note.userInfo?[key] as? Set<NSManagedObject> else { continue }
            if objects.contains(where: { $0 is Mode }) { return true }
        }
        return false
    }

    /// Returns true if the save notification includes an inserted/updated/deleted
    /// Mode whose UUID matches the currently selected mode. This prevents
    /// refetching on every unrelated save (e.g. RecordingSession inserts on
    /// recording start), which is the DB-on-main issue tracked by HYPERWHISPER-KP.
    private func saveTouchesSelectedMode(_ note: Notification) -> Bool {
        guard let uuid = UUID(uuidString: selectedModeId) else { return false }
        let keys: [String] = [
            NSInsertedObjectsKey,
            NSUpdatedObjectsKey,
            NSRefreshedObjectsKey,
            NSDeletedObjectsKey
        ]
        for key in keys {
            guard let objects = note.userInfo?[key] as? Set<NSManagedObject> else { continue }
            for object in objects {
                guard let mode = object as? Mode else { continue }
                if mode.id == uuid { return true }
            }
        }
        return false
    }
    
    /// Handle recording state changes
    private func handleRecordingStateChange(_ state: RecordingState) {
        // Update UI based on state
        switch state {
        case .recording:
            logger.debug("Started recording")
        case .complete(let text):
            logger.debug("Completed with transcript: chars=\(text.count, privacy: .public)")
        case .error:
            logger.debug("Recording state changed: state=error")
        default:
            break
        }
    }
    
    /// Perform history search
    private func performHistorySearch(_ query: String) {
        // Avoid noisy logs for empty queries
        guard !query.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else { return }
        // This would trigger a search in the history database
        logger.info("Searching history: character_count=\(query.count, privacy: .public)")
    }
    
    /// Load saved state from UserDefaults
    private func loadSavedState() {
        // Load last selected navigation item
        if let savedNavItem = UserDefaults.standard.string(forKey: "lastNavigationItem"),
           let navItem = NavigationItem(rawValue: savedNavItem) {
            selectedNavigationItem = navItem
        }

        // Load last selected mode
        if let savedModeId = UserDefaults.standard.string(forKey: "lastSelectedMode") {
            // This would load the mode from the database
            logger.debug("Loading saved mode: \(savedModeId, privacy: .public)")
        }
    }
    
    /// Log navigation for analytics
    private func logNavigation(to item: NavigationItem) {
        // This could send analytics events
        logger.info("User navigated to: \(item.rawValue, privacy: .public)")

        // Save to UserDefaults for persistence
        UserDefaults.standard.set(item.rawValue, forKey: "lastNavigationItem")
    }
    
    // MARK: - Deinit
    
    deinit {
        // Clean up timers and subscriptions
        cancellables.removeAll()
    }
}

// MARK: - Mode editor page guard types (issue #1525)

/// Who asked for a page change, for the open-mode-editor guard.
enum NavigationTrigger: Equatable, Sendable {
    /// The app moved the page on its own: a Transcribe File job ended, an error
    /// toast's action, any `navigate(to:)` that is not a click on the page.
    case automatic
    /// The user picked a page from outside the main window (menu bar History…
    /// / Settings…).
    case userChosen
    /// A link inside the open mode editor, which has already dismissed itself.
    case fromModeEditor
}

/// What a page change does while a mode editor sheet may be open.
enum ModeEditorNavigationDecision: Equatable, Sendable {
    /// Change the page (no editor open, a clean editor, or the editor's own link).
    case navigate
    /// Skip the page change and keep the sheet.
    case keepEditor
    /// Ask "Discard unsaved changes?" first; change the page only on Discard.
    case askToDiscard
}

// MARK: - Transcription Mode
// TranscriptionMode struct removed - now using Core Data Mode entity
