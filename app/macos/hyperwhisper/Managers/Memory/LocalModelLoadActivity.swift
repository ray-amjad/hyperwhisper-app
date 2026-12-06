//
//  LocalModelLoadActivity.swift
//  hyperwhisper
//
//  Which local speech models are cold-loading right now, so the recording
//  dialog can say "Loading model…" instead of "Transcribing…" while a
//  dictation waits on one.
//
//  A cold load (Parakeet is ~700 MB) can take many seconds — e.g. after a
//  memory-pressure sweep freed the runtime. The hotkey-down prewarm starts it,
//  but a short dictation ends long before it finishes, and the transcription
//  then queues behind it. Without this the dialog reads "Transcribing…" for the
//  whole wait, which looks like a hung transcription.
//
//  The ledger is synchronous and lock-guarded, not an actor and not
//  `@MainActor`, on purpose: a provider's runtime actor must be able to record
//  the start of a load in the same synchronous section that publishes its load
//  task. An `await` there would be an actor-reentrancy window in which a second
//  caller misses the in-flight task and starts a duplicate ~700 MB load.
//
//  Opt-in per provider: call `begin(modelId:)` right before a cold load starts
//  and `end(_:)` exactly once when it finishes (success, failure or
//  cancellation). Parakeet is the only caller today.
//

import Combine
import Foundation
import os

final class LocalModelLoadActivity: @unchecked Sendable {

    static let shared: LocalModelLoadActivity = LocalModelLoadActivity {
        Task { @MainActor in
            // Re-read on the main actor rather than carry a value across the
            // hop: changes from two threads can land here out of order, and
            // the last one to run must still publish the current truth.
            LocalModelLoadStatus.shared.update(isLoading: LocalModelLoadActivity.shared.isLoading)
        }
    }

    /// Names one cold load, so its `end` cannot close somebody else's.
    struct Token: Sendable, Hashable {
        let modelId: String
        let serial: UInt64
    }

    private struct State {
        var inFlight: Set<Token> = []
        var nextSerial: UInt64 = 1
    }

    private let state = OSAllocatedUnfairLock(initialState: State())
    private let onChange: @Sendable () -> Void

    /// `onChange` runs (outside the lock) after every `begin` and every
    /// matched `end`. Production mirrors `isLoading` into
    /// `LocalModelLoadStatus` on the main actor; tests pass their own.
    init(onChange: @escaping @Sendable () -> Void = {}) {
        self.onChange = onChange
    }

    /// True while at least one cold load is in flight.
    var isLoading: Bool {
        state.withLock { !$0.inFlight.isEmpty }
    }

    /// Record that a cold load of `modelId` is starting. Synchronous, so a
    /// runtime actor can call it without opening a reentrancy window.
    func begin(modelId: String) -> Token {
        let token = state.withLock { s -> Token in
            let token = Token(modelId: modelId, serial: s.nextSerial)
            s.nextSerial &+= 1
            s.inFlight.insert(token)
            return token
        }
        onChange()
        return token
    }

    /// Record that the load `token` names has finished. A token that is not
    /// in flight (a duplicated end) is ignored.
    func end(_ token: Token) {
        let removed = state.withLock { $0.inFlight.remove(token) != nil }
        guard removed else { return }
        onChange()
    }
}

/// The main-actor mirror of `LocalModelLoadActivity.shared`, for SwiftUI.
@MainActor
final class LocalModelLoadStatus: ObservableObject {
    static let shared = LocalModelLoadStatus()

    @Published private(set) var isLoading = false

    func update(isLoading: Bool) {
        // Publish only a real change, so a begin/end pair that leaves the
        // answer the same does not re-render the dialog.
        if self.isLoading != isLoading {
            self.isLoading = isLoading
        }
    }
}

/// What the recording dialog's loading overlay says on the non-streaming path.
/// Pure, so the precedence is testable without a view.
enum RecordingDialogLoadingStatus: Equatable {
    case retrying
    case postProcessing
    case loadingModel
    case transcribing

    /// Retrying and post-processing outrank a model load: a load only matters
    /// while the dialog is waiting on the transcription itself.
    static func resolve(isRetrying: Bool, isPostProcessing: Bool, isModelLoading: Bool) -> RecordingDialogLoadingStatus {
        if isRetrying { return .retrying }
        if isPostProcessing { return .postProcessing }
        if isModelLoading { return .loadingModel }
        return .transcribing
    }

    var localizationKey: String {
        switch self {
        case .retrying: return "recording.loading.retrying"
        case .postProcessing: return "recording.loading.postprocessing"
        case .loadingModel: return "recording.loading.model"
        case .transcribing: return "recording.loading.transcribing"
        }
    }
}
