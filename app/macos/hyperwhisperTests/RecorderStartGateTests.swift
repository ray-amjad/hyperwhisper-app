//
//  RecorderStartGateTests.swift
//  hyperwhisperTests
//

import Foundation
import os
import Testing
@testable import HyperWhisper

/// A wedged `coreaudiod` blocked `AVAudioRecorder.record()` for minutes, and every
/// hotkey press queued silently behind it. These pin the three things the gate
/// promises: the caller stops waiting at the deadline, a late result is handed to
/// `discardLate` and never to the caller, and new work is refused while a timed-out
/// call is still blocking the queue.
@Suite(.timeLimit(.minutes(10)))
struct RecorderStartGateTests {

    private struct WorkFailed: Error {}

    /// How long blocked work waits for the test to release it. Only the test's
    /// `release.signal()` should end the block, so this is far past any deadline a
    /// loaded CI runner can miss (#1216), and above the tests' 120 s waits (#2540).
    private static let blockCap: DispatchTimeInterval = .seconds(300)

    private static func makeQueue() -> DispatchQueue {
        DispatchQueue(label: "RecorderStartGateTests.\(UUID().uuidString)")
    }

    /// Wait on a thread of its own, so a blocked semaphore never starves the
    /// cooperative pool that every other suite shares.
    private static func wait(_ semaphore: DispatchSemaphore, seconds: Double = 120) async -> Bool {
        await waitOffThePool(for: semaphore, seconds: seconds)
    }

    /// True once every block already on `queue` has finished. The queue is serial,
    /// so the marker runs only after an abandoned call and its count decrement.
    private static func drain(_ queue: DispatchQueue) async -> Bool {
        let drained = DispatchSemaphore(value: 0)
        queue.async { drained.signal() }
        return await wait(drained)
    }

    @Test func workThatFinishesInTimeReturnsItsValue() async throws {
        let gate = RecorderStartGate(queue: Self.makeQueue(), deadline: { _ in })
        let discarded = OSAllocatedUnfairLock(initialState: false)

        let value = try await gate.run({ 42 }, discardLate: { _ in discarded.withLock { $0 = true } })

        #expect(value == 42)
        #expect(discarded.withLock { $0 } == false)
        #expect(gate.hasAbandonedWork == false)
    }

    @Test func workThatThrowsInTimeRethrowsItsError() async {
        let gate = RecorderStartGate(queue: Self.makeQueue(), deadline: { _ in })

        await #expect(throws: WorkFailed.self) {
            _ = try await gate.run({ () throws -> Int in throw WorkFailed() }, discardLate: { _ in })
        }
        #expect(gate.hasAbandonedWork == false)
    }

    @Test func aDeadlineFiredAfterSuccessDoesNotBlockTheNextStart() async throws {
        let deadline = ManualDeadline()
        let gate = RecorderStartGate(queue: Self.makeQueue(), deadline: deadline.deadline)
        let value = try await gate.run({ 42 }, discardLate: { _ in Issue.record("Discarded a completed start") })
        #expect(value == 42)
        #expect(await deadline.waitUntilArmed())
        deadline.fire()
        #expect(gate.failureIfBlocked() == nil)
    }

    @Test func blockedWorkTimesOutThenItsLateValueIsDiscarded() async throws {
        let queue = Self.makeQueue()
        let gate = RecorderStartGate(queue: queue, deadline: ManualDeadline.immediately)
        let release = DispatchSemaphore(value: 0)
        let discardedValue = OSAllocatedUnfairLock<Int?>(initialState: nil)
        let discardRan = DispatchSemaphore(value: 0)

        do {
            _ = try await gate.run({ () -> Int in
                _ = release.wait(timeout: .now() + Self.blockCap)
                return 7
            }, discardLate: { value in
                discardedValue.withLock { $0 = value }
                discardRan.signal()
            })
            Issue.record("Expected the blocked start to time out")
        } catch AudioError.audioSystemNotResponding {
            // Expected.
        }

        // Returned at the deadline, not when the work finished: the work cannot
        // finish before `release` is signalled below. A wall-clock bound here
        // measured the CI runner's load, not the gate (#1216).
        #expect(gate.hasAbandonedWork)

        release.signal()
        #expect(await Self.wait(discardRan))
        #expect(discardedValue.withLock { $0 } == 7)
        // `discardLate` signals before the gate decrements its count on the queue,
        // so let the queue finish that block before reading the count.
        #expect(await Self.drain(queue))
        #expect(gate.hasAbandonedWork == false)
    }

    @Test func supersededTimeoutDoesNotCountAsAReportedFailure() async throws {
        let queue = Self.makeQueue()
        let gate = RecorderStartGate(queue: queue, deadline: ManualDeadline.immediately)
        let release = DispatchSemaphore(value: 0)
        defer { release.signal() }
        do {
            _ = try await gate.run({
                release.wait(timeout: .now() + Self.blockCap)
            }, discardLate: { _ in }, timeoutError: { $0 })
            Issue.record("Expected timeout")
        } catch is RecorderStartGate.Timeout {
            // SimpleRecorder discards the timeout when a newer generation owns it.
        }
        let first = try #require(gate.failureIfBlocked())
        #expect(first.failures == 1)
    }

    @Test func timeoutThenImmediateRefusalPreservesBothSnapshotsAndReportsRecovery() async throws {
        let queue = Self.makeQueue()
        let deadline = ManualDeadline()
        let gate = RecorderStartGate(queue: queue, deadline: deadline.deadline)
        let release = DispatchSemaphore(value: 0)
        defer { release.signal() }
        let entered = DispatchSemaphore(value: 0)
        let returns = OSAllocatedUnfairLock(initialState: [Int]())
        let start = Task {
            try await gate.run({
                entered.signal()
                _ = release.wait(timeout: .now() + Self.blockCap)
                return 1
            }, discardLate: { _ in }, lateReturn: { ms in
                returns.withLock { $0.append(ms) }
            }, timeoutError: { $0 })
        }
        #expect(await deadline.waitUntilArmed())
        #expect(await Self.wait(entered))
        // Include a known interval in the blocked work before taking either snapshot.
        try await Task.sleep(for: .milliseconds(10))
        deadline.fire()
        let timeout: RecorderStartGate.Failure
        do {
            _ = try await start.value
            Issue.record("Expected timeout")
            return
        } catch let failure as RecorderStartGate.Timeout {
            timeout = gate.propagated(failure)
        }
        let refused = try #require(gate.failureIfBlocked())
        release.signal()
        #expect(await Self.drain(queue))
        #expect(gate.failureIfBlocked() == nil)
        #expect(timeout.metadata["start_gate_outcome"] as? String == "timed_out")
        #expect(timeout.metadata["start_failures_this_launch"] as? Int == 1)
        #expect(refused.metadata["start_gate_outcome"] as? String == "failed_fast_abandoned")
        #expect(refused.metadata["start_failures_this_launch"] as? Int == 2)
        #expect(!SentryService.isRedactedExtraKey("start_gate_outcome"))
        for snapshot in [timeout, refused] {
            #expect(snapshot.metadata["abandoned_call_count"] as? Int == 1)
            #expect((snapshot.metadata["abandoned_age_ms"] as? Int ?? -1) >= 0)
        }
        #expect(timeout.abandoned.oldestAgeMs >= 10)
        #expect(refused.abandoned.oldestAgeMs >= timeout.abandoned.oldestAgeMs)
        let reported = returns.withLock { $0 }
        #expect(reported.count == 1)
        let blockedMs = try #require(reported.first)
        #expect(blockedMs >= 10)
    }

    @Test func blockedWorkThatLaterThrowsIsNotDiscardedButStillClears() async throws {
        let queue = Self.makeQueue()
        let gate = RecorderStartGate(queue: queue, deadline: ManualDeadline.immediately)
        let release = DispatchSemaphore(value: 0)
        let discarded = OSAllocatedUnfairLock(initialState: false)
        let lateReturns = OSAllocatedUnfairLock(initialState: 0)

        await #expect(throws: AudioError.self) {
            _ = try await gate.run({ () throws -> Int in
                _ = release.wait(timeout: .now() + Self.blockCap)
                throw WorkFailed()
            }, discardLate: { _ in discarded.withLock { $0 = true } }, lateReturn: { _ in
                lateReturns.withLock { $0 += 1 }
            })
        }
        #expect(gate.hasAbandonedWork)

        release.signal()
        // The late block runs on the gate's queue; wait for it to finish.
        #expect(await Self.drain(queue))

        #expect(lateReturns.withLock { $0 } == 1)
        #expect(discarded.withLock { $0 } == false)
        #expect(gate.hasAbandonedWork == false)
    }
}
