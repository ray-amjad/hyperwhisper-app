//
//  FileJobAskFirstTests.swift
//  hyperwhisperTests
//
//  Issue #1425: a second Transcribe File (or History Retry with…) silently
//  cancelled the running one, because the pipeline let the latest request win
//  whatever it was. Ray's rules: a second FILE job asks first (Keep Running is
//  the default; "Cancel It and Start" is today's behaviour), and a dictation
//  during a file job runs beside it. Dictation still supersedes dictation.
//
//  These drive the real entry points (`FileTranscriptionFlow.transcribeOpenedFile`,
//  `TranscriptActionHandler.retryTranscription(_:with:)` and
//  `TranscriptionPipeline.transcribeWithDetails`) against a real pipeline whose
//  provider routing is replaced by a provider the test holds and releases.
//

import AVFoundation
import CoreData
import Foundation
import Testing
@testable import HyperWhisper

// MARK: - A provider the test controls

/// Blocks each pass until the test releases it; a cancel ends the pass.
final class HeldTranscriptionProvider: TranscriptionProvider, @unchecked Sendable {
    let name = "Held"
    var isAvailable: Bool { true }
    let supportsConcurrentPasses: Bool

    private let lock = NSLock()
    private var startedNames: [String] = []
    private var cancelledNames: [String] = []
    private var finishedNames: [String] = []
    private var releasedNames: Set<String> = []
    private var stubbornNames: Set<String> = []
    private var staged: String?
    private var modelAtStartByName: [String: String] = [:]

    init(supportsConcurrentPasses: Bool) {
        self.supportsConcurrentPasses = supportsConcurrentPasses
    }

    /// Every pass is keyed by the audio file's name, minus its extension's
    /// copies: an import copies the file under a new name, so the test reads
    /// passes in the order they started.
    var started: [String] { lock.withLock { startedNames } }
    var cancelled: [String] { lock.withLock { cancelledNames } }
    var finished: [String] { lock.withLock { finishedNames } }

    /// What selection staged on this shared instance last, the way
    /// `selectProvider` calls Whisper's `setModel` (#1425 review).
    func stage(_ model: String?) {
        lock.withLock { staged = model }
    }

    /// The staged model each pass started with.
    var modelAtStart: [String: String] { lock.withLock { modelAtStartByName } }

    /// A pass that keeps the engine after a cancel, until released, the way a
    /// pass stuck in a model load does.
    func ignoreCancel(_ name: String) {
        lock.withLock { _ = stubbornNames.insert(name) }
    }

    func release(_ name: String) {
        lock.withLock { _ = releasedNames.insert(name) }
    }

    func releaseAll() {
        lock.withLock { releasedNames.formUnion(startedNames) }
    }

    func transcribe(audioURL: URL, language: String?, mode: Mode?, vocabulary: [Vocabulary]) async throws -> String {
        let name = audioURL.lastPathComponent
        lock.withLock {
            startedNames.append(name)
            modelAtStartByName[name] = staged ?? "nil"
        }
        while !lock.withLock({ releasedNames.contains(name) }) {
            do {
                try await Task.sleep(nanoseconds: 10_000_000)
            } catch {
                guard lock.withLock({ stubbornNames.contains(name) }) else {
                    lock.withLock { cancelledNames.append(name) }
                    throw error
                }
                Thread.sleep(forTimeInterval: 0.01)
            }
        }
        lock.withLock { finishedNames.append(name) }
        return "held words"
    }
}

// MARK: - Helpers

@MainActor
private enum Rig {

    /// Waits up to `seconds` for `condition`. Generous: the full suite runs in
    /// parallel in one process, and an import's first pass can take seconds
    /// to start under that load. Only positive conditions wait here.
    static func eventually(_ seconds: Double = 20, _ condition: () -> Bool) async -> Bool {
        let deadline = Date().addingTimeInterval(seconds)
        while Date() < deadline {
            if condition() { return true }
            try? await Task.sleep(nanoseconds: 10_000_000)
        }
        return condition()
    }

    static func pipeline(_ provider: HeldTranscriptionProvider, answers: [Bool] = []) -> (TranscriptionPipeline, AskLog) {
        let pipeline = TranscriptionPipeline()
        pipeline.providerCoordinator.engineOverrideForTesting = provider
        pipeline.providerCoordinator.selectionOverrideForTesting = { mode in
            provider.stage(mode?.model)
            return provider
        }
        let log = AskLog(answers: answers)
        pipeline.fileJobs.confirmReplace = { log.answer() }
        return (pipeline, log)
    }

    static func mode(_ persistence: PersistenceController, model: String = "base") -> Mode {
        let mode = Mode(context: persistence.container.viewContext)
        mode.id = UUID()
        mode.name = "Test 1425 \(model)"
        mode.model = model
        mode.language = "en"
        mode.postProcessingMode = 0  // off: the held provider's text is the result
        mode.createdDate = Date()
        mode.modifiedDate = Date()
        // Saved, so every row save below succeeds and each row gets a
        // permanent ID the background writer can find.
        persistence.save()
        #expect(!mode.objectID.isTemporaryID, "the test mode did not save")
        return mode
    }

    static func flow(_ pipeline: TranscriptionPipeline, _ persistence: PersistenceController, appState: AppState? = nil) -> FileTranscriptionFlow {
        FileTranscriptionFlow(
            transcriptionPipeline: pipeline,
            settingsManager: nil,
            appState: appState,
            licenseManager: nil,
            persistence: persistence
        )
    }

    /// A short mono tone in its own temporary folder.
    static func toneWAV(_ name: String, seconds: Double = 1.5) throws -> URL {
        try ToneWAVFixture.write(named: name, inFolderPrefixed: "hw-1425", seconds: seconds)
    }

    static func rows(_ persistence: PersistenceController) -> [Transcript] {
        let context = persistence.container.viewContext
        context.refreshAllObjects()
        let request = NSFetchRequest<Transcript>(entityName: "Transcript")
        return (try? context.fetch(request)) ?? []
    }

    /// Every row as the store holds it, read on a fresh context.
    static func describe(_ persistence: PersistenceController) -> String {
        let context = persistence.container.newBackgroundContext()
        return context.performAndWait {
            let request = NSFetchRequest<Transcript>(entityName: "Transcript")
            let rows = (try? context.fetch(request)) ?? []
            return rows.map { row in
                let name = (row.audioFilePath as NSString?)?.lastPathComponent ?? "nil"
                let status = row.value(forKey: "status") as? String ?? "nil"
                let reason = row.value(forKey: "failedReason") as? String ?? "nil"
                return "\(name)=\(status)/\(reason)/\(row.text ?? "nil")"
            }.joined(separator: ", ")
        }
    }

    static func status(_ row: Transcript) -> String? { row.value(forKey: "status") as? String }
    static func reason(_ row: Transcript) -> String? { row.value(forKey: "failedReason") as? String }

    /// Removes the audio an import copied into the recordings folder.
    static func removeCopiedAudio(_ persistence: PersistenceController) {
        for row in rows(persistence) {
            if let path = row.audioFilePath { try? FileManager.default.removeItem(atPath: path) }
        }
    }
}

/// Records each time the busy question is asked, and answers from a script.
@MainActor
final class AskLog {
    private var answers: [Bool]
    private(set) var asked = 0

    init(answers: [Bool]) { self.answers = answers }

    func answer() -> Bool {
        asked += 1
        return answers.isEmpty ? false : answers.removeFirst()
    }
}

// MARK: - The gate itself

@MainActor
@Suite("File-job gate (#1425)", .timeLimit(.minutes(1)))
struct FileJobGateTests {

    @Test func theFirstJobStartsWithoutAsking() async {
        let gate = FileJobGate()
        var asked = 0
        gate.confirmReplace = { asked += 1; return true }
        let ticket = await gate.begin()
        #expect(ticket != nil)
        #expect(asked == 0)
        #expect(gate.running === ticket)
        gate.end(ticket)
        #expect(gate.running == nil)
    }

    @Test func keepRunningStartsNothingAndLeavesTheRunningJob() async throws {
        let gate = FileJobGate()
        gate.confirmReplace = { false }
        let first = try #require(await gate.begin())
        var cancelled = false
        first.onCancel { cancelled = true }
        let second = await gate.begin()
        #expect(second == nil)
        #expect(!cancelled)
        #expect(gate.running === first)
    }

    @Test func cancelItAndStartCancelsTheRunningJob() async throws {
        let gate = FileJobGate()
        gate.confirmReplace = { true }
        let first = try #require(await gate.begin())
        var cancelled = false
        first.onCancel { cancelled = true }
        let second = try #require(await gate.begin())
        #expect(cancelled)
        #expect(first.isCancelled)
        #expect(gate.running === second)
        // The replaced job's own end must not release the new one.
        gate.end(first)
        #expect(gate.running === second)
    }

    @Test func aCancelBeforeTheJobAttachesRunsWhenItAttaches() {
        let ticket = FileJobTicket()
        ticket.cancel()
        var ran = false
        ticket.onCancel { ran = true }
        #expect(ran)
    }

    /// Keep Running is the default (first, Return) button, and the other is
    /// destructive. Read from the source: showing the alert needs a click.
    @Test func keepRunningIsTheDefaultButton() throws {
        let alert = try ProductionSource.slice(
            of: "app/macos/hyperwhisper/Managers/Transcription/Pipeline/TranscriptionJobs.swift",
            from: "static func askToReplaceRunningJob() async -> Bool {",
            to: "final class TranscriptionEngineAccess"
        )
        let keep = try #require(alert.range(of: "\"transcribe.file.busy.keepRunning\".localized"))
        let replace = try #require(alert.range(of: "\"transcribe.file.busy.cancelAndStart\".localized"))
        #expect(keep.lowerBound < replace.lowerBound, "Keep Running must be the first (default) button")
        #expect(alert.contains("replace.hasDestructiveAction = true"))
        #expect(alert.contains("response == .alertSecondButtonReturn"), "only the second button replaces the job")
        #expect(!alert.contains("runModal()"))
    }

    @Test func theAlertStringsExistInEveryLocale() throws {
        let root = ProductionSource.url("app/macos/hyperwhisper/Localizations")
        let locales = try FileManager.default.contentsOfDirectory(atPath: root.path).filter { $0.hasSuffix(".lproj") }
        #expect(locales.count >= 40)
        for locale in locales {
            let table = try String(contentsOf: root.appendingPathComponent("\(locale)/Localizable.strings"), encoding: .utf8)
            for key in ["transcribe.file.busy.title", "transcribe.file.busy.message",
                        "transcribe.file.busy.keepRunning", "transcribe.file.busy.cancelAndStart"] {
                #expect(table.contains("\"\(key)\" = \""), "\(locale) lacks \(key)")
            }
        }
        #expect("transcribe.file.busy.keepRunning".localized != "transcribe.file.busy.keepRunning")
    }
}

// MARK: - The engine access

@MainActor
@Suite("Engine access by job kind (#1425)", .timeLimit(.minutes(1)))
struct TranscriptionEngineAccessTests {
    private let key = ObjectIdentifier(NSObject())

    @Test func theSameKindPassesStraightThrough() async throws {
        let access = TranscriptionEngineAccess()
        try await access.acquire(key, for: .dictation)
        try await access.acquire(key, for: .dictation)
        #expect(access.holders(of: .dictation, on: key) == 2)
        access.release(key, for: .dictation)
        access.release(key, for: .dictation)
        #expect(access.holders(of: .dictation, on: key) == 0)
    }

    @Test func theOtherKindWaitsAndIsLetInOnRelease() async throws {
        let access = TranscriptionEngineAccess()
        try await access.acquire(key, for: .fileJob)
        var granted = false
        let waiter = Task { @MainActor in
            try await access.acquire(key, for: .dictation)
            granted = true
        }
        #expect(await Rig.eventually { access.waiterCount(on: key) == 1 })
        #expect(!granted)
        access.release(key, for: .fileJob)
        try await waiter.value
        #expect(granted)
        #expect(access.holders(of: .dictation, on: key) == 1)
    }

    @Test func aCancelledWaiterLeavesTheQueueHoldingNothing() async throws {
        let access = TranscriptionEngineAccess()
        try await access.acquire(key, for: .fileJob)
        let waiter = Task { @MainActor in try await access.acquire(key, for: .dictation) }
        #expect(await Rig.eventually { access.waiterCount(on: key) == 1 })
        waiter.cancel()
        await #expect(throws: CancellationError.self) { try await waiter.value }
        #expect(access.waiterCount(on: key) == 0)
        #expect(access.holders(of: .dictation, on: key) == 0)
    }
}

// MARK: - The real entry points

@MainActor
@Suite("A second file job asks first; a dictation runs beside a file job (#1425)", .serialized, .timeLimit(.minutes(1)))
struct FileJobAskFirstTests {

    /// Starts a Transcribe File (the Open With entry point, no picker) and
    /// waits until its pass is on the engine.
    private func startImport(
        _ flow: FileTranscriptionFlow,
        _ file: URL,
        _ mode: Mode,
        provider: HeldTranscriptionProvider,
        passes: Int
    ) async -> Task<Void, Never> {
        let task = Task { @MainActor in await flow.transcribeOpenedFile(file, mode: mode) }
        #expect(await Rig.eventually { provider.started.count == passes }, "the import's pass never started")
        return task
    }

    @Test func fileThenFileKeepRunningLeavesNoRowAndTheFirstFinishes() async throws {
        let provider = HeldTranscriptionProvider(supportsConcurrentPasses: true)
        let (pipeline, asks) = Rig.pipeline(provider, answers: [false])
        let persistence = PersistenceController(inMemory: true)
        defer { Rig.removeCopiedAudio(persistence) }
        let mode = Rig.mode(persistence)
        let first = try Rig.toneWAV("first.wav")
        let second = try Rig.toneWAV("second.wav")

        let running = await startImport(Rig.flow(pipeline, persistence), first, mode, provider: provider, passes: 1)
        #expect(provider.started.count == 1)
        #expect(Rig.rows(persistence).count == 1)

        // Keep Running: returns at once, nothing new on disk or in History.
        await Rig.flow(pipeline, persistence).transcribeOpenedFile(second, mode: mode)
        #expect(asks.asked == 1)
        #expect(provider.started.count == 1)
        #expect(provider.cancelled.isEmpty, "Keep Running must not touch the running job")
        #expect(Rig.rows(persistence).count == 1, "Keep Running must leave no junk row")

        provider.releaseAll()
        await running.value
        let row = try #require(Rig.rows(persistence).first)
        #expect(Rig.status(row) == "completed")
        #expect(pipeline.fileJobs.running == nil)
    }

    @Test func fileThenFileCancelItAndStartReplacesTheFirst() async throws {
        let provider = HeldTranscriptionProvider(supportsConcurrentPasses: true)
        let (pipeline, asks) = Rig.pipeline(provider, answers: [true])
        let persistence = PersistenceController(inMemory: true)
        defer { Rig.removeCopiedAudio(persistence) }
        let mode = Rig.mode(persistence)
        let first = try Rig.toneWAV("first.wav")
        let second = try Rig.toneWAV("second.wav")

        let firstFlow = Rig.flow(pipeline, persistence)
        let running = await startImport(firstFlow, first, mode, provider: provider, passes: 1)
        let firstPass = try #require(provider.started.first)
        #expect(firstFlow.processingTranscriptID != nil, "the first import's row exists")

        let replacing = await startImport(Rig.flow(pipeline, persistence), second, mode, provider: provider, passes: 2)
        #expect(asks.asked == 1)
        #expect(await Rig.eventually { provider.cancelled == [firstPass] }, "the first job is cancelled")
        await running.value
        #expect(provider.started.count == 2, "the second job runs")

        // The replaced import resolved its row through its own cancel.
        #expect(firstFlow.processingTranscriptID == nil)
        let failedWrite = try #require(firstFlow.pendingFailureWrite, "the cancel wrote no failed row")
        await failedWrite.value
        let afterCancel = Rig.describe(persistence)

        provider.releaseAll()
        await replacing.value
        let statuses = Rig.rows(persistence).map { Rig.status($0) ?? "nil" }.sorted()
        #expect(statuses == ["completed", "failed"], "after cancel: \(afterCancel) | at end: \(Rig.describe(persistence))")
        let failed = try #require(Rig.rows(persistence).first { Rig.status($0) == "failed" })
        #expect(Rig.reason(failed) == "cancelled")
    }

    @Test func retryWithDuringAFileJobAsksFirst() async throws {
        let provider = HeldTranscriptionProvider(supportsConcurrentPasses: true)
        let (pipeline, asks) = Rig.pipeline(provider, answers: [false, true])
        let persistence = PersistenceController(inMemory: true)
        defer { Rig.removeCopiedAudio(persistence) }
        let mode = Rig.mode(persistence)
        let first = try Rig.toneWAV("first.wav")
        let retryAudio = try Rig.toneWAV("retry-source.wav")
        let source = persistence.createProcessingTranscript(duration: 1.5, mode: mode.name, audioFilePath: retryAudio.path)
        source.setValue("failed", forKey: "status")
        persistence.save()
        let handler = TranscriptActionHandler(transcriptionPipeline: pipeline, persistenceController: persistence)
        let folder = retryAudio.deletingLastPathComponent()

        let running = await startImport(Rig.flow(pipeline, persistence), first, mode, provider: provider, passes: 1)
        let rowsBefore = Rig.rows(persistence).count

        // Keep Running: no copy of the audio, no new row, nothing cancelled.
        let kept = await handler.retryTranscription(source, with: mode)
        #expect(!kept)
        #expect(asks.asked == 1)
        #expect(try FileManager.default.contentsOfDirectory(atPath: folder.path).count == 1, "no audio copied")
        #expect(Rig.rows(persistence).count == rowsBefore, "no junk row")
        #expect(provider.cancelled.isEmpty)

        // Cancel It and Start: the import is cancelled, the retry runs.
        let started = await handler.retryTranscription(source, with: mode)
        #expect(started)
        #expect(asks.asked == 2)
        #expect(await Rig.eventually { provider.started.count == 2 && provider.cancelled.count == 1 })
        await running.value

        provider.releaseAll()
        #expect(await Rig.eventually {
            Rig.rows(persistence).contains { Rig.status($0) == "completed" && $0.objectID != source.objectID }
        })
        #expect(await Rig.eventually { pipeline.fileJobs.running == nil })
    }

    @Test func aFileJobDuringRetryWithAsksFirst() async throws {
        let provider = HeldTranscriptionProvider(supportsConcurrentPasses: true)
        let (pipeline, asks) = Rig.pipeline(provider, answers: [false])
        let persistence = PersistenceController(inMemory: true)
        defer { Rig.removeCopiedAudio(persistence) }
        let mode = Rig.mode(persistence)
        let retryAudio = try Rig.toneWAV("retry-source.wav")
        let source = persistence.createProcessingTranscript(duration: 1.5, mode: mode.name, audioFilePath: retryAudio.path)
        source.setValue("failed", forKey: "status")
        persistence.save()
        let handler = TranscriptActionHandler(transcriptionPipeline: pipeline, persistenceController: persistence)

        #expect(await handler.retryTranscription(source, with: mode))
        #expect(await Rig.eventually { provider.started.count == 1 })
        let rowsBefore = Rig.rows(persistence).count

        await Rig.flow(pipeline, persistence).transcribeOpenedFile(try Rig.toneWAV("file.wav"), mode: mode)
        #expect(asks.asked == 1)
        #expect(provider.started.count == 1)
        #expect(provider.cancelled.isEmpty)
        #expect(Rig.rows(persistence).count == rowsBefore)

        provider.releaseAll()
        #expect(await Rig.eventually { pipeline.fileJobs.running == nil })
    }

    /// A row with a mode, at the given state, for a plain Retry.
    private func retryRow(
        _ persistence: PersistenceController,
        _ mode: Mode,
        status: String,
        reason: String?,
        text: String
    ) throws -> Transcript {
        let audio = try Rig.toneWAV("retry-source.wav")
        let row = persistence.createProcessingTranscript(duration: 1.5, mode: mode.name, audioFilePath: audio.path)
        row.modeRelationship = mode
        row.setValue(status, forKey: "status")
        row.setValue(reason, forKey: "failedReason")
        row.text = text
        persistence.save()
        return row
    }

    /// Review R2: a plain Retry a newer file job replaces puts its row back as
    /// it was, instead of writing "Transcription cancelled" over the row's
    /// earlier text and Reason.
    @Test func aReplacedPlainRetryLeavesItsRowAsItWas() async throws {
        let provider = HeldTranscriptionProvider(supportsConcurrentPasses: true)
        let (pipeline, asks) = Rig.pipeline(provider, answers: [true])
        let persistence = PersistenceController(inMemory: true)
        defer { Rig.removeCopiedAudio(persistence) }
        let mode = Rig.mode(persistence)
        let reason = "the engine could not decode the audio"
        let text = "Transcription failed: \(reason)"
        let row = try retryRow(persistence, mode, status: "failed", reason: reason, text: text)
        let handler = TranscriptActionHandler(transcriptionPipeline: pipeline, persistenceController: persistence)

        let retry = Task { @MainActor in await handler.retryTranscriptionOutcome(row) }
        #expect(await Rig.eventually { provider.started.count == 1 }, "the retry's pass never started")
        #expect(Rig.status(row) == "processing")

        let replacing = await startImport(Rig.flow(pipeline, persistence), try Rig.toneWAV("file.wav"), mode, provider: provider, passes: 2)
        #expect(asks.asked == 1)
        #expect(await retry.value == .replacedByNewerJob)
        #expect(handler.lastError == nil)

        #expect(Rig.status(row) == "failed")
        #expect(Rig.reason(row) == reason)
        #expect(row.text == text)
        #expect((row.value(forKey: "retryCount") as? Int16 ?? 0) == 0)
        #expect(row.value(forKey: "lastRetryDate") == nil)

        provider.releaseAll()
        await replacing.value
    }

    /// Review R2: a completed row's retry, replaced by a newer file job, keeps
    /// the completed transcript. Driven through the pipeline's own Retry under
    /// a file-job ticket, as the handler runs it.
    @Test func aReplacedRetryOfACompletedRowKeepsItsTranscript() async throws {
        let provider = HeldTranscriptionProvider(supportsConcurrentPasses: true)
        let (pipeline, asks) = Rig.pipeline(provider, answers: [true])
        let persistence = PersistenceController(inMemory: true)
        defer { Rig.removeCopiedAudio(persistence) }
        let mode = Rig.mode(persistence)
        let text = "The good transcript the user already has."
        let row = try retryRow(persistence, mode, status: "completed", reason: nil, text: text)

        let ticket = try #require(await pipeline.fileJobs.begin())
        let retry = Task { @MainActor in try await pipeline.retryTranscription(for: row) }
        ticket.onCancel { retry.cancel() }
        #expect(await Rig.eventually { provider.started.count == 1 }, "the retry's pass never started")
        #expect(Rig.status(row) == "processing")

        let replacing = await startImport(Rig.flow(pipeline, persistence), try Rig.toneWAV("file.wav"), mode, provider: provider, passes: 2)
        #expect(asks.asked == 1)
        await #expect(throws: CancellationError.self) { _ = try await retry.value }
        pipeline.fileJobs.end(ticket)

        #expect(Rig.status(row) == "completed")
        #expect(Rig.reason(row) == nil)
        #expect(row.text == text)
        #expect((row.value(forKey: "retryCount") as? Int16 ?? 0) == 0)

        provider.releaseAll()
        await replacing.value
    }

    @Test(arguments: [true, false])
    func aDictationDuringAFileJobCancelsNeither(engineRunsBoth: Bool) async throws {
        let provider = HeldTranscriptionProvider(supportsConcurrentPasses: engineRunsBoth)
        let (pipeline, asks) = Rig.pipeline(provider)
        let persistence = PersistenceController(inMemory: true)
        defer { Rig.removeCopiedAudio(persistence) }
        let mode = Rig.mode(persistence)
        let appState = AppState()
        let flow = Rig.flow(pipeline, persistence, appState: appState)

        let fileJob = await startImport(flow, try Rig.toneWAV("file.wav"), mode, provider: provider, passes: 1)
        let filePass = try #require(provider.started.first)

        // The recording flow's stop runs exactly this call, with the default kind.
        let dictationAudio = try Rig.toneWAV("dictation.wav")
        let dictation = Task { @MainActor in
            try await pipeline.transcribeWithDetails(audioURL: dictationAudio, mode: mode)
        }

        if engineRunsBoth {
            #expect(await Rig.eventually { provider.started.contains("dictation.wav") })
            provider.release("dictation.wav")
            let result = try await dictation.value
            #expect(result.rawText == "held words")
            #expect(provider.cancelled.isEmpty, "the dictation must not cancel the file job")
            #expect(pipeline.state.isActiveRun, "the file job still runs, so the pipeline still reads busy")
            #expect(!ModePreparationGate.allowsPreparation(during: pipeline.state))
            provider.release(filePass)
        } else {
            // One pass at a time: the dictation waits for the file job.
            try await Task.sleep(nanoseconds: 300_000_000)
            #expect(!provider.started.contains("dictation.wav"))
            provider.release(filePass)
            #expect(await Rig.eventually { provider.started.contains("dictation.wav") })
            provider.release("dictation.wav")
            _ = try await dictation.value
        }

        await fileJob.value
        #expect(provider.cancelled.isEmpty, "neither job was cancelled")
        #expect(provider.finished.count == 2)
        #expect(asks.asked == 0, "a dictation never asks")
        #expect(Rig.status(try #require(Rig.rows(persistence).first)) == "completed")
        #expect(await Rig.eventually { pipeline.state == .idle })
    }

    /// #1394 path 3: History's Retry with… runs as a file job, so it never
    /// cancels an in-flight pending-file retry, which runs as a dictation. No
    /// cancel means the retry's catch never writes "Error: …cancelled".
    @Test(arguments: [true, false])
    func aHistoryRetryWithLeavesADictationRunning(engineRunsBoth: Bool) async throws {
        let provider = HeldTranscriptionProvider(supportsConcurrentPasses: engineRunsBoth)
        let (pipeline, asks) = Rig.pipeline(provider)
        let persistence = PersistenceController(inMemory: true)
        defer { Rig.removeCopiedAudio(persistence) }
        let mode = Rig.mode(persistence)

        // The pending-file retry runs exactly this call, with the default kind.
        let pendingAudio = try Rig.toneWAV("pending-retry.wav")
        let pendingRetry = Task { @MainActor in
            try await pipeline.transcribeWithDetails(audioURL: pendingAudio, mode: mode)
        }
        #expect(await Rig.eventually { provider.started.contains("pending-retry.wav") })

        let retryAudio = try Rig.toneWAV("retry-source.wav")
        let source = persistence.createProcessingTranscript(duration: 1.5, mode: mode.name, audioFilePath: retryAudio.path)
        source.setValue("failed", forKey: "status")
        persistence.save()
        let handler = TranscriptActionHandler(transcriptionPipeline: pipeline, persistenceController: persistence)
        #expect(await handler.retryTranscription(source, with: mode))

        if engineRunsBoth {
            #expect(await Rig.eventually { provider.started.count == 2 }, "the History retry never started")
        } else {
            // One pass at a time: the History retry queues for the engine.
            // Queued means it is past its own same-kind cancel step, so the
            // asserts below see whatever it would have cancelled.
            let engine = TranscriptionEngineAccess.key(for: provider)
            #expect(await Rig.eventually { pipeline.engineAccess.waiterCount(on: engine) == 1 },
                    "the History retry never queued for the engine")
            #expect(provider.started.count == 1)
        }
        #expect(provider.cancelled.isEmpty, "the History retry cancelled the pending retry")
        #expect(pipeline.runningTasks[.dictation] != nil, "the pending retry still runs")

        provider.release("pending-retry.wav")
        let result = try await pendingRetry.value
        #expect(result.rawText == "held words")
        #expect(await Rig.eventually { provider.started.count == 2 })
        provider.releaseAll()
        #expect(await Rig.eventually { pipeline.fileJobs.running == nil })
        #expect(provider.cancelled.isEmpty, "neither run was cancelled")
        #expect(asks.asked == 0, "no file job was running to ask about")
    }

    /// #1394 path 3, the plain History Retry (`TranscriptionRetryController`).
    @Test func aHistoryRetryLeavesADictationRunning() async throws {
        let provider = HeldTranscriptionProvider(supportsConcurrentPasses: true)
        let (pipeline, asks) = Rig.pipeline(provider)
        let persistence = PersistenceController(inMemory: true)
        defer { Rig.removeCopiedAudio(persistence) }
        let mode = Rig.mode(persistence)

        let pendingAudio = try Rig.toneWAV("pending-retry.wav")
        let pendingRetry = Task { @MainActor in
            try await pipeline.transcribeWithDetails(audioURL: pendingAudio, mode: mode)
        }
        #expect(await Rig.eventually { provider.started.contains("pending-retry.wav") })

        let reason = "the engine could not decode the audio"
        let row = try retryRow(persistence, mode, status: "failed", reason: reason, text: "Transcription failed: \(reason)")
        let handler = TranscriptActionHandler(transcriptionPipeline: pipeline, persistenceController: persistence)
        let retry = Task { @MainActor in await handler.retryTranscriptionOutcome(row) }
        #expect(await Rig.eventually { provider.started.count == 2 }, "the History retry never started")
        #expect(provider.cancelled.isEmpty, "the History retry cancelled the pending retry")
        #expect(pipeline.runningTasks[.dictation] != nil, "the pending retry still runs")

        provider.releaseAll()
        let result = try await pendingRetry.value
        #expect(result.rawText == "held words")
        _ = await retry.value
        #expect(provider.cancelled.isEmpty, "neither run was cancelled")
        #expect(asks.asked == 0)
    }

    @Test func aDictationStillSupersedesADictation() async throws {
        let provider = HeldTranscriptionProvider(supportsConcurrentPasses: false)
        let (pipeline, _) = Rig.pipeline(provider)
        let persistence = PersistenceController(inMemory: true)
        let mode = Rig.mode(persistence)
        let firstAudio = try Rig.toneWAV("first-dictation.wav")
        let secondAudio = try Rig.toneWAV("second-dictation.wav")

        let first = Task { @MainActor in
            try await pipeline.transcribeWithDetails(audioURL: firstAudio, mode: mode)
        }
        #expect(await Rig.eventually { provider.started.contains("first-dictation.wav") })
        let second = Task { @MainActor in
            try await pipeline.transcribeWithDetails(audioURL: secondAudio, mode: mode)
        }
        #expect(await Rig.eventually { provider.cancelled.contains("first-dictation.wav") })
        await #expect(throws: (any Error).self) { try await first.value }

        #expect(await Rig.eventually { provider.started.contains("second-dictation.wav") })
        provider.release("second-dictation.wav")
        _ = try await second.value
        #expect(provider.finished == ["second-dictation.wav"])
        #expect(pipeline.state == .idle)
    }

    @Test(arguments: [false, true])
    func cancelledPendingRetryDiscardsALateResult(deleteInHistory: Bool) async throws {
        let provider = HeldTranscriptionProvider(supportsConcurrentPasses: true)
        let (pipeline, _) = Rig.pipeline(provider)
        let persistence = PersistenceController(inMemory: true)
        let mode = Rig.mode(persistence)
        let audio = try Rig.toneWAV("pending.wav")
        defer { try? FileManager.default.removeItem(at: audio.deletingLastPathComponent()) }
        provider.ignoreCancel(audio.lastPathComponent)
        let appState = AppState()
        appState.pendingRetryAudioPath = audio.path
        let lifecycle = RecordingLifecycle(
            simpleRecorder: SimpleRecorder(), audioFileConverter: AudioFileConverter(),
            deviceManager: AudioDeviceManager(registerNotificationListeners: false), sessionManager: RecordingSessionManager(),
            audioSessionManager: AudioSessionManager.shared
        )
        let flow = RecordingTranscriptionFlow(
            recordingLifecycle: lifecycle, autoPasteHandler: AutoPasteHandler(),
            powerActivityManager: PowerActivityManager(), permissionManager: MicrophonePermissionManager()
        )
        flow.transcriptionPipeline = pipeline
        flow.appState = appState
        flow.setActiveSessionMode(id: try #require(mode.id).uuidString, name: "Test")
        flow.retryPendingFile(persistence: persistence)
        defer {
            provider.releaseAll()
            AccessibilityHelper.shared.endRecordingSession()
        }
        let retry = try #require(flow.toggleTask)
        try #require(await Rig.eventually { provider.started.contains(audio.lastPathComponent) })
        let pass = try #require(pipeline.runningTasks[.dictation])

        if deleteInHistory {
            let row = persistence.createProcessingTranscript(duration: 1.5, audioFilePath: audio.path)
            persistence.deleteTranscripts([row])
            #expect(retry.isCancelled)
            #expect(!appState.showRecordingDialog)
        } else {
            flow.toggleRecordingWithTranscription(stopOnly: true, trigger: .uiButton)
            appState.showRecordingDialog = false
        }
        #expect(pass.isCancelled)
        #expect(pipeline.runningTasks[.dictation] == nil)
        provider.releaseAll()
        await retry.value

        #expect(provider.finished == [audio.lastPathComponent])
        #expect(appState.recordingState == .idle)
        #expect(!appState.showRecordingDialog)
        #expect(appState.lastTranscription.isEmpty)
        #expect(appState.pendingRetryAudioPath == (deleteInHistory ? nil : audio.path))
        #expect(appState.pendingRetriesRunning == 0)
        #expect(flow.activePendingRetry == nil)
        #expect(Rig.rows(persistence).isEmpty)
    }

    @Test func theDictationCancelLeavesAFileJobRunning() async throws {
        let provider = HeldTranscriptionProvider(supportsConcurrentPasses: true)
        let (pipeline, _) = Rig.pipeline(provider)
        let persistence = PersistenceController(inMemory: true)
        defer { Rig.removeCopiedAudio(persistence) }
        let mode = Rig.mode(persistence)

        let fileJob = await startImport(Rig.flow(pipeline, persistence), try Rig.toneWAV("file.wav"), mode, provider: provider, passes: 1)
        let dictationAudio = try Rig.toneWAV("dictation.wav")
        let dictation = Task { @MainActor in
            try await pipeline.transcribeWithDetails(audioURL: dictationAudio, mode: mode)
        }
        #expect(await Rig.eventually { provider.started.count == 2 })

        // The recording dialog's and the cancel shortcut's cancel.
        pipeline.cancelTranscription(.dictation)
        await #expect(throws: (any Error).self) { try await dictation.value }
        #expect(provider.cancelled == ["dictation.wav"])
        #expect(pipeline.runningTasks[.fileJob] != nil, "the file job still runs")

        provider.releaseAll()
        await fileJob.value
        #expect(Rig.status(try #require(Rig.rows(persistence).first)) == "completed")
    }

    /// Review round 1 (#1425): selecting a provider stages per-call state on
    /// the shared engine (Whisper `setModel`). A file job that staged its
    /// model and then waited behind a dictation had it overwritten by the next
    /// dictation's staging, and ran on the dictation's model. The run now
    /// takes the engine first and stages only once it holds it.
    @Test func aWaitingFileJobRunsOnItsOwnModel() async throws {
        let provider = HeldTranscriptionProvider(supportsConcurrentPasses: false)
        let (pipeline, _) = Rig.pipeline(provider)
        let persistence = PersistenceController(inMemory: true)
        let dictationMode = Rig.mode(persistence, model: "base")
        let fileMode = Rig.mode(persistence, model: "large-v3")
        let firstDictation = try Rig.toneWAV("d1.wav")
        let secondDictation = try Rig.toneWAV("d2.wav")
        let file = try Rig.toneWAV("f.wav")
        let engine = TranscriptionEngineAccess.key(for: provider)

        // D holds the engine, and keeps it through D2's supersede.
        provider.ignoreCancel("d1.wav")
        let d1 = Task { @MainActor in try await pipeline.transcribeWithDetails(audioURL: firstDictation, mode: dictationMode) }
        #expect(await Rig.eventually { provider.started.contains("d1.wav") })

        // F (large-v3) waits for the engine.
        let f = Task { @MainActor in
            try await pipeline.transcribeWithDetails(audioURL: file, mode: fileMode, jobKind: .fileJob)
        }
        #expect(await Rig.eventually { pipeline.engineAccess.waiterCount(on: engine) == 1 })

        // D2 (base) supersedes D and stages base while F still waits.
        let d2 = Task { @MainActor in try await pipeline.transcribeWithDetails(audioURL: secondDictation, mode: dictationMode) }
        #expect(await Rig.eventually { provider.started.contains("d2.wav") })
        #expect(!provider.started.contains("f.wav"), "F must wait while a dictation holds the engine")

        provider.release("d1.wav")
        provider.release("d2.wav")
        _ = try? await d1.value
        _ = try await d2.value

        #expect(await Rig.eventually { provider.started.contains("f.wav") })
        #expect(provider.modelAtStart["f.wav"] == "large-v3", "F ran on \(provider.modelAtStart["f.wav"] ?? "nil")")
        #expect(provider.modelAtStart["d2.wav"] == "base")
        provider.release("f.wav")
        _ = try await f.value
    }

    /// A dictation that takes `recordingState` while a file job runs keeps it:
    /// the file job's end must not reset it under the dictation.
    @Test func theFileJobLeavesADictationsRecordingStateAlone() async throws {
        let provider = HeldTranscriptionProvider(supportsConcurrentPasses: true)
        let (pipeline, _) = Rig.pipeline(provider)
        let persistence = PersistenceController(inMemory: true)
        defer { Rig.removeCopiedAudio(persistence) }
        let mode = Rig.mode(persistence)
        let appState = AppState()
        appState.recordingState = .idle

        let fileJob = await startImport(Rig.flow(pipeline, persistence, appState: appState), try Rig.toneWAV("file.wav"), mode, provider: provider, passes: 1)
        #expect(appState.recordingState == .transcribing)

        // A dictation starts: the toggle begins a session and records.
        _ = appState.beginTranscriptionSession()
        appState.recordingState = .recording

        provider.releaseAll()
        await fileJob.value
        #expect(appState.recordingState == .recording, "the file job reset the dictation's state")
    }
}
