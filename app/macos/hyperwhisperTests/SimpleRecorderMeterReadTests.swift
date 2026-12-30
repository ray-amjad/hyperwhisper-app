//
//  SimpleRecorderMeterReadTests.swift
//  hyperwhisperTests
//
//  HYPERWHISPER-KB (#1104): `AVAudioRecorder.updateMeters()` waits on an
//  AudioQueue lock that CoreAudio can hold for 10 s or more. The 30 FPS meter
//  poll called it on the main actor, so the app froze mid-recording. These pin
//  the fix: the read runs off the main thread, and a read that blocks is never
//  joined by a second one.
//
//  #1359: `stop()` on the same recorder used to run on the main actor, with
//  nothing ordering it against a read on the meter queue. The stop tests pin
//  that `stop()` now waits behind an in-flight read on the meter queue, and that
//  `stopRecording()` keeps the main thread free and gives up after its deadline.
//
//  #1866: no outcome here rests on a wall-clock race. A loaded macOS runner once
//  stalled the whole test process for ~45 s, and six of these failed on 30 s
//  waits and on a 500 ms stop deadline racing a 100 ms sleep. Every wait for
//  something that MUST happen now waits for the event itself, bounded only by
//  `hangFailsafe`, and the stop deadline is fired by the test (`ManualDeadline`).
//  The short windows left (0.3 s, 0.5 s) only check that something does NOT
//  happen, so a slow machine can make them pass, never fail.
//

import AVFoundation
import Foundation
import os
import Testing
@testable import HyperWhisper

/// How long a wait for something that must happen may run before the test
/// gives up on it as a hang. A failsafe, not a synchronisation device: no
/// assertion depends on it firing, and it is far past any stall a loaded
/// runner has shown (#1866: ~45 s).
private let hangFailsafe: Double = 300

/// A fake meter reader that blocks until the test releases it, and records the
/// thread and the number of reads.
private final class BlockingMeterReader: @unchecked Sendable {
    private struct State {
        var readCount = 0
        var readsInProgress = 0
        var ranOnMainThread: Bool?
    }

    private let blocks: Bool
    private let level: Float
    private let state = OSAllocatedUnfairLock(initialState: State())
    private let entered = DispatchSemaphore(value: 0)
    private let releaseSemaphore = DispatchSemaphore(value: 0)

    init(blocks: Bool = true, level: Float = 0.5) {
        self.blocks = blocks
        self.level = level
    }

    var readCount: Int { state.withLock { $0.readCount } }
    var readsInProgress: Int { state.withLock { $0.readsInProgress } }
    var ranOnMainThread: Bool? { state.withLock { $0.ranOnMainThread } }

    func read() -> Float {
        let onMain = Thread.isMainThread
        state.withLock { current in
            current.readCount += 1
            current.readsInProgress += 1
            current.ranOnMainThread = onMain
        }
        entered.signal()
        if blocks {
            // Only the test's `release()` should end the block (#1216).
            _ = releaseSemaphore.wait(timeout: .now() + hangFailsafe)
        }
        state.withLock { $0.readsInProgress -= 1 }
        return level
    }

    /// True once a read has been entered, or false after `timeout` seconds.
    func waitUntilEntered(timeout: Double = hangFailsafe) async -> Bool {
        await waitOffThePool(for: entered, seconds: timeout)
    }

    func release() {
        releaseSemaphore.signal()
    }
}

/// A fake `stop()` that records when it ran: on which thread, and how many
/// meter reads were still inside the reader at that moment.
private final class RecordingStopper: @unchecked Sendable {
    private struct State {
        var stopCount = 0
        var ranOnMainThread: Bool?
        var readsInProgressAtStop: Int?
    }

    private let reader: BlockingMeterReader
    private let state = OSAllocatedUnfairLock(initialState: State())
    private let stopped = DispatchSemaphore(value: 0)

    init(watching reader: BlockingMeterReader) {
        self.reader = reader
    }

    var stopCount: Int { state.withLock { $0.stopCount } }
    var ranOnMainThread: Bool? { state.withLock { $0.ranOnMainThread } }
    var readsInProgressAtStop: Int? { state.withLock { $0.readsInProgressAtStop } }

    func stop(_ recorder: any LiveAudioRecording) {
        let onMain = Thread.isMainThread
        let inProgress = reader.readsInProgress
        state.withLock { current in
            current.stopCount += 1
            current.ranOnMainThread = onMain
            current.readsInProgressAtStop = inProgress
        }
        stopped.signal()
    }

    /// True once a stop has run, or false after `timeout` seconds.
    func waitUntilStopped(timeout: Double = hangFailsafe) async -> Bool {
        await waitOffThePool(for: stopped, seconds: timeout)
    }
}

/// A stop deadline the test fires by hand, so whether a stop times out never
/// depends on how fast a loaded machine runs the stop against a timer (#1866).
private final class ManualDeadline: @unchecked Sendable {
    private let pending = OSAllocatedUnfairLock<[@Sendable () -> Void]>(initialState: [])
    private let armed = DispatchSemaphore(value: 0)

    /// A deadline that fires as soon as the stop is queued.
    static let immediately: DeadlineGate.Deadline = { fire in fire() }

    var deadline: DeadlineGate.Deadline {
        { [self] fire in
            pending.withLock { $0.append(fire) }
            armed.signal()
        }
    }

    /// True once a stop has queued its work and armed this deadline.
    func waitUntilArmed() async -> Bool {
        await waitOffThePool(for: armed, seconds: hangFailsafe)
    }

    func fire() {
        let fires = pending.withLock { current -> [@Sendable () -> Void] in
            defer { current.removeAll() }
            return current
        }
        for fire in fires { fire() }
    }
}

/// Set from a `Task` and read by the test, both on the main actor.
@MainActor
private final class Flag {
    var isSet = false
}

@Suite(.timeLimit(.minutes(10)))
@MainActor
struct SimpleRecorderMeterReadTests {

    /// A recorder the reader can be handed. Never started, so no microphone and
    /// no file: the same `/dev/null` target the onboarding preview uses.
    private static func makeAVRecorder() throws -> AVAudioRecorder {
        let settings: [String: Any] = [
            AVFormatIDKey: Int(kAudioFormatLinearPCM),
            AVSampleRateKey: 16000.0,
            AVNumberOfChannelsKey: 1,
            AVLinearPCMBitDepthKey: 16,
            AVLinearPCMIsFloatKey: false,
            AVLinearPCMIsBigEndianKey: false
        ]
        return try AVAudioRecorder(url: URL(fileURLWithPath: "/dev/null"), settings: settings)
    }

    private static func makeRecorder(reader: BlockingMeterReader) -> SimpleRecorder {
        let recorder = SimpleRecorder()
        recorder.meterReader = { _ in reader.read() }
        // A never-started recorder: keep the #2411 peak read off its real meter.
        recorder.peakReader = { _ in DeviceAudioRecorder.silentPowerDb }
        return recorder
    }

    /// True once the pending read has come back to the main actor.
    private static func waitUntilReadSettles(_ recorder: SimpleRecorder, seconds: Double = hangFailsafe) async -> Bool {
        let deadline = Date().addingTimeInterval(seconds)
        while recorder.meterReadInFlight {
            if Date() > deadline { return false }
            try? await Task.sleep(nanoseconds: 10_000_000)
        }
        return true
    }

    @Test func blockedMeterReportsOnceAtTwoSecondsAndKeepsTheReadInFlight() async throws {
        let reader = BlockingMeterReader()
        defer { reader.release() }
        let recorder = Self.makeRecorder(reader: reader)
        let reports = OSAllocatedUnfairLock(initialState: 0)
        let reported = DispatchSemaphore(value: 0)
        recorder.onMeterStall = {
            reports.withLock { $0 += 1 }
            reported.signal()
        }
        let avRecorder = try Self.makeAVRecorder()
        let start = DispatchTime.now().uptimeNanoseconds
        recorder.requestMeterRead(from: avRecorder)
        #expect(await reader.waitUntilEntered())
        #expect(await waitOffThePool(for: reported, seconds: hangFailsafe))
        #expect(DispatchTime.now().uptimeNanoseconds - start >= 2_000_000_000)
        recorder.requestMeterRead(from: avRecorder)
        #expect(recorder.meterReadInFlight)
        #expect(reader.readCount == 1)
        reader.release()
        #expect(await Self.waitUntilReadSettles(recorder))
        #expect(reports.withLock { $0 } == 1)
    }

    @Test func finishedReadSilencesItsOwnDeadline() async throws {
        let recorder = Self.makeRecorder(reader: BlockingMeterReader(blocks: false))
        let deadline = ManualDeadline()
        recorder.meterDeadline = deadline.deadline
        recorder.onMeterStall = { Issue.record("A completed meter read reported a stall") }
        recorder.requestMeterRead(from: try Self.makeAVRecorder())
        #expect(await Self.waitUntilReadSettles(recorder))
        deadline.fire()
    }

    @Test func onlyFixedMeterAndLateStopMarkersSurviveBreadcrumbFiltering() throws {
        #expect(SentryService.isMeterStall(category: "audio.meter", message: "meter_read.stalled"))
        #expect(!SentryService.isMeterStall(category: "audio.meter", message: "other"))
        #expect(!SentryService.isMeterStall(category: "other", message: "meter_read.stalled"))
        let filter = try ProductionSource.slice(
            of: "app/macos/hyperwhisper/Utilities/SentryService+Privacy.swift",
            from: "static func sanitize(_ event: Event) -> Event? {",
            to: "var sanitized = event.extra"
        )
        #expect(filter.contains("guard isMeterStall(category: crumb.category, message: crumb.message)"))
        #expect(filter.contains("let clean = Breadcrumb("))
        #expect(filter.contains(#"crumb.data?["stop_returned_after_ms"] as? Int"#))
        #expect(filter.contains(#"clean.data = ["stop_returned_after_ms": elapsed]"#))
        #expect(!filter.contains("clean.data = crumb.data"))
        #expect(filter.contains("event.breadcrumbs = markers"))
    }

    @Test func meterReadRunsOffTheMainThread() async throws {
        let reader = BlockingMeterReader()
        defer { reader.release() }
        let recorder = Self.makeRecorder(reader: reader)

        recorder.requestMeterRead(from: try Self.makeAVRecorder())

        // An inline read would have blocked here until `release()`.
        #expect(await reader.waitUntilEntered())
        #expect(reader.ranOnMainThread == false)
        #expect(recorder.meterReadInFlight)
    }

    @Test func blockedReadDoesNotStartASecondRead() async throws {
        let reader = BlockingMeterReader()
        defer { reader.release() }
        let recorder = Self.makeRecorder(reader: reader)
        let avRecorder = try Self.makeAVRecorder()

        recorder.requestMeterRead(from: avRecorder)
        #expect(await reader.waitUntilEntered())

        // Ticks while the first read is stuck are skipped, not queued.
        for _ in 0..<5 {
            recorder.requestMeterRead(from: avRecorder)
        }
        #expect(await reader.waitUntilEntered(timeout: 0.3) == false)
        #expect(reader.readCount == 1)
        #expect(recorder.meterReadInFlight)

        // Once it returns, the next tick reads again.
        reader.release()
        #expect(await Self.waitUntilReadSettles(recorder))
        recorder.requestMeterRead(from: avRecorder)
        #expect(await reader.waitUntilEntered())
        #expect(reader.readCount == 2)
        #expect(reader.ranOnMainThread == false)
    }

    /// Positive control: with the read's recorder still installed and no stop,
    /// the level IS published. Without this, the drop test below could pass
    /// because nothing is ever published.
    @Test func readThatReturnsWhileStillInstalledPublishesItsLevel() async throws {
        let reader = BlockingMeterReader(level: 0.8)
        defer { reader.release() }
        let recorder = Self.makeRecorder(reader: reader)
        let avRecorder = try Self.makeAVRecorder()
        recorder.installRecorderForTesting(avRecorder)

        recorder.requestMeterRead(from: avRecorder)
        #expect(await reader.waitUntilEntered())
        reader.release()

        #expect(await Self.waitUntilReadSettles(recorder))
        #expect(recorder.audioLevel == 0.8)
    }

    @Test func readThatReturnsAfterStopDoesNotPublishALevel() async throws {
        let reader = BlockingMeterReader(level: 0.8)
        defer { reader.release() }
        let recorder = Self.makeRecorder(reader: reader)
        let avRecorder = try Self.makeAVRecorder()
        recorder.installRecorderForTesting(avRecorder)

        recorder.requestMeterRead(from: avRecorder)
        #expect(await reader.waitUntilEntered())

        // The stop now waits behind the stuck read (#1359); a deadline that fires
        // at once lets it give up so the test can go on while the read is still
        // blocked.
        recorder.stopDeadline = ManualDeadline.immediately
        #expect(await recorder.stopRecording() == .timedOut)
        // `stopRecording()` empties the slot, which alone would drop the level.
        // Put the same recorder back so the identity guard passes: the
        // `startGeneration` bump from the stop is then the only thing that can
        // drop this stale read.
        recorder.installRecorderForTesting(avRecorder)
        reader.release()

        #expect(await Self.waitUntilReadSettles(recorder))
        #expect(recorder.audioLevel == 0)
    }

    // MARK: - #1359: stop() behind the meter read

    @Test func stopDoesNotRunWhileAMeterReadIsInFlight() async throws {
        let reader = BlockingMeterReader()
        defer { reader.release() }
        let stopper = RecordingStopper(watching: reader)
        let recorder = Self.makeRecorder(reader: reader)
        recorder.recorderStopper = { stopper.stop($0) }
        // This test is about ordering, not the deadline: the stop must wait for
        // the read however long the machine takes to get there, so its deadline
        // is never fired. Arming it also tells the test the stop is queued.
        let deadline = ManualDeadline()
        recorder.stopDeadline = deadline.deadline
        let avRecorder = try Self.makeAVRecorder()
        recorder.installRecorderForTesting(avRecorder)

        recorder.requestMeterRead(from: avRecorder)
        #expect(await reader.waitUntilEntered())

        let stop = Task { await recorder.stopRecording() }

        // The stop is on the meter queue behind the stuck read once its deadline
        // is armed (`DeadlineGate.run` queues the work first). It must not run
        // while the read is stuck.
        // `#require`: a manual fire before the stop arms its deadline would be lost.
        try #require(await deadline.waitUntilArmed())
        #expect(await stopper.waitUntilStopped(timeout: 0.5) == false)
        #expect(stopper.stopCount == 0)

        reader.release()
        #expect(await stop.value == .stopped)
        #expect(stopper.stopCount == 1)
        #expect(stopper.readsInProgressAtStop == 0)
        #expect(stopper.ranOnMainThread == false)
    }

    @Test func stopRecordingDoesNotBlockTheMainThreadWhileAReadIsStuck() async throws {
        let reader = BlockingMeterReader()
        defer { reader.release() }
        let stopper = RecordingStopper(watching: reader)
        let recorder = Self.makeRecorder(reader: reader)
        recorder.recorderStopper = { stopper.stop($0) }
        let deadline = ManualDeadline()
        recorder.stopDeadline = deadline.deadline
        let avRecorder = try Self.makeAVRecorder()
        recorder.installRecorderForTesting(avRecorder)

        recorder.requestMeterRead(from: avRecorder)
        #expect(await reader.waitUntilEntered())

        let returned = Flag()
        let stop = Task { () -> RecorderStopOutcome in
            let outcome = await recorder.stopRecording()
            returned.isSet = true
            return outcome
        }

        // The stop has queued itself behind the stuck read and armed its deadline.
        // Nothing can end it yet. This test runs on the main actor: getting back
        // here while the stop is still waiting proves the wait does not hold the
        // main thread.
        // `#require`: a manual fire before the stop arms its deadline would be lost.
        try #require(await deadline.waitUntilArmed())
        #expect(returned.isSet == false)
        #expect(recorder.isRecording == false)
        #expect(recorder.audioLevel == 0)

        // The read is still stuck, so the stop gives up at its deadline instead
        // of waiting for the read.
        deadline.fire()
        #expect(await stop.value == .timedOut)
        let fields = recorder.stopTimeoutMetadata
        #expect(fields["meter_read_in_flight"] as? Bool == true)
        #expect((fields["last_meter_read_age_ms"] as? Int ?? -1) >= 0)
        #expect(fields["input_transport"] as? String == "unknown")
        #expect(fields["input_sample_rate"] as? Double == 0)
        #expect(fields["input_channels"] as? Int == 0)
        #expect(!SentryService.isRedactedExtraKey("input_transport"))
        #expect(returned.isSet)
        #expect(stopper.stopCount == 0)

        // The stop is not abandoned: it runs as soon as the read returns, so the
        // microphone is released then.
        reader.release()
        #expect(await stopper.waitUntilStopped())
        #expect(stopper.readsInProgressAtStop == 0)
        #expect(stopper.ranOnMainThread == false)
    }

    @Test func lateReturnIsReportedOnlyAfterTheStopCompletes() async throws {
        let queue = DispatchQueue(label: "SimpleRecorderMeterReadTests.lateStop")
        let release = DispatchSemaphore(value: 0)
        let returned = DispatchSemaphore(value: 0)
        defer { release.signal() }
        let recorder = try Self.makeAVRecorder()
        let outcome = await SimpleRecorder.stopOnMeterQueue(
            recorder, on: queue, deadline: ManualDeadline.immediately,
            using: { _ in _ = release.wait(timeout: .now() + hangFailsafe) },
            lateReturn: { returned.signal() }
        )
        #expect(outcome == .timedOut)
        #expect(returned.wait(timeout: .now()) == .timedOut)
        release.signal()
        #expect(await waitOffThePool(for: returned, seconds: hangFailsafe))
    }

    @Test func stopReturnedBeforeTimeoutWasRecordedIsNotPending() {
        let history = SimpleRecorder.StopTimeoutHistory()
        let timeout = history.record(returned: { true }, now: 0)
        #expect(timeout["pending_stops"] as? Int == 0)
        #expect(timeout["stop_timeouts_this_launch"] as? Int == 1)
        let next = history.record(returned: { false }, now: 10_000_000)
        #expect(next["prior_stop_still_pending"] as? Bool == false)
        #expect(next["ms_since_last_stop_timeout"] as? Int == 10)
    }

    @Test func stopTimeoutHistoryDistinguishesStackedStopsFromRecovery() {
        let history = SimpleRecorder.StopTimeoutHistory()
        var first = false
        var second = false
        let initial = history.record(returned: { first }, now: 0)
        #expect(initial["prior_stop_still_pending"] as? Bool == false)
        let stacked = history.record(returned: { second }, now: 50_000_000)
        #expect(stacked["prior_stop_still_pending"] as? Bool == true)
        #expect(stacked["pending_stops"] as? Int == 2)
        #expect(stacked["ms_since_last_stop_timeout"] as? Int == 50)
        first = true
        second = true
        let recovered = history.record(returned: { false }, now: 100_000_000)
        #expect(recovered["pending_stops"] as? Int == 1)
        #expect(recovered["stop_timeouts_this_launch"] as? Int == 3)
    }

    @Test func stopWithNoReadInFlightStopsOffTheMainThread() async throws {
        let reader = BlockingMeterReader(blocks: false)
        let stopper = RecordingStopper(watching: reader)
        let recorder = Self.makeRecorder(reader: reader)
        recorder.recorderStopper = { stopper.stop($0) }
        // A deadline nobody fires: on a stalled machine the 5 s production timer
        // could beat the idle queue to the stop (#1866).
        recorder.stopDeadline = ManualDeadline().deadline
        recorder.installRecorderForTesting(try Self.makeAVRecorder())

        #expect(await recorder.stopRecording() == .stopped)
        #expect(stopper.stopCount == 1)
        #expect(stopper.ranOnMainThread == false)
    }

    @Test func stopWithNoRecorderInstalledReturnsAtOnce() async {
        let reader = BlockingMeterReader(blocks: false)
        let stopper = RecordingStopper(watching: reader)
        let recorder = Self.makeRecorder(reader: reader)
        recorder.recorderStopper = { stopper.stop($0) }

        #expect(await recorder.stopRecording() == .stopped)
        #expect(stopper.stopCount == 0)
    }

    /// PR #1767 (Ray, 2026-10-13): a CANCELLED stop that times out keeps its WAV
    /// for `CrashRecoveryManager` and shows the error, like any other timeout. The
    /// cancelled branch deletes the raw file, so the timeout check must run first.
    /// `RecordingLifecycle` needs a live recorder, so the order is read from source.
    @Test func timedOutStopIsHandledBeforeTheCancelledBranchDeletesTheFile() throws {
        let body = try ProductionSource.slice(
            of: "app/macos/hyperwhisper/Managers/AudioRecording/Recording/RecordingLifecycle.swift",
            from: "func stopRecording(cancelled: Bool = false) async",
            to: "if let rawURL = ownedRawURL, let dstURL = ownedFinalURL {"
        )

        let timeoutCheck = try #require(body.range(of: "if recorderStopOutcome == .timedOut {"))
        #expect(body.contains("var metadata = simpleRecorder.stopTimeoutMetadata"))
        #expect(body.contains(#"metadata["default_input_changed"] = defaultInputChanged"#))
        let cancelledBranch = try #require(body.range(of: "if cancelled {"))
        #expect(timeoutCheck.lowerBound < cancelledBranch.lowerBound)
    }

    /// PR #1767 review: a new recording can start while this stop waits up to 5 s
    /// for the recorder. The stop must take its URLs and session row before that
    /// wait, and after it touch only what it took, never the shared fields the new
    /// recording has written by then.
    @Test func stopTakesItsFilesAndSessionBeforeTheRecorderWait() throws {
        let body = try ProductionSource.slice(
            of: "app/macos/hyperwhisper/Managers/AudioRecording/Recording/RecordingLifecycle.swift",
            from: "func stopRecording(cancelled: Bool = false) async",
            to: "private struct ConversionRetryResult {"
        )

        let detach = try #require(body.range(of: "sessionManager.detachCurrentSession()"))
        let wait = try #require(body.range(of: "await simpleRecorder.stopRecording()"))
        #expect(detach.lowerBound < wait.lowerBound)
        let baseline = try #require(body.range(of: "let initialInputGeneration = defaultInputAtStart"))
        let comparison = try #require(body.range(of: "deviceManager.defaultInputGeneration != initialInputGeneration"))
        #expect(baseline.lowerBound < wait.lowerBound)
        #expect(wait.upperBound < comparison.lowerBound)

        let afterWait = String(body[wait.upperBound...])
        for shared in ["self.finalURL", "self.rawURL", " rawURL = nil", "resolveCurrentSession()",
                       "clearCurrentSession()", "deleteCurrentSession()", "currentRecordingSession"] {
            #expect(!afterWait.contains(shared), "stop reads or clears shared state after its wait: \(shared)")
        }
    }

    /// PR #1767 review: the validation-cancel path also shows the timeout error, and
    /// no cancel caller deletes "the current session", which may be a newer recording's.
    @Test func cancelCallersShowTheTimeoutAndLeaveTheCurrentSessionAlone() throws {
        let cancel = try ProductionSource.slice(
            of: "app/macos/hyperwhisper/Managers/AudioRecording/RecordingFlow/RecordingTranscriptionFlow+StartRecording.swift",
            from: "func cancelRecordingWithError(",
            to: "private func armRecordingMaxDurationTimer("
        )
        #expect(cancel.contains("recordingLifecycle.lastStopTimedOut"))
        #expect(cancel.contains("AudioError.recorderStopTimedOut.localizedDescription"))
        #expect(!cancel.contains("deleteCurrentSession()"))

        let userCancel = try ProductionSource.slice(
            of: "app/macos/hyperwhisper/Managers/AudioRecording/RecordingFlow/RecordingTranscriptionFlow+StopRecording.swift",
            from: "wavReadyMs = Int(Date().timeIntervalSince(wavReadyStart) * 1000)",
            to: "let audioURL = result.url!"
        )
        #expect(!userCancel.contains("deleteCurrentSession()"))
    }
}
