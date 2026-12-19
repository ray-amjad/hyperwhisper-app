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
            "seconds_since_screen_change": 4,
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
        #expect(result.context["seconds_since_screen_change"] == 0)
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
            "seconds_since_launch", "seconds_since_screen_change", "seconds_since_wake"
        ])
        #expect(SentryService.hangSystemContextKey == "hang_system")
    }

    // MARK: - The recorder

    /// The recorder copies what the observers noted, and nothing before they
    /// fire. A fresh instance, so the shared one the app uses is untouched.
    @Test func theRecorderReportsWhatWasNoted() {
        let launched = now.addingTimeInterval(-600)
        let recorder = SentryService.HangSystemRecorder(launchedAt: launched)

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
            "seconds_since_screen_change": 20,
            "seconds_since_wake": 50
        ])
    }

    /// With no injected launch date the recorder uses the process start, which
    /// is in the past and not in the far past.
    @Test func theDefaultLaunchDateIsThisProcessStart() {
        let recorder = SentryService.HangSystemRecorder()
        let age = Date().timeIntervalSince(recorder.launchedAt)
        #expect(age >= 0)
        #expect(age < 24 * 3_600)
    }
}
