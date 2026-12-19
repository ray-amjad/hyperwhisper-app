//
//  HangSystemContextTests.swift
//  hyperwhisperTests
//
//  The count-only system context every app hang event carries (issue #3192):
//  `thermal_state` and `screen_count` tags, and seconds since launch, the last
//  screen-parameter change and the last wake in a `hang_system` context. It
//  is what lets an anomaly watcher tell a WindowServer stall during a display
//  change or a wake from an app blocker.
//
//  Pins the DECISION (`hangSystemContext`) and the recorder's bookkeeping. It
//  posts no real notification: the host app is running, and its own screen
//  observers would react to a fake display change.
//

import Foundation
import Testing
@testable import HyperWhisper

@Suite("Hang system context")
struct HangSystemContextTests {

    private let now = Date(timeIntervalSince1970: 1_800_000_000)

    /// Everything known: two tags and three whole-second counts, nothing else.
    @Test func everythingKnownGivesTwoTagsAndThreeCounts() {
        let snapshot = SentryService.HangSystemSnapshot(
            thermalState: .critical,
            screenCount: 2,
            now: now,
            launchedAt: now.addingTimeInterval(-3_600.9),
            lastScreenChangeAt: now.addingTimeInterval(-4.2),
            lastWakeAt: now.addingTimeInterval(-90)
        )

        let result = SentryService.hangSystemContext(snapshot)

        #expect(result.tags == ["thermal_state": "critical", "screen_count": "2"])
        #expect(result.context == [
            "seconds_since_launch": 3_600,
            "seconds_since_screen_change_seen_on_main": 4,
            "seconds_since_wake": 90
        ])
    }

    /// No screen change and no wake since launch: those keys are LEFT OUT, not
    /// written as 0 — a 0 would read as "it just happened", the opposite of
    /// the truth. An unknown screen count leaves its tag out too.
    @Test func nothingRecordedLeavesTheKeysOut() {
        let snapshot = SentryService.HangSystemSnapshot(
            thermalState: .nominal,
            screenCount: nil,
            now: now,
            launchedAt: now.addingTimeInterval(-12),
            lastScreenChangeAt: nil,
            lastWakeAt: nil
        )

        let result = SentryService.hangSystemContext(snapshot)

        #expect(result.tags == ["thermal_state": "nominal"])
        #expect(result.context == ["seconds_since_launch": 12])
    }

    /// A wall clock that moved backwards clamps to 0 instead of a negative.
    @Test func aClockThatMovedBackClampsToZero() {
        let snapshot = SentryService.HangSystemSnapshot(
            thermalState: .fair,
            screenCount: 1,
            now: now,
            launchedAt: now.addingTimeInterval(30),
            lastScreenChangeAt: now.addingTimeInterval(5),
            lastWakeAt: nil
        )

        let result = SentryService.hangSystemContext(snapshot)

        #expect(result.context["seconds_since_launch"] == 0)
        #expect(result.context["seconds_since_screen_change_seen_on_main"] == 0)
    }

    /// Every thermal state maps to its fixed slug.
    @Test func thermalStatesUseTheFixedSlugs() {
        let expected: [(ProcessInfo.ThermalState, String)] = [
            (.nominal, "nominal"), (.fair, "fair"), (.serious, "serious"), (.critical, "critical")
        ]
        for (state, slug) in expected {
            let snapshot = SentryService.HangSystemSnapshot(
                thermalState: state, screenCount: nil, now: now,
                launchedAt: nil, lastScreenChangeAt: nil, lastWakeAt: nil
            )
            #expect(SentryService.hangSystemContext(snapshot).tags["thermal_state"] == slug)
        }
    }

    /// Only counts and enum names leave: every key is one of the five known
    /// names, and none trips the extras redaction words.
    @Test func onlyTheKnownKeysAreWritten() {
        let snapshot = SentryService.HangSystemSnapshot(
            thermalState: .serious, screenCount: 3, now: now,
            launchedAt: now, lastScreenChangeAt: now, lastWakeAt: now
        )
        let result = SentryService.hangSystemContext(snapshot)

        #expect(Set(result.tags.keys) == ["thermal_state", "screen_count"])
        #expect(Set(result.context.keys) == [
            "seconds_since_launch", "seconds_since_screen_change_seen_on_main", "seconds_since_wake"
        ])
        #expect(SentryService.hangSystemContextKey == "hang_system")
    }

    // MARK: - The recorder

    /// The recorder copies what the observers noted, and nothing before they
    /// fire. A fresh instance, so the shared one the app uses is untouched.
    @Test func theRecorderReportsWhatWasNoted() {
        let launched = now.addingTimeInterval(-600)
        let recorder = SentryService.HangSystemRecorder(launchedAt: launched)
        recorder.start(installingSources: false)

        let before = recorder.snapshot(now: now, thermalState: .nominal)
        #expect(before.launchedAt == launched)
        #expect(before.screenCount == nil)
        #expect(before.lastScreenChangeAt == nil)
        #expect(before.lastWakeAt == nil)

        recorder.noteScreenCount(1)
        recorder.noteScreenParametersChanged(at: now.addingTimeInterval(-20), screenCount: 2)
        recorder.noteWake(at: now.addingTimeInterval(-50))
        let after = recorder.snapshot(now: now, thermalState: .serious)

        #expect(after == SentryService.HangSystemSnapshot(
            thermalState: .serious,
            screenCount: 2,
            now: now,
            launchedAt: launched,
            lastScreenChangeAt: now.addingTimeInterval(-20),
            lastWakeAt: now.addingTimeInterval(-50)
        ))
        #expect(SentryService.hangSystemContext(after).context == [
            "seconds_since_launch": 600,
            "seconds_since_screen_change_seen_on_main": 20,
            "seconds_since_wake": 50
        ])
    }

    /// With no injected launch date the recorder uses the kernel's process
    /// start. Two checks a `Date()` fallback would fail: the date equals the
    /// sysctl start exactly, and it is strictly before a `Date()` taken
    /// before the recorder was built.
    @Test func theDefaultLaunchDateIsThisProcessStart() throws {
        let kernelStart = try #require(LocalAPIStagingSweep.processStartTime(getpid()),
                                       "sysctl must report this process's start")
        let testStart = Date()
        let recorder = SentryService.HangSystemRecorder()

        #expect(recorder.launchedAt == kernelStart)
        #expect(recorder.launchedAt < testStart,
                "a launch date at or after the test started is the Date() fallback, not the process start")
    }

    // MARK: - The context merge beforeSend does

    /// The merge keeps every context section the SDK already put on the event
    /// and adds `hang_system` beside them.
    @Test func theMergeKeepsExistingContextAndAddsHangSystem() {
        let existing: [String: [String: Any]] = [
            "os": ["name": "macOS", "version": "15.2"],
            "device": ["arch": "arm64"],
            "app": ["app_build": "1234"]
        ]
        let system = ["seconds_since_launch": 42, "seconds_since_wake": 7]

        let merged = SentryService.mergedHangContext(existing, adding: system)

        #expect(Set(merged.keys) == ["os", "device", "app", "hang_system"])
        #expect(merged["os"]?["name"] as? String == "macOS")
        #expect(merged["os"]?["version"] as? String == "15.2")
        #expect(merged["device"]?["arch"] as? String == "arm64")
        #expect(merged["app"]?["app_build"] as? String == "1234")
        #expect(merged["hang_system"] as? [String: Int] == system)
    }

    /// No context on the event yet: just `hang_system`. An older
    /// `hang_system` is replaced by the fresh one, not merged into.
    @Test func theMergeStartsFromNothingAndReplacesAStaleHangSystem() {
        let fresh = ["seconds_since_launch": 5]

        let fromNil = SentryService.mergedHangContext(nil, adding: fresh)
        #expect(Set(fromNil.keys) == ["hang_system"])
        #expect(fromNil["hang_system"] as? [String: Int] == fresh)

        let stale: [String: [String: Any]] = [
            "hang_system": ["seconds_since_wake": 999],
            "os": ["name": "macOS"]
        ]
        let replaced = SentryService.mergedHangContext(stale, adding: fresh)
        #expect(replaced["hang_system"] as? [String: Int] == fresh)
        #expect(replaced["os"]?["name"] as? String == "macOS")
    }

    // MARK: - The off-main wake source

    typealias Power = SentryService.HangSystemRecorder.SystemPowerMessage

    /// Swift does not import IOMessage.h's `iokit_common_msg` macros, so the
    /// values are written out. Rebuild each from the header's definition:
    /// `sys_iokit = err_system(0x38) = (0x38 & 0x3f) << 26`, OR the number.
    @Test func powerMessageValuesMatchIOMessageH() {
        let sysIOKit = UInt32(0x38 & 0x3f) << 26
        #expect(Power.canSystemSleep == sysIOKit | 0x270)
        #expect(Power.systemWillSleep == sysIOKit | 0x280)
        #expect(Power.systemWillNotSleep == sysIOKit | 0x290)
        #expect(Power.systemHasPoweredOn == sysIOKit | 0x300)
        #expect(Power.systemWillPowerOn == sysIOKit | 0x320)
    }

    /// Both messages that wait for an answer are acknowledged; only "has
    /// powered on" is a wake; everything else is left alone.
    @Test func eachPowerMessageMapsToOneAction() {
        typealias Recorder = SentryService.HangSystemRecorder
        #expect(Recorder.systemPowerAction(for: Power.canSystemSleep) == .allowPowerChange)
        #expect(Recorder.systemPowerAction(for: Power.systemWillSleep) == .allowPowerChange)
        #expect(Recorder.systemPowerAction(for: Power.systemHasPoweredOn) == .recordWake)
        #expect(Recorder.systemPowerAction(for: Power.systemWillPowerOn) == .ignore)
        #expect(Recorder.systemPowerAction(for: Power.systemWillNotSleep) == .ignore)
        #expect(Recorder.systemPowerAction(for: 0) == .ignore)
    }

    /// Sleep is acknowledged with the notification id IOKit sent, at once,
    /// and records nothing; "will power on" (early, before displays are up)
    /// is not the wake.
    @Test func sleepMessagesAreAcknowledgedAndRecordNoWake() {
        let recorder = SentryService.HangSystemRecorder(launchedAt: now)
        recorder.start(installingSources: false)
        var allowed: [Int] = []

        recorder.handleSystemPowerMessage(Power.canSystemSleep, notificationID: 11, now: now) { allowed.append($0) }
        recorder.handleSystemPowerMessage(Power.systemWillSleep, notificationID: 12, now: now) { allowed.append($0) }
        recorder.handleSystemPowerMessage(Power.systemWillPowerOn, notificationID: 13, now: now) { allowed.append($0) }

        #expect(allowed == [11, 12])
        #expect(recorder.snapshot(now: now, thermalState: .nominal).lastWakeAt == nil)
    }

    /// "Has powered on" records the wake (and acknowledges nothing: it is a
    /// notice, not a question), and the hang context then reports it.
    @Test func poweredOnRecordsTheWake() {
        let recorder = SentryService.HangSystemRecorder(launchedAt: now.addingTimeInterval(-600))
        recorder.start(installingSources: false)
        var allowed: [Int] = []
        let wokeAt = now.addingTimeInterval(-3)

        recorder.handleSystemPowerMessage(Power.systemHasPoweredOn, notificationID: 21, now: wokeAt) { allowed.append($0) }

        #expect(allowed.isEmpty)
        let snapshot = recorder.snapshot(now: now, thermalState: .nominal)
        #expect(snapshot.lastWakeAt == wokeAt)
        #expect(SentryService.hangSystemContext(snapshot).context["seconds_since_wake"] == 3)
    }

    // MARK: - Opt-out: stop clears and stops recording (review round 2)

    /// Before `start()` nothing is kept, and after `stop()` every measurement
    /// is gone and later wake, screen and power events record nothing. The
    /// launch date is the process start, not a measurement, so it stays.
    /// Sleep is still acknowledged: a registered client must always answer.
    @Test func stopClearsTheMeasurementsAndIgnoresLaterEvents() {
        let launched = now.addingTimeInterval(-600)
        let recorder = SentryService.HangSystemRecorder(launchedAt: launched)

        recorder.noteWake(at: now.addingTimeInterval(-1))
        recorder.noteScreenParametersChanged(at: now.addingTimeInterval(-1), screenCount: 4)
        #expect(!recorder.isRecording)
        #expect(recorder.snapshot(now: now, thermalState: .nominal).lastWakeAt == nil,
                "nothing is recorded before start()")

        recorder.start(installingSources: false)
        recorder.noteScreenCount(1)
        recorder.noteScreenParametersChanged(at: now.addingTimeInterval(-20), screenCount: 2)
        recorder.noteWake(at: now.addingTimeInterval(-50))
        #expect(recorder.snapshot(now: now, thermalState: .nominal).lastWakeAt != nil)

        recorder.stop()
        #expect(!recorder.isRecording)
        let cleared = recorder.snapshot(now: now, thermalState: .nominal)
        #expect(cleared == SentryService.HangSystemSnapshot(
            thermalState: .nominal, screenCount: nil, now: now,
            launchedAt: launched, lastScreenChangeAt: nil, lastWakeAt: nil
        ))

        var allowed: [Int] = []
        recorder.noteScreenCount(3)
        recorder.noteScreenParametersChanged(at: now.addingTimeInterval(-5), screenCount: 3)
        recorder.noteWake(at: now.addingTimeInterval(-5))
        recorder.handleSystemPowerMessage(Power.systemHasPoweredOn, notificationID: 31, now: now) { allowed.append($0) }
        recorder.handleSystemPowerMessage(Power.systemWillSleep, notificationID: 32, now: now) { allowed.append($0) }

        #expect(recorder.snapshot(now: now, thermalState: .nominal) == cleared,
                "no wake or screen event may be recorded after the opt-out")
        #expect(SentryService.hangSystemContext(cleared).context == ["seconds_since_launch": 600])
        #expect(allowed == [32], "sleep must still be acknowledged after stop()")
    }

    /// start -> stop -> start: the second start records again, nothing from
    /// before the stop comes back, and repeated calls are harmless.
    @Test func startStopStartRecordsAgainFromNothing() {
        let recorder = SentryService.HangSystemRecorder(launchedAt: now.addingTimeInterval(-600))

        recorder.start(installingSources: false)
        recorder.start(installingSources: false)
        recorder.noteWake(at: now.addingTimeInterval(-500))
        recorder.noteScreenParametersChanged(at: now.addingTimeInterval(-400), screenCount: 3)

        recorder.stop()
        recorder.stop()
        #expect(!recorder.isRecording)

        recorder.start(installingSources: false)
        #expect(recorder.isRecording)
        let restarted = recorder.snapshot(now: now, thermalState: .nominal)
        #expect(restarted.lastWakeAt == nil, "a wake from before the opt-out must not come back")
        #expect(restarted.lastScreenChangeAt == nil)
        #expect(restarted.screenCount == nil)

        recorder.noteWake(at: now.addingTimeInterval(-7))
        recorder.noteScreenParametersChanged(at: now.addingTimeInterval(-9), screenCount: 1)
        let context = SentryService.hangSystemContext(recorder.snapshot(now: now, thermalState: .nominal))
        #expect(context.context == [
            "seconds_since_launch": 600,
            "seconds_since_screen_change_seen_on_main": 9,
            "seconds_since_wake": 7
        ])
        #expect(context.tags["screen_count"] == "1")
    }

    /// Start, stop and notes racing from many threads: no crash, and a final
    /// stop always leaves nothing behind.
    @Test func concurrentStartStopAndNotesEndClearedAfterAFinalStop() {
        let recorder = SentryService.HangSystemRecorder(launchedAt: now)
        DispatchQueue.concurrentPerform(iterations: 2_000) { index in
            switch index % 4 {
            case 0: recorder.start(installingSources: false)
            case 1: recorder.noteWake(at: Date())
            case 2: recorder.noteScreenParametersChanged(at: Date(), screenCount: index)
            default: recorder.stop()
            }
        }
        recorder.stop()
        let snapshot = recorder.snapshot(now: now, thermalState: .nominal)
        #expect(!recorder.isRecording)
        #expect(snapshot.lastWakeAt == nil)
        #expect(snapshot.lastScreenChangeAt == nil)
        #expect(snapshot.screenCount == nil)
    }

    /// The wiring that cannot be called: `initialize(dsn:)` and `shutdown()`
    /// need the Sentry package this target does not link. Source-scraping
    /// (the `ProductionSource` last resort, comment lines removed) pins that
    /// the init path starts the shared recorder before the SDK starts, and
    /// that the opt-out path stops it OUTSIDE the `#if canImport(Sentry)`
    /// guard, so it runs whatever the SDK state.
    @Test func initStartsAndShutdownStopsTheSharedRecorder() throws {
        let lifecycle = "app/macos/hyperwhisper/Utilities/SentryService+Lifecycle.swift"
        let initBody = try ProductionSource.slice(
            of: lifecycle,
            from: "static func initialize(dsn: String?, environment: String? = nil) {",
            to: "SentrySDK.start { options in"
        )
        #expect(initBody.contains("HangSystemRecorder.shared.start()"),
                "initialize(dsn:) must start the hang-context recorder, so a re-enable records again")
        #expect(!initBody.contains("HangSystemRecorder.shared.stop()"))

        let shutdownHead = try ProductionSource.slice(
            of: lifecycle,
            from: "static func shutdown() {",
            to: "#if canImport(Sentry)"
        )
        #expect(shutdownHead.contains("HangSystemRecorder.shared.stop()"),
                "shutdown() must stop the hang-context recorder before the Sentry guard: the opt-out collects nothing new")

        let whole = try ProductionSource.code(of: lifecycle)
        #expect(whole.components(separatedBy: "HangSystemRecorder.shared.start(").count == 2,
                "exactly one start site, in initialize(dsn:)")
        #expect(whole.components(separatedBy: "HangSystemRecorder.shared.stop(").count == 2,
                "exactly one stop site, in shutdown()")
    }
}
