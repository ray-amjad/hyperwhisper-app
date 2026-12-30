//
//  DeadlineGateTests.swift
//  hyperwhisperTests
//
//  `DeadlineGate` is shared by `RecorderStartGate` and `ClipboardSnapshotReader`
//  (#879). Their own suites cover the shared protocol; this pins the one policy
//  that differs between them: work whose caller timed out while it was still
//  queued.
//

import Foundation
import os
import Testing
@testable import HyperWhisper

@Suite(.timeLimit(.minutes(10)))
struct DeadlineGateTests {

    /// Only the test's `release.signal()` should end a block; the cap sits above
    /// the tests' 120 s waits, so a stalled runner never ends one early (#2540).
    private static let blockCap: DispatchTimeInterval = .seconds(300)

    private static func drain(_ queue: DispatchQueue) async -> Bool {
        let drained = DispatchSemaphore(value: 0)
        queue.async { drained.signal() }
        return await waitOffThePool(for: drained, seconds: 120)
    }

    @Test func aQueuedTimeoutHasNoBlockedAgeUntilWorkEnters() async throws {
        let queue = DispatchQueue(label: "DeadlineGateTests.queued")
        let gate = DeadlineGate(queue: queue, deadline: ManualDeadline.immediately, queuedPastDeadline: .runAnyway)
        let release = DispatchSemaphore(value: 0)
        let entered = DispatchSemaphore(value: 0)
        let finish = DispatchSemaphore(value: 0)
        defer { release.signal(); finish.signal() }
        queue.async { _ = release.wait(timeout: .now() + Self.blockCap) }
        let outcome = await gate.run({
            entered.signal()
            _ = finish.wait(timeout: .now() + Self.blockCap)
        }, discardLate: { _ in })
        guard case .timedOut(let queued) = outcome else {
            Issue.record("Expected timeout while queued")
            return
        }
        #expect(queued.count == 1)
        #expect(queued.oldestAgeMs == 0)
        release.signal()
        #expect(await waitOffThePool(for: entered, seconds: 120))
        try await Task.sleep(for: .milliseconds(10))
        #expect(gate.abandonedWork.oldestAgeMs >= 10)
    }

    /// Blocks the queue past the deadline with a first call, then queues a second
    /// call that also times out before it reaches the front. Returns whether the
    /// second call's work ran and whether its value reached `discardLate`.
    private static func queuedCallPastDeadline(
        policy: DeadlineGate.QueuedPastDeadline
    ) async -> (ran: Bool, discarded: Bool) {
        let queue = DispatchQueue(label: "DeadlineGateTests.\(UUID().uuidString)")
        let deadline = ManualDeadline()
        let gate = DeadlineGate(queue: queue, deadline: deadline.deadline, queuedPastDeadline: policy)
        let release = DispatchSemaphore(value: 0)
        let ran = OSAllocatedUnfairLock(initialState: false)
        let discarded = OSAllocatedUnfairLock(initialState: false)

        let started = DispatchSemaphore(value: 0)
        let first = Task {
            await gate.run({ () -> Int in
                started.signal()
                _ = release.wait(timeout: .now() + blockCap)
                return 1
            }, discardLate: { _ in })
        }
        // The second call must queue BEHIND the blocked first one.
        #expect(await waitOffThePool(for: started, seconds: 120))
        let second = Task {
            await gate.run({ () -> Int in
                ran.withLock { $0 = true }
                return 2
            }, discardLate: { _ in discarded.withLock { $0 = true } })
        }

        // Each call arms its deadline after enqueueing. Even .skip must run
        // the first call, so fire only once it has entered and both have armed.
        #expect(await deadline.waitUntilArmed())
        #expect(await deadline.waitUntilArmed())
        deadline.fire()
        let firstOutcome = await first.value
        let secondOutcome = await second.value
        if case .finished = firstOutcome { Issue.record("Expected the blocked call to time out") }
        if case .finished = secondOutcome { Issue.record("Expected the queued call to time out") }

        release.signal()
        #expect(await drain(queue))
        #expect(gate.hasAbandonedWork == false)
        return (ran.withLock { $0 }, discarded.withLock { $0 })
    }

    /// The recorder's policy: unchanged from before the gate was shared.
    @Test func runAnywayRunsQueuedWorkAndDiscardsItsValue() async {
        let result = await Self.queuedCallPastDeadline(policy: .runAnyway)
        #expect(result.ran)
        #expect(result.discarded)
    }

    /// The clipboard reader's policy: a queued read whose caller gave up never runs.
    @Test func skipNeverRunsQueuedWork() async {
        let result = await Self.queuedCallPastDeadline(policy: .skip)
        #expect(result.ran == false)
        #expect(result.discarded == false)
    }
}
