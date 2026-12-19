//
//  SentryService+HangContext.swift
//  hyperwhisper
//
//  Count-only system context for app hang events (issue #3192).
//  Part of `SentryService`; see SentryService.swift.
//
//  HYPERWHISPER-10F is a bucket of hangs where the main thread waits on a
//  synchronous WindowServer call with no HyperWhisper frame in sight. Those
//  bursts line up with display changes, wakes and thermal pressure, so each
//  app hang now carries the few numbers that tell a system stall from an app
//  blocker. Only enum names and counts: never a display name, a device name or
//  anything the user typed, said or named.
//

import AppKit
import Foundation

extension SentryService {

    // MARK: - The decision (plain Swift, so the tests can run it)

    /// What the app knew about the system at the moment a hang event left.
    /// Plain values so `hyperwhisperTests`, which does not link Sentry, can
    /// build one and run `hangSystemContext(_:)` on it.
    struct HangSystemSnapshot: Equatable {
        var thermalState: ProcessInfo.ThermalState
        /// `NSScreen.screens.count` at the last screen-parameter change (or at
        /// start). Nil when the recorder never ran.
        var screenCount: Int?
        var now: Date
        var launchedAt: Date?
        /// Nil: no screen-parameter change since the recorder started.
        var lastScreenChangeAt: Date?
        /// Nil: no wake since the recorder started.
        var lastWakeAt: Date?
    }

    /// The Sentry context section the seconds go in. A context, not extras:
    /// extras are allow-listed by `isRedactedExtraKey`, and the numbers read
    /// better as one block in the event view.
    static let hangSystemContextKey = "hang_system"

    /// Tags and context for one app hang.
    ///
    /// Tags are the low-cardinality, searchable half: `thermal_state` (four
    /// enum names) and `screen_count` (a small integer). The seconds are
    /// unbounded, so they go in the context, where they cost no tag values.
    /// A key whose timestamp is nil is left OUT rather than written as 0:
    /// "no wake since launch" must not read as "woke just now".
    /// A negative interval (the wall clock moved back) is clamped to 0.
    static func hangSystemContext(
        _ snapshot: HangSystemSnapshot
    ) -> (tags: [String: String], context: [String: Int]) {
        var tags = ["thermal_state": thermalStateSlug(snapshot.thermalState)]
        if let screenCount = snapshot.screenCount {
            tags["screen_count"] = String(screenCount)
        }

        func secondsSince(_ date: Date?) -> Int? {
            guard let date else { return nil }
            let seconds = snapshot.now.timeIntervalSince(date)
            guard seconds.isFinite, seconds > 0 else { return 0 }
            return seconds >= Double(Int.max) ? Int.max : Int(seconds)
        }

        var context: [String: Int] = [:]
        context["seconds_since_launch"] = secondsSince(snapshot.launchedAt)
        context["seconds_since_screen_change"] = secondsSince(snapshot.lastScreenChangeAt)
        context["seconds_since_wake"] = secondsSince(snapshot.lastWakeAt)
        return (tags: tags, context: context)
    }

    // MARK: - The recorder

    /// Timestamps of the last screen-parameter change and the last wake, kept
    /// so `beforeSend` can read them from whatever thread the SDK sends on.
    ///
    /// The observers do one `Date()` and one lock each, on the main thread
    /// AppKit posts them on. `beforeSend` only takes the lock and copies: it
    /// never calls into AppKit or WindowServer, because the event it is
    /// labelling is usually sent while the main thread is stuck in exactly
    /// such a call. That is also why `screenCount` is cached at notification
    /// time instead of being read in `snapshot()`.
    ///
    /// The observers stay for the process lifetime, including after the user
    /// turns error logging off: they hold two dates and an int, and dropping
    /// them would make the numbers wrong after a re-enable. Nothing here sends.
    final class HangSystemRecorder: @unchecked Sendable {
        static let shared = HangSystemRecorder()

        private let lock = NSLock()
        private var started = false
        private var lastScreenChangeAt: Date?
        private var lastWakeAt: Date?
        private var screenCount: Int?
        private var observers: [NSObjectProtocol] = []

        /// The process start from the kernel, so a hang right after launch
        /// reads as such even when logging was switched on later. Falls back
        /// to the first use of the recorder.
        let launchedAt: Date

        init(launchedAt: Date? = nil) {
            self.launchedAt = launchedAt
                ?? LocalAPIStagingSweep.processStartTime(getpid())
                ?? Date()
        }

        /// Install the two observers, once. Called from `initialize()`; safe
        /// from any thread (the work hops to main, where AppKit posts them).
        func startIfNeeded() {
            lock.lock()
            let alreadyStarted = started
            started = true
            lock.unlock()
            guard !alreadyStarted else { return }

            if Thread.isMainThread {
                MainActor.assumeIsolated { installObservers() }
            } else {
                DispatchQueue.main.async { [self] in
                    MainActor.assumeIsolated { installObservers() }
                }
            }
        }

        /// `queue: .main` and `assumeIsolated`, the same shape as
        /// `FloatingPanelSpaceObserver`: `NSScreen.screens` is main-actor
        /// API, and AppKit posts both notifications on the main thread.
        /// The cost is one `NSScreen.screens` read at start and one per
        /// display change (rare), keeping only the count; the wake handler
        /// is a single `Date()`.
        @MainActor
        private func installObservers() {
            noteScreenCount(NSScreen.screens.count)
            let screens = NotificationCenter.default.addObserver(
                forName: NSApplication.didChangeScreenParametersNotification,
                object: nil,
                queue: .main
            ) { [weak self] _ in
                MainActor.assumeIsolated {
                    self?.noteScreenParametersChanged(at: Date(), screenCount: NSScreen.screens.count)
                }
            }
            let wake = NSWorkspace.shared.notificationCenter.addObserver(
                forName: NSWorkspace.didWakeNotification,
                object: nil,
                queue: .main
            ) { [weak self] _ in
                self?.noteWake(at: Date())
            }
            lock.lock()
            observers = [screens, wake]
            lock.unlock()
        }

        func noteScreenCount(_ count: Int) {
            lock.lock()
            screenCount = count
            lock.unlock()
        }

        func noteScreenParametersChanged(at date: Date, screenCount count: Int) {
            lock.lock()
            lastScreenChangeAt = date
            screenCount = count
            lock.unlock()
        }

        func noteWake(at date: Date) {
            lock.lock()
            lastWakeAt = date
            lock.unlock()
        }

        /// A copy of what is recorded, plus the thermal state now
        /// (`ProcessInfo.thermalState` is safe from any thread).
        func snapshot(
            now: Date = Date(),
            thermalState: ProcessInfo.ThermalState = ProcessInfo.processInfo.thermalState
        ) -> HangSystemSnapshot {
            lock.lock()
            defer { lock.unlock() }
            return HangSystemSnapshot(
                thermalState: thermalState,
                screenCount: screenCount,
                now: now,
                launchedAt: launchedAt,
                lastScreenChangeAt: lastScreenChangeAt,
                lastWakeAt: lastWakeAt
            )
        }
    }
}
