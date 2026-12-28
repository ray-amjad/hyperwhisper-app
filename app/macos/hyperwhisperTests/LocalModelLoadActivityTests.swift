//
//  LocalModelLoadActivityTests.swift
//  hyperwhisperTests
//
//  The "Loading model…" seam: the cold-load ledger a local provider reports
//  into, and the recording dialog's choice between "Loading model…" and
//  "Transcribing…".
//

import Combine
import Foundation
import Testing
@testable import HyperWhisper

/// Counts `onChange` calls from the ledger, from any thread.
private final class ChangeCounter: @unchecked Sendable {
    private let lock = NSLock()
    private var value = 0
    func bump() { lock.lock(); value += 1; lock.unlock() }
    var count: Int { lock.lock(); defer { lock.unlock() }; return value }
}

/// Every test builds its OWN ledger: `.shared` is the running app's.
struct LocalModelLoadActivityTests {

    @Test func aLedgerWithNoLoadIsNotLoading() {
        let activity = LocalModelLoadActivity()
        #expect(activity.isLoading == false)
    }

    @Test func aLoadIsInFlightFromBeginUntilEnd() {
        let changes = ChangeCounter()
        let activity = LocalModelLoadActivity { changes.bump() }

        let token = activity.begin(modelId: "stt.parakeet")
        #expect(activity.isLoading)
        #expect(changes.count == 1)

        activity.end(token)
        #expect(activity.isLoading == false)
        #expect(changes.count == 2)
    }

    /// Two overlapping loads: the first to finish must not clear the second.
    @Test func overlappingLoadsStayLoadingUntilTheLastEnds() {
        let activity = LocalModelLoadActivity()

        let first = activity.begin(modelId: "stt.parakeet")
        let second = activity.begin(modelId: "stt.parakeet")
        #expect(first != second)

        activity.end(first)
        #expect(activity.isLoading)

        activity.end(second)
        #expect(activity.isLoading == false)
    }

    /// A duplicated end names no in-flight load: it is ignored and does not
    /// close somebody else's load or fire a change.
    @Test func aDuplicatedEndIsIgnored() {
        let changes = ChangeCounter()
        let activity = LocalModelLoadActivity { changes.bump() }

        let first = activity.begin(modelId: "stt.parakeet")
        activity.end(first)
        let second = activity.begin(modelId: "stt.parakeet")
        let changesBefore = changes.count

        activity.end(first)
        #expect(activity.isLoading)
        #expect(changes.count == changesBefore)

        activity.end(second)
        #expect(activity.isLoading == false)
    }

    @MainActor
    @Test func theMainActorMirrorPublishesOnlyRealChanges() {
        let status = LocalModelLoadStatus()
        var published = 0
        let subscription = status.objectWillChange.sink { published += 1 }
        defer { subscription.cancel() }

        status.update(isLoading: false)
        #expect(published == 0)

        status.update(isLoading: true)
        #expect(status.isLoading)
        #expect(published == 1)

        status.update(isLoading: true)
        #expect(published == 1)
    }
}

struct RecordingDialogLoadingStatusTests {

    @Test func aTranscriptionWaitingOnAModelLoadSaysLoadingModel() {
        let status = RecordingDialogLoadingStatus.resolve(isRetrying: false, isPostProcessing: false, isModelLoading: true)
        #expect(status == .loadingModel)
        #expect(status.localizationKey == "recording.loading.model")
    }

    @Test func onceTheModelIsResidentItSaysTranscribing() {
        let status = RecordingDialogLoadingStatus.resolve(isRetrying: false, isPostProcessing: false, isModelLoading: false)
        #expect(status == .transcribing)
        #expect(status.localizationKey == "recording.loading.transcribing")
    }

    /// A load only matters while waiting on the transcription itself.
    @Test func retryingAndPostProcessingOutrankAModelLoad() {
        #expect(RecordingDialogLoadingStatus.resolve(isRetrying: true, isPostProcessing: false, isModelLoading: true) == .retrying)
        #expect(RecordingDialogLoadingStatus.resolve(isRetrying: false, isPostProcessing: true, isModelLoading: true) == .postProcessing)
        #expect(RecordingDialogLoadingStatus.resolve(isRetrying: true, isPostProcessing: true, isModelLoading: false) == .retrying)
    }

    /// Every locale the app ships carries the new key exactly once, beside the
    /// "Transcribing…" it replaces.
    @Test func everyLocaleCarriesTheLoadingModelString() throws {
        let locales = try ProductionSource.localeDirectories()
        #expect(locales.count == 40)

        for locale in locales {
            let lines = try ProductionSource.localizableLines(of: locale)
            guard let line = ProductionSource.onlyLine(forKey: "recording.loading.model", in: lines, locale: locale) else { continue }
            #expect(!line.contains("%"), "\(locale.lastPathComponent): \(line)")
            #expect(line.contains("…"), "\(locale.lastPathComponent): \(line)")
        }
    }
}
