//
//  DeadlineGate.swift
//  hyperwhisper
//
//  Runs blocking work on a serial queue and stops waiting for it at a deadline.
//

import Foundation
import os

/// Runs blocking work on a serial queue, and gives up waiting for it after a
/// deadline. The ONE implementation of that protocol: `RecorderStartGate`
/// (CoreAudio recorder start) and `ClipboardSnapshotReader` (#879, pasteboard
/// read) are thin wrappers around it, so a fix to the race or timing logic
/// here reaches both.
///
/// - The caller stops waiting when the deadline fires (`timeout` after the call
///   starts, unless a test injects its own `Deadline`) and gets `.timedOut`.
/// - Blocking work cannot be cancelled, so it keeps running. When it finally
///   returns, its value goes to `discardLate` instead of to the caller.
/// - `hasAbandonedWork` stays true until every timed-out call has left the
///   queue, so a wrapper can refuse new work at once instead of queueing it
///   behind a call already known to be stuck.
/// - `queuedPastDeadline` decides what happens to work whose caller timed out
///   before the work even reached the front of the queue: `.runAnyway` runs it
///   (and hands its value to `discardLate`), `.skip` never runs it.
///
/// `@unchecked Sendable`: abandoned call times are protected by a lock.
final class DeadlineGate: @unchecked Sendable {

    enum Outcome<T> {
        case finished(T)
        case timedOut(AbandonedWork)
    }

    struct AbandonedWork: Sendable {
        let count: Int
        let oldestAgeMs: Int

        fileprivate init(starts: [UInt64]) {
            count = starts.count
            oldestAgeMs = starts.min().map { Int((DispatchTime.now().uptimeNanoseconds - $0) / 1_000_000) } ?? 0
        }
    }

    /// What to do with work whose caller already timed out while it was still
    /// waiting on the queue.
    enum QueuedPastDeadline: Sendable {
        /// Run it anyway; a success goes to `discardLate`.
        case runAnyway
        /// Do not run it. `discardLate` is not called.
        case skip
    }

    private enum AttemptState: Sendable {
        case pending
        case finished
        case timedOut
    }

    /// Arms one call's deadline: calls `fire` once the caller should stop
    /// waiting. Production uses `after(_:)`. Test seam (#1866): a test passes
    /// one it fires by hand, so its outcome does not depend on how fast a loaded
    /// machine schedules a timer against the work.
    typealias Deadline = @Sendable (_ fire: @escaping @Sendable () -> Void) -> Void

    /// A deadline that fires `timeout` from the moment the call starts.
    static func after(_ timeout: DispatchTimeInterval) -> Deadline {
        { fire in
            DispatchQueue.global(qos: .userInitiated).asyncAfter(deadline: .now() + timeout, execute: fire)
        }
    }

    private let queue: DispatchQueue
    private let deadline: Deadline
    private let queuedPastDeadline: QueuedPastDeadline

    /// Timed-out calls whose block has not left `queue` yet.
    private let abandonedStarts = OSAllocatedUnfairLock(initialState: [UInt64]())

    convenience init(queue: DispatchQueue, timeout: DispatchTimeInterval, queuedPastDeadline: QueuedPastDeadline) {
        self.init(queue: queue, deadline: DeadlineGate.after(timeout), queuedPastDeadline: queuedPastDeadline)
    }

    init(queue: DispatchQueue, deadline: @escaping Deadline, queuedPastDeadline: QueuedPastDeadline) {
        self.queue = queue
        self.deadline = deadline
        self.queuedPastDeadline = queuedPastDeadline
    }

    /// True while a call that already timed out is still on the queue.
    /// Anything submitted now would wait behind it.
    var hasAbandonedWork: Bool {
        abandonedStarts.withLock { !$0.isEmpty }
    }

    var abandonedWork: AbandonedWork {
        abandonedStarts.withLock { AbandonedWork(starts: $0) }
    }

    private func removeAbandoned(start: UInt64) {
        abandonedStarts.withLock { starts in
            if let index = starts.firstIndex(of: start) { starts.remove(at: index) }
        }
    }

    /// Run `work` on the queue and return `.finished` with its value, or
    /// `.timedOut` once the deadline fires.
    ///
    /// - Parameter discardLate: receives the value of a call that finished only
    ///   after the caller had stopped waiting. Runs on the queue, before the
    ///   abandoned count goes down.
    func run<T>(
        _ work: @escaping () -> T,
        discardLate: @escaping (T) -> Void
    ) async -> Outcome<T> {
        await withCheckedContinuation { (continuation: CheckedContinuation<Outcome<T>, Never>) in
            let start = DispatchTime.now().uptimeNanoseconds
            // The attempt state and abandoned starts change in one critical section,
            // so the queue can never see `.timedOut` before the count went up. That
            // is why this is a lock and not the usual `ManagedAtomic<Bool>` guard.
            let state = OSAllocatedUnfairLock(initialState: AttemptState.pending)

            queue.async {
                // `.timedOut` is terminal, so a check here cannot race the timer
                // into a double resume: the timer already resumed the caller.
                if self.queuedPastDeadline == .skip, state.withLock({ $0 == .timedOut }) {
                    self.removeAbandoned(start: start)
                    return
                }

                let value = work()
                let arrivedLate = state.withLock { current -> Bool in
                    if current == .timedOut { return true }
                    current = .finished
                    return false
                }

                guard arrivedLate else {
                    continuation.resume(returning: .finished(value))
                    return
                }

                discardLate(value)
                self.removeAbandoned(start: start)
            }

            deadline {
                let snapshot = state.withLock { current -> AbandonedWork? in
                    guard current == .pending else { return nil }
                    current = .timedOut
                    return self.abandonedStarts.withLock { starts in
                        starts.append(start)
                        return AbandonedWork(starts: starts)
                    }
                }
                if let snapshot {
                    continuation.resume(returning: .timedOut(snapshot))
                }
            }
        }
    }
}
