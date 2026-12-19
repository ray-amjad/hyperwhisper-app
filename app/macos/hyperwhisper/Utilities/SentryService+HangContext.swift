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
import IOKit
import IOKit.pwr_mgt

extension SentryService {

    // MARK: - The decision (plain Swift, so the tests can run it)

    /// What the app knew about the system at the moment a hang event left.
    /// Plain values so `hyperwhisperTests`, which does not link Sentry, can
    /// build one and run `hangSystemContext(_:)` on it.
    struct HangSystemSnapshot: Equatable {
        var thermalState: ProcessInfo.ThermalState
        /// `NSScreen.screens.count` as of the last screen-parameter change the
        /// MAIN THREAD processed (or at start). Nil when the recorder never
        /// ran. Stale while main is stuck inside the display change itself.
        var screenCount: Int?
        var now: Date
        var launchedAt: Date?
        /// When the main thread last processed a screen-parameter change.
        /// Nil: none since the recorder started. A change main has not got to
        /// yet (because it is blocked) is not here; see the recorder.
        var lastScreenChangeAt: Date?
        /// Nil: no wake since the recorder started. Recorded off the main
        /// thread (IOKit system power), so a blocked main does not hide it.
        var lastWakeAt: Date?
    }

    /// The Sentry context section the seconds go in. A context, not extras:
    /// extras are allow-listed by `isRedactedExtraKey`, and the numbers read
    /// better as one block in the event view.
    static let hangSystemContextKey = "hang_system"

    /// Context key for the screen change. Named for what it is: the last
    /// change the main thread got round to handling, not the last change
    /// WindowServer made. There is no off-main source for screen changes that
    /// does not itself call WindowServer (CoreGraphics' reconfiguration
    /// callback is delivered through the same main-thread notification path
    /// the hangs block in), so the honest label is the fix.
    static let screenChangeContextKey = "seconds_since_screen_change_seen_on_main"

    /// `event.context` with `hang_system` added. Every section already on
    /// the event (the SDK's `os`, `device`, `app`, ...) is kept; only a stale
    /// `hang_system` is replaced. Plain Swift so the tests can run the merge
    /// `beforeSend` does without linking Sentry.
    static func mergedHangContext(
        _ existing: [String: [String: Any]]?,
        adding system: [String: Int]
    ) -> [String: [String: Any]] {
        (existing ?? [:]).merging(
            [hangSystemContextKey: system as [String: Any]]
        ) { _, fresh in fresh }
    }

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
        context[screenChangeContextKey] = secondsSince(snapshot.lastScreenChangeAt)
        context["seconds_since_wake"] = secondsSince(snapshot.lastWakeAt)
        return (tags: tags, context: context)
    }

    // MARK: - The recorder

    /// Timestamps of the last screen-parameter change and the last wake, kept
    /// so `beforeSend` can read them from whatever thread the SDK sends on.
    ///
    /// WAKE is recorded off the main thread: `IORegisterForSystemPower` with
    /// its notification port on a private serial queue, recording on
    /// `kIOMessageSystemHasPoweredOn`. A main thread blocked in WindowServer
    /// right after a wake therefore still sees the wake on its hang event.
    /// The sleep messages are acknowledged at once with `IOAllowPowerChange`,
    /// so this never delays or vetoes sleep. If the registration fails (it
    /// should not, sandbox included) the recorder falls back to
    /// `NSWorkspace.didWakeNotification` on main.
    ///
    /// SCREEN CHANGES stay on main (`didChangeScreenParametersNotification`,
    /// which reads `NSScreen.screens`). They record the last change the main
    /// thread PROCESSED: while main is stuck in the display change itself,
    /// the screen fields still describe the change before it. The context key
    /// says so (`seconds_since_screen_change_seen_on_main`).
    ///
    /// `beforeSend` only takes the lock and copies: it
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

        /// The system power messages this recorder acts on. Swift does not
        /// import the `iokit_common_msg(...)` macros from IOMessage.h, so
        /// these are the expanded values: `sys_iokit` (`0x38 << 26`, i.e.
        /// `0xE0000000`) OR the message number. Pinned by a test.
        enum SystemPowerMessage {
            static let canSystemSleep: UInt32 = 0xE000_0270
            static let systemWillSleep: UInt32 = 0xE000_0280
            static let systemWillNotSleep: UInt32 = 0xE000_0290
            static let systemHasPoweredOn: UInt32 = 0xE000_0300
            static let systemWillPowerOn: UInt32 = 0xE000_0320
        }

        /// What to do with one system power message.
        enum SystemPowerAction: Equatable {
            /// Acknowledge at once (`IOAllowPowerChange`), so sleep is never
            /// delayed: idle-sleep queries and the will-sleep notice both
            /// wait for an answer from every registered client.
            case allowPowerChange
            /// The system is fully powered on again: record the wake.
            case recordWake
            case ignore
        }

        static func systemPowerAction(for messageType: UInt32) -> SystemPowerAction {
            switch messageType {
            case SystemPowerMessage.canSystemSleep, SystemPowerMessage.systemWillSleep:
                return .allowPowerChange
            case SystemPowerMessage.systemHasPoweredOn:
                return .recordWake
            default:
                return .ignore
            }
        }

        private let lock = NSLock()
        private var started = false
        private var lastScreenChangeAt: Date?
        private var lastWakeAt: Date?
        private var screenCount: Int?
        private var observers: [NSObjectProtocol] = []
        /// The IOKit system power connection. Kept for the process lifetime,
        /// like the observers; `IOAllowPowerChange` needs the root port.
        private var powerRootPort: io_connect_t = 0
        private var powerNotificationPort: IONotificationPortRef?
        private var powerNotifier: io_object_t = 0
        private let powerQueue = DispatchQueue(label: "com.hyperwhisper.hang-system-power", qos: .utility)

        /// The process start from the kernel, so a hang right after launch
        /// reads as such even when logging was switched on later. Falls back
        /// to the first use of the recorder.
        let launchedAt: Date

        init(launchedAt: Date? = nil) {
            self.launchedAt = launchedAt
                ?? LocalAPIStagingSweep.processStartTime(getpid())
                ?? Date()
        }

        /// Start recording, once. Called from `initialize()`; safe from any
        /// thread. The wake source registers right here (it needs no main
        /// thread); the screen observer hops to main, where AppKit posts it.
        func startIfNeeded() {
            lock.lock()
            let alreadyStarted = started
            started = true
            lock.unlock()
            guard !alreadyStarted else { return }

            let observeWorkspaceWake = !startSystemPowerNotifications()
            if Thread.isMainThread {
                MainActor.assumeIsolated { installObservers(observeWorkspaceWake: observeWorkspaceWake) }
            } else {
                DispatchQueue.main.async { [self] in
                    MainActor.assumeIsolated { installObservers(observeWorkspaceWake: observeWorkspaceWake) }
                }
            }
        }

        /// The C callback IOKit calls on `powerQueue`. `refcon` is the
        /// recorder, passed unretained: only `shared` registers, and it
        /// lives for the whole process.
        private static let systemPowerCallback: IOServiceInterestCallback = { refcon, _, messageType, messageArgument in
            guard let refcon else { return }
            let recorder = Unmanaged<HangSystemRecorder>.fromOpaque(refcon).takeUnretainedValue()
            recorder.handleSystemPowerMessage(
                messageType,
                notificationID: Int(bitPattern: messageArgument)
            ) { id in
                recorder.lock.lock()
                let rootPort = recorder.powerRootPort
                recorder.lock.unlock()
                guard rootPort != 0 else { return }
                _ = IOAllowPowerChange(rootPort, id)
            }
        }

        /// Register for system power messages on `powerQueue`, so the wake
        /// is recorded without the main thread. False when IOKit refuses;
        /// the caller then falls back to the main-thread workspace observer.
        private func startSystemPowerNotifications() -> Bool {
            var port: IONotificationPortRef?
            var notifier: io_object_t = 0
            let rootPort = IORegisterForSystemPower(
                Unmanaged.passUnretained(self).toOpaque(),
                &port,
                Self.systemPowerCallback,
                &notifier
            )
            guard rootPort != 0, let port else {
                if let port { IONotificationPortDestroy(port) }
                return false
            }
            lock.lock()
            powerRootPort = rootPort
            powerNotificationPort = port
            powerNotifier = notifier
            lock.unlock()
            // Messages start flowing once the port has a queue, so this goes
            // last: by then the callback can read `powerRootPort`.
            IONotificationPortSetDispatchQueue(port, powerQueue)
            return true
        }

        /// One system power message: acknowledge sleep at once, record the
        /// wake, ignore the rest. `allow` is `IOAllowPowerChange` in the app
        /// and a spy in the tests.
        func handleSystemPowerMessage(
            _ messageType: UInt32,
            notificationID: Int,
            now: Date = Date(),
            allow: (Int) -> Void
        ) {
            switch Self.systemPowerAction(for: messageType) {
            case .allowPowerChange:
                allow(notificationID)
            case .recordWake:
                noteWake(at: now)
            case .ignore:
                break
            }
        }

        /// `queue: .main` and `assumeIsolated`, the same shape as
        /// `FloatingPanelSpaceObserver`: `NSScreen.screens` is main-actor
        /// API, and AppKit posts the notification on the main thread.
        /// The cost is one `NSScreen.screens` read at start and one per
        /// display change (rare), keeping only the count. The workspace wake
        /// observer is only the fallback for a failed IOKit registration.
        @MainActor
        private func installObservers(observeWorkspaceWake: Bool) {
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
            var installed: [NSObjectProtocol] = [screens]
            if observeWorkspaceWake {
                installed.append(NSWorkspace.shared.notificationCenter.addObserver(
                    forName: NSWorkspace.didWakeNotification,
                    object: nil,
                    queue: .main
                ) { [weak self] _ in
                    self?.noteWake(at: Date())
                })
            }
            lock.lock()
            observers = installed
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
