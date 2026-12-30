//
//  RecorderStartGate.swift
//  hyperwhisper
//
//  Puts a deadline on the blocking CoreAudio work that starts a recorder.
//

import Foundation
import os

/// Runs blocking recorder-start work on a serial queue, and gives up waiting for it
/// after a deadline.
///
/// **Why this exists:** `AVAudioRecorder(url:settings:)` and `record()` block in
/// `mach_msg` on `coreaudiod`. When the daemon wedges (its IO thread fails to start,
/// `StartIOThread ... Error: 0x3C`), that call has been seen to block for minutes.
/// `SimpleRecorder` already runs it off the main actor, but nothing bounded the wait,
/// and every later hotkey press queued behind the stuck call on the same serial
/// queue. The user saw a shortcut that silently did nothing until the daemon
/// recovered, then a burst of superseded starts.
///
/// **What it does:**
/// - The caller stops waiting after `timeout` and gets
///   `AudioError.audioSystemNotResponding`, so the start fails with a message.
/// - The blocked work cannot be cancelled (CoreAudio offers no way), so it keeps
///   running. When it finally returns, its value goes to `discardLate` instead of
///   to anyone's recorder, so a late recorder never holds the microphone open.
/// - `hasAbandonedWork` stays true until every timed-out call has returned, so a
///   new start can fail at once instead of queueing behind a call already known
///   to be stuck.
///
/// `@unchecked Sendable`: failure counter protected by a lock. `DeadlineGate` owns the
/// lock-guarded attempt state and abandoned count. The deadline protocol lives
/// there, shared with `ClipboardSnapshotReader` (#879), so the two cannot drift.
/// The recorder keeps `.runAnyway`: a start whose caller timed out while it was
/// still queued runs as before, and its recorder goes to `discardLate`.
final class RecorderStartGate: @unchecked Sendable {

    struct Failure: Error {
        enum Outcome: String {
            case timedOut = "timed_out"
            case failedFast = "failed_fast_abandoned"
        }

        let outcome: Outcome
        let abandoned: DeadlineGate.AbandonedWork
        let failures: Int

        var metadata: [String: Any] {
            [
                "start_gate_outcome": outcome.rawValue,
                "abandoned_call_count": abandoned.count,
                "abandoned_age_ms": abandoned.oldestAgeMs,
                "start_failures_this_launch": failures
            ]
        }
    }

    /// The caller decides whether this attempt still owns the recorder.
    struct Timeout: Error {
        let snapshot: DeadlineGate.AbandonedWork
    }

    func propagated(_ timeout: Timeout) -> Failure {
        failure(.timedOut, timeout.snapshot)
    }

    private let gate: DeadlineGate
    private let failureCount = OSAllocatedUnfairLock(initialState: 0)

    private func failure(_ outcome: Failure.Outcome, _ snapshot: DeadlineGate.AbandonedWork) -> Failure {
        let failures = failureCount.withLock { count in
            count += 1
            return count
        }
        return Failure(outcome: outcome, abandoned: snapshot, failures: failures)
    }

    /// Take one snapshot for the refusal and the report, even if the late
    /// call returns before the recording flow handles this error.
    func failureIfBlocked() -> Failure? {
        let snapshot = gate.abandonedWork
        return snapshot.count > 0 ? failure(.failedFast, snapshot) : nil
    }

    convenience init(queue: DispatchQueue, timeout: DispatchTimeInterval) {
        self.init(queue: queue, deadline: DeadlineGate.after(timeout))
    }

    init(queue: DispatchQueue, deadline: @escaping DeadlineGate.Deadline) {
        self.gate = DeadlineGate(queue: queue, deadline: deadline, queuedPastDeadline: .runAnyway)
    }

    /// True while a call that already timed out is still blocked on the queue.
    /// Anything submitted now would wait behind it.
    var hasAbandonedWork: Bool {
        gate.hasAbandonedWork
    }

    /// Run `work` on the queue and return its result, or throw
    /// `AudioError.audioSystemNotResponding` once `timeout` passes.
    ///
    /// - Parameter discardLate: receives the value of a call that succeeded only
    ///   after the caller had stopped waiting. Runs on the queue. A late call
    ///   that throws needs no cleanup here; `work` owns that.
    func run<T>(
        _ work: @escaping () throws -> T,
        discardLate: @escaping (T) -> Void,
        lateReturn: @escaping (Int) -> Void = { _ in },
        timeoutError: (Timeout) -> Error = { _ in AudioError.audioSystemNotResponding }
    ) async throws -> T {
        // Both closures run on the same serial queue. Exclude queueing and cleanup.
        var started: UInt64 = 0
        let outcome = await gate.run({
            started = DispatchTime.now().uptimeNanoseconds
            return Result { try work() }
        }, discardLate: { result in
            lateReturn(Int((DispatchTime.now().uptimeNanoseconds - started) / 1_000_000))
            if case .success(let value) = result {
                discardLate(value)
            }
        })
        switch outcome {
        case .finished(let result):
            return try result.get()
        case .timedOut(let snapshot):
            throw timeoutError(Timeout(snapshot: snapshot))
        }
    }
}
