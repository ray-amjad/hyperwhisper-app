//
//  RecordingIDTests.swift
//  hyperwhisperTests
//
//  One random id per recording, on every request that recording makes to
//  HyperWhisper Cloud until its final text is saved (`RecordingID`).
//
//  The real provider, pipeline, retry controller and store run here; only the
//  URLSession is swapped for one that records headers, so nothing leaves the
//  process. A failed attempt that is retried answers `Retry-After: 0`, so no
//  test sleeps through a backoff.
//

import CoreData
import Foundation
import Testing

@testable import HyperWhisper

// MARK: - A fake HyperWhisper Cloud

private final class RecordingIDBackend: @unchecked Sendable {
    static let shared = RecordingIDBackend()

    struct Request {
        let path: String
        let language: String?
        let recordingID: String?
    }

    private let lock = NSLock()
    private var statuses: [Int] = []
    private var received: [Request] = []
    private var onTranscribe: (() -> Void)?

    /// `statuses` answers the next /transcribe requests in order; then 200.
    func reset(transcribe statuses: [Int] = [], onTranscribe: (() -> Void)? = nil) {
        lock.withLock {
            self.statuses = statuses
            self.onTranscribe = onTranscribe
            received = []
        }
    }

    var requests: [Request] { lock.withLock { received } }
    var ids: [String?] { requests.map(\.recordingID) }

    func answer(_ request: URLRequest) -> (status: Int, body: String) {
        let path = request.url?.path ?? ""
        let query = request.url.flatMap { URLComponents(url: $0, resolvingAgainstBaseURL: false)?.queryItems }
        let isTranscribe = path.hasSuffix("/transcribe")
        let (status, hook) = lock.withLock { () -> (Int, (() -> Void)?) in
            received.append(Request(
                path: path,
                language: query?.first { $0.name == "language" }?.value,
                recordingID: request.value(forHTTPHeaderField: "X-HyperWhisper-Recording-Id")
            ))
            guard isTranscribe else { return (200, nil) }
            return (statuses.isEmpty ? 200 : statuses.removeFirst(), onTranscribe)
        }
        hook?()
        guard status == 200 else { return (status, #"{"error":"scripted"}"#) }
        return (200, isTranscribe ? #"{"text":"raw words","language":"en"}"# : #"{"corrected":"Clean words."}"#)
    }

    static func makeSession() -> URLSession {
        let config = URLSessionConfiguration.ephemeral
        config.protocolClasses = [RecordingIDURLProtocol.self]
        config.timeoutIntervalForRequest = 600
        return URLSession(configuration: config)
    }
}

private final class RecordingIDURLProtocol: URLProtocol {
    override class func canInit(with request: URLRequest) -> Bool { true }
    override class func canonicalRequest(for request: URLRequest) -> URLRequest { request }
    override func stopLoading() {}

    override func startLoading() {
        let answer = RecordingIDBackend.shared.answer(request)
        guard let url = request.url,
              let response = HTTPURLResponse(
                  url: url,
                  statusCode: answer.status,
                  httpVersion: "HTTP/1.1",
                  headerFields: ["Content-Type": "application/json", "Retry-After": "0"]
              ) else {
            client?.urlProtocol(self, didFailWithError: URLError(.badURL))
            return
        }
        client?.urlProtocol(self, didReceive: response, cacheStoragePolicy: .notAllowed)
        client?.urlProtocol(self, didLoad: Data(answer.body.utf8))
        client?.urlProtocolDidFinishLoading(self)
    }
}

// MARK: - Doubles

/// An engine that is not HyperWhisper Cloud; it notes the id its task carries.
private final class IDProbeProvider: TranscriptionProvider, @unchecked Sendable {
    let name = "Probe"
    var isAvailable: Bool { true }
    private(set) var seen: String?

    func transcribe(audioURL: URL, language: String?, mode: Mode?, vocabulary: [Vocabulary]) async throws -> String {
        seen = RecordingID.current
        return "raw words"
    }
}

private final class FailableWriterPersistenceController: PersistenceController {
    private struct ExpectedSaveFailure: Error {}
    var failsSaves = false

    override func saveWriterContext(_ context: NSManagedObjectContext) throws {
        if failsSaves { throw ExpectedSaveFailure() }
        try super.saveWriterContext(context)
    }
}

// MARK: - Tests

@MainActor
@Suite("One recording id per recording", .serialized)
struct RecordingIDTests {

    private let backend = RecordingIDBackend.shared
    private static let modeName = "Recording ID"

    // MARK: Fixtures

    private static func licenseManager(active: Bool = true) -> LicenseManager {
        let manager = LicenseManager(
            networkService: StubLicenseNetwork(storedKey: active ? "fixture-account-key" : nil),
            loadStoredLicenseOnInit: false,
            notificationCenter: NotificationCenter()
        )
        if active { manager.licenseStatus = .active }
        return manager
    }

    private static func creditManager(_ licenseManager: LicenseManager) -> HyperWhisperCloudManager {
        HyperWhisperCloudManager(
            licenseManager: licenseManager,
            transport: { _ in throw URLError(.notConnectedToInternet) }
        )
    }

    private static func cloudProvider() -> HyperWhisperCloudProvider {
        let licenseManager = Self.licenseManager()
        let provider = HyperWhisperCloudProvider(
            licenseManager: licenseManager,
            creditManager: creditManager(licenseManager),
            settingsManager: nil,
            session: RecordingIDBackend.makeSession()
        )
        provider.applicationContext = ApplicationContext.none
        return provider
    }

    private static func pipeline(_ provider: any TranscriptionProvider) -> TranscriptionPipeline {
        let pipeline = TranscriptionPipeline()
        pipeline.providerCoordinator.engineOverrideForTesting = provider
        pipeline.providerCoordinator.selectionOverrideForTesting = { _ in provider }
        return pipeline
    }

    @discardableResult
    private static func mode(_ persistence: PersistenceController, cleanUp: Bool = false) -> Mode {
        let mode = Mode(context: persistence.container.viewContext)
        mode.id = UUID()
        mode.name = modeName
        mode.preset = "hyper"
        mode.model = "cloud"
        mode.language = "en"
        mode.postProcessingMode = cleanUp ? 1 : 0
        mode.postProcessingProvider = cleanUp ? PostProcessingProvider.hyperwhisper.rawValue : nil
        mode.createdDate = Date()
        mode.modifiedDate = Date()
        persistence.save()
        #expect(!mode.objectID.isTemporaryID, "the test mode did not save")
        return mode
    }

    private static func tone() throws -> URL {
        try ToneWAVFixture.write(named: "tone.wav", inFolderPrefixed: "hw-recording-id", seconds: 0.5)
    }

    private static func removeFolder(of url: URL) {
        try? FileManager.default.removeItem(at: url.deletingLastPathComponent())
    }

    /// A failed row, as saved by a dictation whose send failed.
    private static func failedRow(
        _ persistence: PersistenceController,
        audio: URL,
        recordingID: String?
    ) -> Transcript {
        let row = persistence.createProcessingTranscript(duration: 0.5, mode: modeName, audioFilePath: audio.path)
        row.recordingID = recordingID
        row.setValue("failed", forKey: "status")
        persistence.save()
        #expect(!row.hasChanges, "the test row did not save")
        return row
    }

    /// The id the store holds, read on a fresh context.
    nonisolated private static func storedID(_ row: NSManagedObjectID, _ container: NSPersistentContainer) -> String? {
        let context = container.newBackgroundContext()
        return context.performAndWait {
            (try? context.existingObject(with: row) as? Transcript)?.recordingID
        }
    }

    /// A controller on a store file of its own, so a second one can reopen it.
    private static func openStore(at url: URL) throws -> PersistenceController {
        let persistence = PersistenceController(inMemory: true)
        try closeStores(persistence)
        try persistence.container.persistentStoreCoordinator.addPersistentStore(
            ofType: NSSQLiteStoreType, configurationName: nil, at: url, options: nil
        )
        return persistence
    }

    private static func closeStores(_ persistence: PersistenceController) throws {
        let coordinator = persistence.container.persistentStoreCoordinator
        for store in coordinator.persistentStores { try coordinator.remove(store) }
    }

    private static func temporaryFolder() throws -> URL {
        let folder = FileManager.default.temporaryDirectory
            .appendingPathComponent("hw-recording-id-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        return folder
    }

    /// Bounded only as a failsafe: suites run in parallel on a loaded runner.
    private static func eventually(_ condition: () -> Bool) async -> Bool {
        let deadline = Date().addingTimeInterval(180)
        while Date() < deadline {
            if condition() { return true }
            try? await Task.sleep(nanoseconds: 10_000_000)
        }
        return condition()
    }

    // MARK: The id

    @Test func theIDIsARandomLowerCaseUUIDv4() {
        let id = RecordingID.make()
        #expect(id.range(
            of: "^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$",
            options: .regularExpression
        ) != nil, "\(id)")
        #expect(id != RecordingID.make())
        #expect(RecordingID.current == nil)
    }

    @Test func aNewRowGetsAnIDOfItsOwn() async throws {
        let persistence = PersistenceController(inMemory: true)
        let first = persistence.createProcessingTranscript(duration: 1, mode: nil, audioFilePath: "/test/a.wav")
        let second = try #require(await persistence.createProcessingTranscriptInBackground(
            duration: 1, mode: nil, audioFilePath: "/test/b.wav", trimmedAudioPath: nil
        ))
        let failed = try #require(await persistence.createFailedTranscriptInBackground(
            duration: 1, mode: nil, audioFilePath: "/test/c.wav", failedReason: "x", errorText: "x"
        ))

        let container = persistence.container
        let ids = [first.objectID, second, failed].compactMap { Self.storedID($0, container) }
        #expect(Set(ids).count == 3)
        #expect(ids.first != first.id?.uuidString.lowercased(), "never the row's own id")

        // A run that starts again on the same unfinished row keeps its id.
        let again = persistence.createProcessingTranscript(duration: 1, mode: nil, audioFilePath: "/test/a.wav")
        #expect(again.objectID == first.objectID)
        #expect(Self.storedID(again.objectID, container) == ids.first)
    }

    // MARK: What HyperWhisper Cloud receives

    /// Two automatic retries, the clean-up, then the save that stores the text.
    @Test func automaticRetriesAndCleanUpCarryTheSavedID() async throws {
        let persistence = PersistenceController(inMemory: true)
        let mode = Self.mode(persistence, cleanUp: true)
        let audio = try Self.tone()
        defer { Self.removeFolder(of: audio) }
        let row = persistence.createProcessingTranscript(duration: 0.5, mode: mode.name, audioFilePath: audio.path)
        let id = try #require(row.recordingID)
        backend.reset(transcribe: [503, 503])

        let result = try await Self.pipeline(Self.cloudProvider()).transcribeWithDetails(
            audioURL: audio,
            mode: mode,
            applicationContext: ApplicationContext.none,
            recordingID: row.recordingID
        )
        #expect(result.text == "Clean words.")
        #expect(backend.requests.map { $0.path.hasSuffix("/transcribe") } == [true, true, true, false])
        #expect(backend.ids == [id, id, id, id])
        #expect(Self.storedID(row.objectID, persistence.container) == id, "kept until the text is saved")

        persistence.updateTranscriptWithTranscription(row, transcribedText: result.rawText)
        #expect(row.recordingID == nil)
        #expect(Self.storedID(row.objectID, persistence.container) == nil)
    }

    @Test func theBackgroundSaveRetiresTheID() async throws {
        let persistence = PersistenceController(inMemory: true)
        let row = try #require(await persistence.createProcessingTranscriptInBackground(
            duration: 1, mode: nil, audioFilePath: "/test/a.wav", trimmedAudioPath: nil
        ))
        let id = await persistence.recordingIDForSend(of: row)
        #expect(Self.storedID(row, persistence.container) == id)

        await persistence.markTranscriptFailedInBackground(transcriptID: row, failedReason: "cancelled", errorText: "x")
        #expect(await persistence.recordingIDForSend(of: row) == id, "a failure or a cancel keeps it")

        #expect(await persistence.updateTranscriptWithTranscriptionInBackground(transcriptID: row, transcribedText: "words"))
        #expect(Self.storedID(row, persistence.container) == nil)
    }

    /// Reuse the in-process Cloud transport to check that no request starts.
    /// Keep a valid short WAV header, then extend the file sparsely past the cap.
    private static func oversizedAudio() throws -> URL {
        let url = try tone()
        let handle = try FileHandle(forWritingTo: url)
        defer { try? handle.close() }
        try handle.truncate(atOffset: 129 * 1024 * 1024)
        return url
    }

    @Test func historyRetryRefusesAnOversizedUploadBeforeSending() async throws {
        let persistence = PersistenceController(inMemory: true)
        Self.mode(persistence)
        let audio = try Self.oversizedAudio()
        defer { Self.removeFolder(of: audio) }
        let row = Self.failedRow(persistence, audio: audio, recordingID: nil)
        let pipeline = Self.pipeline(Self.cloudProvider())
        let retry = TranscriptionRetryController(transcriptionPipeline: pipeline, persistence: persistence)
        backend.reset()
        await #expect(throws: TranscriptionError.self) { _ = try await retry.retryTranscription(for: row) }
        #expect(row.text?.contains("129 MB") == true)
        #expect(row.text?.contains("128 MB") == true)
        #expect(backend.requests.isEmpty)
    }

    /// The Local API caps inputs separately. A converted upload can be larger.
    @Test func localAPIProviderCallRefusesAnOversizedUploadBeforeSending() async throws {
        let audio = try Self.oversizedAudio()
        defer { Self.removeFolder(of: audio) }
        backend.reset()
        do {
            _ = try await Self.cloudProvider().transcribeDetailed(
                audioURL: audio, language: "en", mode: nil, vocabulary: [], recordingID: RecordingID.make()
            )
            Issue.record("Expected an oversized upload refusal")
        } catch let error as TranscriptionError {
            let (code, message, _) = LocalAPIResponder.mapTranscriptionError(error)
            #expect(code == .invalidRequest)
            #expect(message.contains("128 MB"))
            #expect(message.contains(CloudProvider.hyperwhisper.displayName))
        }
        #expect(backend.requests.isEmpty)
    }

    @Test(arguments: ["azure-mai", "google-chirp"])
    func routedProvidersRefuseAnOversizedUploadBeforeSending(providerHeader: String) async throws {
        let audio = try Self.oversizedAudio()
        defer { Self.removeFolder(of: audio) }
        let licenseManager = Self.licenseManager()
        backend.reset()
        do {
            _ = try await HyperWhisperRoutedTranscription.run(
                session: RecordingIDBackend.makeSession(), providerHeader: providerHeader,
                providerDisplayName: providerHeader, audioURL: audio, language: "en", mode: nil,
                vocabulary: [], licenseManager: licenseManager, creditManager: Self.creditManager(licenseManager)
            )
            Issue.record("Expected an oversized upload refusal")
        } catch let error as TranscriptionError {
            #expect(error.localizedDescription.contains("129 MB"))
            #expect(error.localizedDescription.contains("128 MB"))
        }
        #expect(backend.requests.isEmpty)
    }

    @Test(arguments: ["azure-mai", "google-chirp"])
    func routedProvidersSendTheID(providerHeader: String) async throws {
        let audio = try Self.tone()
        defer { Self.removeFolder(of: audio) }
        let licenseManager = Self.licenseManager()
        let id = RecordingID.make()
        backend.reset(transcribe: [503])

        _ = try await RecordingID.$current.withValue(id) {
            try await HyperWhisperRoutedTranscription.run(
                session: RecordingIDBackend.makeSession(),
                providerHeader: providerHeader,
                providerDisplayName: providerHeader,
                audioURL: audio,
                language: "en",
                mode: nil,
                vocabulary: [],
                licenseManager: licenseManager,
                creditManager: Self.creditManager(licenseManager)
            )
        }
        #expect(backend.ids == [id, id])
    }

    /// Hosted clean-up of a transcript another engine made. Without a recording
    /// (the Local API's /post-process) it sends no id.
    @Test func hostedCleanUpSendsTheIDOnlyForARecording() async throws {
        let persistence = PersistenceController(inMemory: true)
        let mode = Self.mode(persistence, cleanUp: true)
        let licenseManager = Self.licenseManager()
        let processor = AIPostProcessor(settingsManager: SettingsManager.shared)
        processor.licenseManager = licenseManager
        let id = RecordingID.make()
        backend.reset()

        func cleanUp() async throws {
            _ = try await processor.performHyperWhisperCloudPostProcessing(
                text: "raw words",
                mode: mode,
                applicationContext: ApplicationContext.none,
                session: RecordingIDBackend.makeSession()
            )
        }
        try await RecordingID.$current.withValue(id) { try await cleanUp() }
        try await cleanUp()
        #expect(backend.ids == [id, nil])
        #expect(processor.licenseManager === licenseManager)
    }

    /// The pipeline hands one id to the engine and to the clean-up after it. A
    /// call with no History row gets one for that call alone.
    @Test func thePipelineGivesTheEngineAndTheCleanUpOneID() async throws {
        let persistence = PersistenceController(inMemory: true)
        let mode = Self.mode(persistence, cleanUp: true)
        let audio = try Self.tone()
        defer { Self.removeFolder(of: audio) }
        let provider = IDProbeProvider()
        let pipeline = Self.pipeline(provider)
        pipeline.settingsManager = SettingsManager.shared
        #expect(await Self.eventually { pipeline.aiPostProcessor != nil })
        let processor = try #require(pipeline.aiPostProcessor)

        // With no account key the hosted clean-up reports that from inside its
        // own task and sends nothing: the place to read the id it would carry.
        let unlicensed = Self.licenseManager(active: false)
        processor.licenseManager = unlicensed
        var cleanUpIDs: [String?] = []
        processor.onPostProcessingError = { _ in cleanUpIDs.append(RecordingID.current) }

        let id = RecordingID.make()
        _ = try await pipeline.transcribeWithDetails(
            audioURL: audio, mode: mode, applicationContext: ApplicationContext.none, recordingID: id
        )
        #expect(provider.seen == id)
        #expect(cleanUpIDs == [id])

        _ = try await pipeline.transcribeWithDetails(
            audioURL: audio, mode: mode, applicationContext: ApplicationContext.none
        )
        let perCall = try #require(provider.seen)
        #expect(perCall != id)
        #expect(cleanUpIDs == [id, perCall])
        #expect(RecordingID.current == nil)
        #expect(processor.licenseManager === unlicensed)
    }

    /// Two recordings at once on the one provider the router shares.
    @Test func overlappingRecordingsKeepTheirOwnIDs() async throws {
        let audio = try Self.tone()
        defer { Self.removeFolder(of: audio) }
        let provider = Self.cloudProvider()
        let german = RecordingID.make()
        let french = RecordingID.make()
        backend.reset(transcribe: [503, 503])

        func send(_ language: String, _ id: String) -> Task<Void, Error> {
            Task {
                _ = try await provider.transcribeDetailed(
                    audioURL: audio, language: language, mode: nil, vocabulary: [], recordingID: id
                )
            }
        }
        let first = send("de", german)
        let second = send("fr", french)
        try await first.value
        try await second.value

        #expect(backend.requests.count == 4)
        for request in backend.requests {
            #expect(request.recordingID == (request.language == "de" ? german : french))
        }
    }

    /// The id is bound, as it is during any run; own-key vendors and the local
    /// language model still get a request without it.
    @Test func ownKeyAndLocalRequestsNeverCarryTheID() throws {
        let id = RecordingID.make()
        let (params, hosted) = try RecordingID.$current.withValue(id) { () -> (TranscribeParams, HttpRequest) in
            let params = RustCoreMapping.transcribeParams(
                audioPath: "/tmp/tone.wav",
                audioMime: "audio/wav",
                language: "en",
                vocabulary: [],
                apiKey: "fixture",
                model: "whisper-1",
                baseURL: nil,
                shareAnonymousSpeedData: true
            )
            let hosted = try hyperwhisperCloudBuildTranscribeRequest(params: RustCoreMapping.transcribeParams(
                audioPath: "/tmp/tone.wav",
                audioMime: "audio/wav",
                language: "en",
                vocabulary: [],
                baseURL: "https://cloud.example.test",
                licenseKey: "fixture",
                shareAnonymousSpeedData: true
            ))
            return (params, hosted)
        }
        #expect(hosted.headers.contains { $0.name == RecordingID.header && $0.value == id }, "the control")

        var requests = [
            try openaiBuildTranscribeRequest(params: params),
            try groqBuildTranscribeRequest(params: params),
            try deepgramBuildTranscribeRequest(params: params)
        ]
        for provider in [HwLlmProvider.openAi, .anthropic, .localLlama] {
            requests.append(try llmBuildRequest(params: HwLlmParams(
                provider: provider,
                model: "fixture-model",
                apiKey: "fixture",
                systemPrompt: "Clean up.",
                systemInfo: "",
                transcript: "raw words",
                localLlamaPort: 8080,
                recordingId: id
            )))
        }
        for request in requests {
            #expect(!String(describing: request).contains(id), "\(request.url)")
        }
    }

    // MARK: Retry, restart, new recording

    /// The app dies during the first send. The next launch reads the id back
    /// from disk, and every Retry sends it until one succeeds.
    @Test func aRestartAndManualRetriesKeepTheIDUntilTheTextIsSaved() async throws {
        let folder = try Self.temporaryFolder()
        defer { try? FileManager.default.removeItem(at: folder) }
        let storeURL = folder.appendingPathComponent("store.sqlite")
        let audio = try Self.tone()
        defer { Self.removeFolder(of: audio) }
        backend.reset(transcribe: [400, 400])

        let before = try Self.openStore(at: storeURL)
        let firstMode = Self.mode(before)
        let rowID = try #require(await before.createProcessingTranscriptInBackground(
            duration: 0.5, mode: firstMode.name, audioFilePath: audio.path, trimmedAudioPath: nil
        ))
        let id = await before.recordingIDForSend(of: rowID)
        await #expect(throws: (any Error).self) {
            _ = try await Self.pipeline(Self.cloudProvider()).transcribeWithDetails(
                audioURL: audio, mode: firstMode, recordingID: id
            )
        }
        try Self.closeStores(before)

        let after = try Self.openStore(at: storeURL)
        defer { try? Self.closeStores(after) }
        let row = try #require(after.fetchAllTranscripts().first)
        #expect(row.recordingID == id, "saved before the first send")
        row.setValue("failed", forKey: "status")
        after.save()

        let controller = Self.pipeline(Self.cloudProvider())
        let retry = TranscriptionRetryController(transcriptionPipeline: controller, persistence: after)
        await #expect(throws: (any Error).self) { _ = try await retry.retryTranscription(for: row) }
        #expect(Self.storedID(row.objectID, after.container) == id, "a failed retry keeps it")

        _ = try await retry.retryTranscription(for: row)
        #expect(backend.ids == [id, id, id])
        #expect(row.text == "raw words")
        #expect(Self.storedID(row.objectID, after.container) == nil)

        // The finished row, transcribed again on purpose: a new id.
        _ = try await retry.retryTranscription(for: row)
        let fresh = try #require(backend.ids.last ?? nil)
        #expect(fresh != id)
        #expect(Self.storedID(row.objectID, after.container) == nil)
    }

    @Test func anOldRowGetsAnIDSavedBeforeItIsSent() async throws {
        let persistence = PersistenceController(inMemory: true)
        Self.mode(persistence)
        let audio = try Self.tone()
        defer { Self.removeFolder(of: audio) }
        let row = Self.failedRow(persistence, audio: audio, recordingID: nil)
        let rowID = row.objectID
        let container = persistence.container
        let lock = NSLock()
        var storedAtSend: String?
        backend.reset(onTranscribe: {
            let stored = Self.storedID(rowID, container)
            lock.withLock { storedAtSend = stored }
        })

        let pipeline = Self.pipeline(Self.cloudProvider())
        let retry = TranscriptionRetryController(transcriptionPipeline: pipeline, persistence: persistence)
        _ = try await retry.retryTranscription(for: row)

        let sent = try #require(backend.ids.first ?? nil)
        #expect(lock.withLock { storedAtSend } == sent)
        #expect(row.text == "raw words")
    }

    /// "Retry with" makes a new row for the same recording. When either row
    /// gets the text, the recording is done on both.
    @Test func retryWithSendsTheFailedRowsIDAndRetiresItOnBothRows() async throws {
        let persistence = PersistenceController(inMemory: true)
        let mode = Self.mode(persistence)
        let audio = try Self.tone()
        defer { Self.removeFolder(of: audio) }
        let id = RecordingID.make()
        let source = Self.failedRow(persistence, audio: audio, recordingID: id)
        backend.reset()
        let pipeline = Self.pipeline(Self.cloudProvider())
        let handler = TranscriptActionHandler(transcriptionPipeline: pipeline, persistenceController: persistence)

        #expect(await handler.retryTranscription(source, with: mode))
        #expect(await Self.eventually { pipeline.fileJobs.running == nil })
        #expect(backend.ids == [id])
        let rows = persistence.fetchAllTranscripts()
        #expect(rows.count == 2)
        #expect(rows.allSatisfy { $0.recordingID == nil })

        // A row that already has its text is a new transcription each time.
        let finished = try #require(rows.first { $0.objectID != source.objectID })
        #expect(await handler.retryTranscription(finished, with: mode))
        #expect(await Self.eventually { pipeline.fileJobs.running == nil })
        #expect(backend.ids.count == 2)
        #expect(backend.ids.last != .some(id))
        #expect(backend.ids.last != .some(nil))
    }

    // MARK: Failed saves

    /// One invalid pending row makes every save on the view context fail. The
    /// send goes on, and the same object retried still sends the same id.
    @Test func aFailedSaveNeverBlocksTheSendAndKeepsTheID() async throws {
        let persistence = PersistenceController(inMemory: true)
        Self.mode(persistence)
        let audio = try Self.tone()
        defer { Self.removeFolder(of: audio) }
        let row = Self.failedRow(persistence, audio: audio, recordingID: nil)
        backend.reset()
        let pipeline = Self.pipeline(Self.cloudProvider())
        let retry = TranscriptionRetryController(transcriptionPipeline: pipeline, persistence: persistence)

        let viewContext = persistence.container.viewContext
        let invalid = Mode(context: viewContext) // no createdDate: validation fails
        #expect(try await retry.retryTranscription(for: row).rawText == "raw words")
        let id = try #require(backend.ids.first ?? nil)
        #expect(row.hasChanges, "the save was meant to fail")
        #expect(row.recordingID == id)

        _ = try await retry.retryTranscription(for: row)
        #expect(backend.ids == [id, id])

        viewContext.delete(invalid)
        _ = try await retry.retryTranscription(for: row)
        #expect(backend.ids == [id, id, id])
        #expect(Self.storedID(row.objectID, persistence.container) == nil)
    }

    @Test func aFailedBackgroundSaveKeepsTheIDOnTheRow() async throws {
        let persistence = FailableWriterPersistenceController(inMemory: true)
        let row = try #require(await persistence.createFailedTranscriptInBackground(
            duration: 1, mode: nil, audioFilePath: "/test/a.wav", failedReason: "x", errorText: "x"
        ))
        let id = await persistence.recordingIDForSend(of: row)

        persistence.failsSaves = true
        #expect(await persistence.updateTranscriptWithTranscriptionInBackground(transcriptID: row, transcribedText: "words") == false)
        persistence.failsSaves = false
        #expect(await persistence.recordingIDForSend(of: row) == id)
    }

    /// The pending-file Retry when its History row was never saved.
    @Test func aRetryWithNoRowKeepsItsIDInMemoryAndSavesItWithTheFailure() async throws {
        let persistence = PersistenceController(inMemory: true)
        let id = RecordingID.make()
        #expect(await persistence.recordingIDForSend(of: nil, fallback: id) == id)

        let rowID = try #require(await RecordingTranscriptionFlow.savePendingRetryFailure(
            TranscriptionError.transientNetwork(details: "offline"),
            failedRowWrite: nil,
            audioURL: URL(fileURLWithPath: "/test/missing.wav"),
            modeName: Self.modeName,
            recordingID: id,
            persistence: persistence
        ))
        #expect(Self.storedID(rowID, persistence.container) == id)
    }

    // MARK: Store migration

    /// A v31 store with a row in it gains one optional column and nothing else.
    @Test func aV31StoreOpensUnchangedAndItsRowGetsAnIDLater() async throws {
        let old = try Self.model("HyperWhisper_v31")
        let new = try Self.model("HyperWhisper_v32")
        let oldColumns = try #require(old.entitiesByName["Transcript"]).attributesByName.keys
        let newColumns = try #require(new.entitiesByName["Transcript"]).attributesByName
        #expect(Set(newColumns.keys).subtracting(oldColumns) == ["recordingID"])
        #expect(newColumns["recordingID"]?.isOptional == true)
        #expect(PersistenceController(inMemory: true).container.managedObjectModel.entityVersionHashesByName
            == new.entityVersionHashesByName, "v32 is current")

        let folder = try Self.temporaryFolder()
        defer { try? FileManager.default.removeItem(at: folder) }
        let oldURL = folder.appendingPathComponent("v31.sqlite")
        let newURL = folder.appendingPathComponent("v32.sqlite")
        try Self.writeRow(using: old, at: oldURL)

        // The mapping the app's automatic migration infers.
        let mapping = try NSMappingModel.inferredMappingModel(forSourceModel: old, destinationModel: new)
        try NSMigrationManager(sourceModel: old, destinationModel: new).migrateStore(
            from: oldURL, sourceType: NSSQLiteStoreType, options: nil, with: mapping,
            toDestinationURL: newURL, destinationType: NSSQLiteStoreType, destinationOptions: nil
        )

        let persistence = try Self.openStore(at: newURL)
        defer { try? Self.closeStores(persistence) }
        let row = try #require(persistence.fetchAllTranscripts().first)
        #expect(row.text == "an old transcript")
        #expect(row.value(forKey: "status") as? String == "failed")
        #expect(row.recordingID == nil)
        let id = await persistence.recordingIDForSend(of: row.objectID)
        #expect(Self.storedID(row.objectID, persistence.container) == id)
    }

    /// One model version, with plain managed objects: a second model claiming
    /// the `Transcript` class would confuse suites running in parallel (#1653).
    private static func model(_ version: String) throws -> NSManagedObjectModel {
        let url = try #require(Bundle.main.url(
            forResource: version, withExtension: "mom", subdirectory: "HyperWhisper.momd"
        ))
        let model = try #require(NSManagedObjectModel(contentsOf: url))
        model.entities.forEach { $0.managedObjectClassName = "NSManagedObject" }
        return model
    }

    private static func writeRow(using model: NSManagedObjectModel, at url: URL) throws {
        let coordinator = NSPersistentStoreCoordinator(managedObjectModel: model)
        let store = try coordinator.addPersistentStore(
            ofType: NSSQLiteStoreType, configurationName: nil, at: url, options: nil
        )
        let context = NSManagedObjectContext(concurrencyType: .mainQueueConcurrencyType)
        context.persistentStoreCoordinator = coordinator
        let row = NSManagedObject(entity: try #require(model.entitiesByName["Transcript"]), insertInto: context)
        row.setValue(UUID(), forKey: "id")
        row.setValue(Date(), forKey: "date")
        row.setValue("an old transcript", forKey: "text")
        row.setValue("failed", forKey: "status")
        try context.save()
        try coordinator.remove(store)
    }

    // MARK: Privacy

    @Test func theIDIsAbsentFromTheLocalAPIAndABackup() async throws {
        let persistence = PersistenceController(inMemory: true)
        let mode = Self.mode(persistence)
        let row = Self.failedRow(persistence, audio: URL(fileURLWithPath: "/test/a.wav"), recordingID: RecordingID.make())
        row.modeRelationship = mode
        persistence.save()
        let id = try #require(row.recordingID)

        let recordings = try await RecordingsEndpoint.fetchRecordings(
            .init(q: nil, since: nil, until: nil, limit: 10), in: persistence.container
        )
        #expect(recordings.returned == 1)
        let backup = BackupManager.universalBackupDTO(
            settings: nil,
            platformExtensions: nil,
            modes: [BackupMode(from: mode)],
            vocabulary: nil,
            apiKeys: nil,
            licenseKey: nil,
            appVersion: "9.9.9"
        )
        for data in [try JSONEncoder().encode(recordings), try JSONEncoder().encode(backup)] {
            let json = String(decoding: data, as: UTF8.self)
            #expect(!json.contains(id))
            #expect(!json.lowercased().contains("recordingid"))
        }
    }

    /// The failed-request capture attaches headers, and a failed save carries
    /// the whole row in its error.
    @Test func theIDIsAbsentFromSentryHeadersAndSaveDiagnostics() throws {
        let id = RecordingID.make()
        #expect(SentryRedaction.scrubHeaders([RecordingID.header: id]) == [RecordingID.header: "[redacted]"])

        let persistence = PersistenceController(inMemory: true)
        let row = persistence.createProcessingTranscript(duration: 1, mode: nil, audioFilePath: nil, recordingID: id)
        let error = NSError(domain: NSCocoaErrorDomain, code: 1570, userInfo: [
            NSValidationObjectErrorKey: row,
            NSValidationKeyErrorKey: "text"
        ])
        #expect(!CoreDataSaveDiagnostics.summary(for: error).contains(id))
        #expect(!String(describing: CoreDataSaveDiagnostics.metadata(for: error)).contains(id))
        #expect(!String(describing: CoreDataSaveDiagnostics.contextShape(persistence.container.viewContext)).contains(id))
    }

    /// The diagnostics archive holds the unified log, so no line that names the
    /// id may log or report.
    @Test func noLogOrReportLineNamesTheID() throws {
        let app = ProductionSource.url("app/macos/hyperwhisper")
        let sinks = ["AppLogger", "logger.", "SentryService", "print(", "NSLog"]
        for file in try ProductionSource.swiftFiles(under: app) where !file.path.contains("/RustCore/") {
            for line in try ProductionSource.text(of: file).components(separatedBy: "\n")
            where line.lowercased().contains("recordingid") {
                #expect(!sinks.contains { line.contains($0) }, "\(file.lastPathComponent): \(line)")
            }
        }
    }
}
