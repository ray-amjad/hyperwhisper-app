//
//  CohereTranscribeTests.swift
//  hyperwhisperTests
//
//  Cohere Transcribe 2 (Nano and 2B) on macOS, through FluidAudio's CoreML
//  exports. Pins the ids, the language rule, the trimmed download, the
//  routing helpers and the Local API mapping (Cohere is a model of the
//  `parakeet` engine there, as on Windows and Linux).
//

import Foundation
import Testing
import FluidAudio
@testable import HyperWhisper

@MainActor
struct CohereTranscribeTests {

    private static let nano = CohereTranscribeModels.nanoModelId
    private static let large = CohereTranscribeModels.largeModelId

    // MARK: - Ids

    @Test func theIdsAreTheSharedRegistryIds() {
        // The literals, so a rename cannot quietly rewrite what `Mode.model`
        // already holds on disk; Windows and Linux store the same ids.
        #expect(Self.nano == "cohere-transcribe-2.0-nano")
        #expect(Self.large == "cohere-transcribe-2.0")
        #expect(CohereTranscribeModels.allModelIds == [Self.nano, Self.large])
    }

    @Test func lookupsAreExactNeverByPrefix() {
        #expect(CohereTranscribeModels.canonicalModelId(for: Self.nano) == Self.nano)
        #expect(CohereTranscribeModels.canonicalModelId(for: Self.large) == Self.large)
        #expect(CohereTranscribeModels.canonicalModelId(for: "  COHERE-TRANSCRIBE-2.0-NANO ") == Self.nano)
        #expect(CohereTranscribeModels.canonicalModelId(for: "cohere-transcribe-2.0-nan") == nil)
        #expect(CohereTranscribeModels.canonicalModelId(for: "cohere-transcribe-2") == nil)
        #expect(CohereTranscribeModels.canonicalModelId(for: "parakeet-tdt-0.6b-v3") == nil)
        #expect(CohereTranscribeModels.checkpoint(for: Self.nano) == .transcribe2Nano)
        #expect(CohereTranscribeModels.checkpoint(for: Self.large) == .transcribe2)
    }

    @Test func eachIdDownloadsItsOwnFluidAudioRepo() {
        #expect(CohereAsrConfig.Model.transcribe2Nano.repo == .cohereTranscribe2NanoCoreml)
        #expect(CohereAsrConfig.Model.transcribe2.repo == .cohereTranscribe2Coreml)
        let nanoDir = CohereTranscribeModels.modelDirectory(for: Self.nano)
        let largeDir = CohereTranscribeModels.modelDirectory(for: Self.large)
        #expect(nanoDir?.lastPathComponent == "q8")
        #expect(largeDir?.lastPathComponent == "f16")
        #expect(nanoDir != largeDir)
    }

    @Test func noOtherEngineClaimsACohereId() {
        for id in CohereTranscribeModels.allModelIds {
            #expect(mapModelIdToWhisperModel(id) == nil, "\(id) maps to Whisper")
            #expect(ParakeetModelManager.Constants.canonicalModelId(for: id) == nil)
            #expect(NemotronModelManager.Constants.canonicalModelId(for: id) == nil)
            #expect(FileTranscriptionFlow.localEngineName(forModelId: id) == CohereTranscribeProvider.engineName)
        }
    }

    // MARK: - Language

    @Test func automaticAndUnsupportedLanguagesLetTheModelDetect() {
        // The 2.0 checkpoints detect the language (`<|unklang|>`), so nil is
        // passed rather than an English fallback.
        #expect(CohereAsrConfig.Model.transcribe2Nano.detectsLanguage)
        #expect(CohereAsrConfig.Model.transcribe2.detectsLanguage)
        for value in [nil, "", "  ", "auto", "AUTO", "ru", "uk", "cantonese", "yue", "klingon"] as [String?] {
            #expect(CohereTranscribeLanguage.language(for: value) == nil, "\(value ?? "nil")")
        }
    }

    @Test func supportedLanguagesMapToTheirCohereLanguage() {
        for (code, _) in CohereTranscribeModels.supportedLanguages {
            #expect(CohereTranscribeLanguage.language(for: code)?.rawValue == code, "\(code)")
        }
        #expect(CohereTranscribeLanguage.language(for: "pt-BR") == .portuguese)
        #expect(CohereTranscribeLanguage.language(for: "zh-Hant") == .chinese)
        #expect(CohereTranscribeLanguage.language(for: "zh_TW") == .chinese)
        #expect(CohereTranscribeLanguage.language(for: "EN-us") == .english)
        #expect(CohereTranscribeLanguage.language(for: "Japanese") == .japanese)
        #expect(CohereTranscribeLanguage.language(for: "portuguese (brazil)") == .portuguese)
    }

    @Test func theLanguageListIsFluidAudios() {
        let fluid = Set(CohereAsrConfig.Language.allCases.map(\.rawValue))
        #expect(Set(CohereTranscribeModels.supportedLanguages.keys) == fluid)
        #expect(fluid.count == 14)
    }

    @Test func thePickerOffersAutomaticAndTheFourteenLanguages() {
        for id in CohereTranscribeModels.allModelIds {
            let codes = LanguageSelectionView.allowedLanguageInfos(
                provider: .local, model: id, cloudProviderId: nil, cloudModelId: nil
            ).map(\.code)
            #expect(codes.first == LanguageData.automaticCode)
            #expect(Set(codes.dropFirst()) == Set(CohereTranscribeModels.supportedLanguages.keys))
            #expect(!isEnglishOnlyModel(provider: .local, model: id))
        }
    }

    // MARK: - Files

    @Test func theFilterKeepsOnlyTheFilesThePipelineLoads() {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        let skip = { (path: String) in
            CohereTranscribeModels.shouldSkipRemotePath(path, subdirectory: "q8", repoDirectory: root)
        }
        #expect(skip("q8/cohere_encoder_v3.mlmodelc/../../other"))
        #expect(skip("/q8/cohere_encoder_v3.mlmodelc/weights/weight.bin"))
        #expect(!skip("q8/cohere_encoder_v3.mlmodelc"))
        #expect(!skip("q8/cohere_encoder_v3.mlmodelc/weights/weight.bin"))
        #expect(!skip("q8/cohere_decoder_cache_external_v4.mlmodelc"))
        #expect(!skip("q8/vocab.json"))
        // The `pow` exports (FluidAudio #1242), the timestamp heads and sources.
        #expect(skip("q8/cohere_encoder.mlmodelc"))
        #expect(skip("q8/cohere_encoder_v2.mlmodelc"))
        #expect(skip("q8/cohere_decoder_cache_external_v3.mlmodelc"))
        #expect(skip("q8/cohere_encoder_v3.mlpackage"))
        #expect(skip("q8/cohere_alignment_head.mlmodelc"))
        #expect(skip("q8/alignment_tokenizer.json"))
        #expect(skip("f16"))
        #expect(skip("f16/vocab.json"))
        #expect(skip("README.md"))
    }

    @Test func installedFilesCarryTheNamesFluidAudio0186Opens() {
        #expect(CohereTranscribeModels.localEncoderBundle == "cohere_encoder.mlmodelc")
        #expect(CohereTranscribeModels.localDecoderBundle == "cohere_decoder_cache_external_v3.mlmodelc")
        #expect(CohereTranscribeModels.localDecoderBundle == CoherePipeline.DecoderVariant.v3.compiledFileName)
        #expect(ModelNames.CohereTranscribe.requiredModels == [
            CohereTranscribeModels.localEncoderBundle,
            CohereTranscribeModels.localDecoderBundle,
            CohereTranscribeModels.vocabularyFile,
        ])
    }

    @Test func aDownloadIsInstalledOnlyOnceBothBundlesAreRenamed() throws {
        let fm = FileManager.default
        let dir = fm.temporaryDirectory.appendingPathComponent("cohere-\(UUID().uuidString)", isDirectory: true)
        defer { try? fm.removeItem(at: dir) }
        func makeBundle(_ name: String) throws {
            let bundle = dir.appendingPathComponent(name, isDirectory: true)
            try fm.createDirectory(at: bundle.appendingPathComponent("weights"), withIntermediateDirectories: true)
            for file in ["coremldata.bin", "model.mil", "weights/weight.bin"] {
                try Data([1]).write(to: bundle.appendingPathComponent(file))
            }
        }
        try makeBundle(CohereTranscribeModels.remoteEncoderBundle)
        try makeBundle(CohereTranscribeModels.remoteDecoderBundle)
        try Data("{}".utf8).write(to: dir.appendingPathComponent(CohereTranscribeModels.vocabularyFile))
        #expect(!CohereTranscribeModels.modelsExist(at: dir), "not installed before the rename")

        try CohereTranscribeModels.installDownloadedBundles(in: dir)
        #expect(CohereTranscribeModels.modelsExist(at: dir))
        #expect(!fm.fileExists(atPath: dir.appendingPathComponent(CohereTranscribeModels.remoteEncoderBundle).path))

        // A re-download replaces the installed copy.
        try makeBundle(CohereTranscribeModels.remoteEncoderBundle)
        try CohereTranscribeModels.installDownloadedBundles(in: dir)
        #expect(CohereTranscribeModels.modelsExist(at: dir))

        // A missing weight file is not an install.
        try fm.removeItem(at: dir.appendingPathComponent(CohereTranscribeModels.localDecoderBundle)
            .appendingPathComponent("weights/weight.bin"))
        #expect(!CohereTranscribeModels.modelsExist(at: dir))
    }

    // MARK: - Pipeline and catalog

    @Test func aFinishedDownloadPreparesACohereModeThatIsNotReady() {
        for id in CohereTranscribeModels.allModelIds {
            #expect(TranscriptionPipeline.installChangeNeedsPrepare(modelId: id, readyState: .unavailable(name: "x")))
            #expect(TranscriptionPipeline.installChangeNeedsPrepare(modelId: id.uppercased(), readyState: .none))
            #expect(!TranscriptionPipeline.installChangeNeedsPrepare(modelId: id, readyState: .ready(name: "x")))
        }
    }

    @Test func theLibraryRowsDrawCoheresLogo() {
        #expect(LibraryProviderKey.cohere.displayName == "Cohere")
        #expect(LibraryProviderKey.cohere.brandAssetName == "providerCohere")
        #expect(LibraryProviderKey.cohere.brandAssetIsMulticolor)
        #expect(CohereTranscribeModels.displayName(for: Self.nano) == "Transcribe 2 Nano")
        #expect(CohereTranscribeModels.displayName(for: Self.large) == "Transcribe 2")
        #expect(CohereTranscribeModels.providerName == "Cohere")
    }

    // MARK: - Local API

    @Test func theLocalAPIServesCohereAsAParakeetModel() throws {
        let persistence = PersistenceController(inMemory: true)
        for id in CohereTranscribeModels.allModelIds {
            let mode = Mode(context: persistence.container.viewContext)
            TranscribeEndpoint.applyEngineModel(to: mode, engine: "parakeet", model: id.uppercased())
            #expect(mode.model == id)
            #expect(TranscribeEndpoint.engineLabel(forMode: mode) == "parakeet")
            try TranscribeEndpoint.validateMixedPathEngineModel(engine: "parakeet", model: id)
        }
        // The Parakeet defaults are unchanged.
        let mode = Mode(context: persistence.container.viewContext)
        TranscribeEndpoint.applyEngineModel(to: mode, engine: "parakeet", model: nil)
        #expect(mode.model == ParakeetModelManager.Constants.v3ModelId)
        #expect(throws: (any Error).self) {
            try TranscribeEndpoint.validateMixedPathEngineModel(engine: "parakeet", model: "cohere-transcribe-2.0-nan")
        }
    }
}

/// The Cohere load cache. Two cold callers used to start one load each (the
/// Local API twice at once, or the prepare fan-out at launch, where the Mac
/// e2e logged the Nano loading twice 1 ms apart); the 2B alone is about 4 GB.
/// A real load needs a CoreML model, so these drive
/// `CohereTranscribeModelCache` with a fake loader that counts its calls and
/// holds every load until the test opens its gate.
struct CohereTranscribeLoadCoalescingTests {

    private struct LoadFailed: Error {}

    /// Counts the loads and holds each one until `open()`.
    private actor FakeLoader {
        private(set) var calls: [String] = []
        private(set) var running = 0
        private(set) var mostAtOnce = 0
        private var isOpen = false
        private var waiters: [CheckedContinuation<Void, Never>] = []

        func load(_ modelId: String, failing: Bool = false) async throws -> String {
            calls.append(modelId)
            running += 1
            mostAtOnce = max(mostAtOnce, running)
            if !isOpen {
                await withCheckedContinuation { waiters.append($0) }
            }
            running -= 1
            if failing { throw LoadFailed() }
            return "models:\(modelId)"
        }

        func open() {
            isOpen = true
            for waiter in waiters { waiter.resume() }
            waiters.removeAll()
        }
    }

    /// Waits until `loader` has started `count` loads, then gives every other
    /// caller time to reach the cache before the gate opens.
    private static func waitForLoads(_ count: Int, on loader: FakeLoader) async throws {
        var polls = 0
        while await loader.calls.count < count, polls < 500 {
            try await Task.sleep(nanoseconds: 10_000_000)
            polls += 1
        }
        #expect(await loader.calls.count == count)
        try await Task.sleep(nanoseconds: 100_000_000)
    }

    /// Holds a `withModels` body (a transcription in progress) until `open()`.
    private actor Gate {
        private var isOpen = false
        private var waiters: [CheckedContinuation<Void, Never>] = []

        func wait() async {
            if !isOpen {
                await withCheckedContinuation { waiters.append($0) }
            }
        }

        func open() {
            isOpen = true
            for waiter in waiters { waiter.resume() }
            waiters.removeAll()
        }
    }

    /// Polls until `condition` holds (or 5 s pass), then expects it.
    private static func waitUntil(_ condition: @Sendable () async -> Bool) async throws {
        var polls = 0
        while await !condition(), polls < 500 {
            try await Task.sleep(nanoseconds: 10_000_000)
            polls += 1
        }
        #expect(await condition())
    }

    /// A 2B transcription in progress: the 2B loaded (the gate of `loader`
    /// must be open) and leased until `gate` opens.
    private static func transcribing2B(
        on cache: CohereTranscribeModelCache<String>,
        loader: FakeLoader,
        gate: Gate
    ) async throws -> Task<String, Error> {
        let transcription = Task {
            try await cache.withModels(for: "2b", load: { try await loader.load("2b") }) { models in
                await gate.wait()
                return "text from \(models)"
            }
        }
        try await waitUntil { await cache.activeLeases == 1 }
        return transcription
    }

    @Test func concurrentCallersForOneModelShareOneLoad() async throws {
        let cache = CohereTranscribeModelCache<String>()
        let loader = FakeLoader()
        let callers = (0..<5).map { _ in
            Task { try await cache.models(for: "nano") { try await loader.load("nano") } }
        }
        try await Self.waitForLoads(1, on: loader)
        await loader.open()

        for caller in callers {
            let models = try await caller.value
            #expect(models == "models:nano")
        }
        #expect(await loader.calls == ["nano"])
        #expect(await cache.residentModelId == "nano")

        // Warm: no second load.
        let warm = try await cache.models(for: "nano") { try await loader.load("nano") }
        #expect(warm == "models:nano")
        #expect(await loader.calls == ["nano"])
    }

    @Test func theOtherModelWaitsForTheRunningLoadThenReplacesIt() async throws {
        let cache = CohereTranscribeModelCache<String>()
        let loader = FakeLoader()
        let nano = Task { try await cache.models(for: "nano") { try await loader.load("nano") } }
        try await Self.waitForLoads(1, on: loader)
        let large = (0..<2).map { _ in
            Task { try await cache.models(for: "2b") { try await loader.load("2b") } }
        }
        try await Task.sleep(nanoseconds: 100_000_000)
        // The 2B has not started while the Nano is still loading.
        #expect(await loader.calls == ["nano"])
        await loader.open()

        let nanoModels = try await nano.value
        #expect(nanoModels == "models:nano")
        for caller in large {
            let models = try await caller.value
            #expect(models == "models:2b")
        }
        #expect(await loader.calls == ["nano", "2b"])
        #expect(await loader.mostAtOnce == 1)
        #expect(await cache.residentModelId == "2b")
    }

    @Test func aFailedLoadReachesEveryCallerOnceAndIsNotCached() async throws {
        let cache = CohereTranscribeModelCache<String>()
        let loader = FakeLoader()
        let callers = (0..<3).map { _ in
            Task { try await cache.models(for: "2b") { try await loader.load("2b", failing: true) } }
        }
        try await Self.waitForLoads(1, on: loader)
        await loader.open()

        for caller in callers {
            await #expect(throws: LoadFailed.self) { try await caller.value }
        }
        #expect(await loader.calls == ["2b"])
        #expect(await cache.residentModelId == nil)

        // The next call tries again.
        let retried = try await cache.models(for: "2b") { try await loader.load("2b") }
        #expect(retried == "models:2b")
        #expect(await loader.calls == ["2b", "2b"])
    }

    @Test func aCancelledCallerLeavesAtOnceAndTheLoadGoesOn() async throws {
        let cache = CohereTranscribeModelCache<String>()
        let loader = FakeLoader()
        let cancelled = Task { try await cache.models(for: "2b") { try await loader.load("2b") } }
        let other = Task { try await cache.models(for: "2b") { try await loader.load("2b") } }
        try await Self.waitForLoads(1, on: loader)

        // A file transcription cancelled during a slow load.
        cancelled.cancel()
        let start = ContinuousClock.now
        await #expect(throws: CancellationError.self) { try await cancelled.value }
        #expect(ContinuousClock.now - start < .seconds(1))
        // The load is still held: the cancelled caller did not wait for it.
        #expect(await loader.running == 1)
        #expect(await cache.residentModelId == nil)

        await loader.open()
        let models = try await other.value
        #expect(models == "models:2b")
        #expect(await loader.calls == ["2b"])
        #expect(await cache.residentModelId == "2b")
    }

    @Test func aResetDuringALoadDiscardsItsResult() async throws {
        let cache = CohereTranscribeModelCache<String>()
        let loader = FakeLoader()
        let stale = Task { try await cache.models(for: "nano") { try await loader.load("nano") } }
        try await Self.waitForLoads(1, on: loader)

        // A delete or re-download of the model being loaded.
        await cache.reset(modelId: "nano")
        await loader.open()
        await #expect(throws: CancellationError.self) { try await stale.value }
        #expect(await cache.residentModelId == nil)

        // The next call reads the disk again.
        let reloaded = try await cache.models(for: "nano") { try await loader.load("nano") }
        #expect(reloaded == "models:nano")
        #expect(await loader.calls == ["nano", "nano"])
        #expect(await cache.residentModelId == "nano")

        // Resetting another model keeps this one.
        await cache.reset(modelId: "2b")
        #expect(await cache.residentModelId == "nano")
        await cache.reset(modelId: nil)
        #expect(await cache.residentModelId == nil)
    }

    /// Two Local API requests at once, one for the 2B and one for the Nano:
    /// the Nano used to start loading while the 2B was still transcribing.
    @Test func theOtherModelWaitsForATranscriptionUsingTheResidentOne() async throws {
        let cache = CohereTranscribeModelCache<String>()
        let loader = FakeLoader()
        await loader.open()
        let gate = Gate()
        let transcription = try await Self.transcribing2B(on: cache, loader: loader, gate: gate)

        let nano = Task { try await cache.models(for: "nano") { try await loader.load("nano") } }
        try await Task.sleep(nanoseconds: 200_000_000)
        // The Nano has not started, and the 2B is still resident.
        #expect(await loader.calls == ["2b"])
        #expect(await cache.residentModelId == "2b")

        await gate.open()
        #expect(try await transcription.value == "text from models:2b")
        #expect(try await nano.value == "models:nano")
        #expect(await loader.calls == ["2b", "nano"])
        #expect(await cache.residentModelId == "nano")
        #expect(await cache.activeLeases == 0)
    }

    @Test func aCancelledSwitchWaiterLeavesAtOnce() async throws {
        let cache = CohereTranscribeModelCache<String>()
        let loader = FakeLoader()
        await loader.open()
        let gate = Gate()
        let transcription = try await Self.transcribing2B(on: cache, loader: loader, gate: gate)

        let nano = Task { try await cache.models(for: "nano") { try await loader.load("nano") } }
        try await Task.sleep(nanoseconds: 100_000_000)
        nano.cancel()
        let start = ContinuousClock.now
        await #expect(throws: CancellationError.self) { try await nano.value }
        #expect(ContinuousClock.now - start < .seconds(1))
        // The 2B transcription is still running and its model resident.
        #expect(await cache.activeLeases == 1)
        #expect(await cache.residentModelId == "2b")

        // The switch it gave up no longer holds back callers for the 2B.
        let warm = try await cache.models(for: "2b") { try await loader.load("2b") }
        #expect(warm == "models:2b")
        await gate.open()
        _ = try await transcription.value
        #expect(await loader.calls == ["2b"])
        #expect(await cache.activeLeases == 0)
    }

    @Test func aLeaseIsReleasedWhenTheTranscriptionFailsOrIsCancelled() async throws {
        struct TranscriptionFailed: Error {}
        let cache = CohereTranscribeModelCache<String>()
        let loader = FakeLoader()
        await loader.open()

        await #expect(throws: TranscriptionFailed.self) {
            try await cache.withModels(for: "2b", load: { try await loader.load("2b") }) { _ in
                throw TranscriptionFailed()
            }
        }
        #expect(await cache.activeLeases == 0)

        let cancelled = Task {
            try await cache.withModels(for: "2b", load: { try await loader.load("2b") }) { _ in
                try await Task.sleep(nanoseconds: 10_000_000_000)
            }
        }
        try await Self.waitUntil { await cache.activeLeases == 1 }
        cancelled.cancel()
        await #expect(throws: CancellationError.self) { try await cancelled.value }
        #expect(await cache.activeLeases == 0)

        // Nothing holds the 2B, so the Nano loads at once.
        #expect(try await cache.models(for: "nano") { try await loader.load("nano") } == "models:nano")
        #expect(await loader.calls == ["2b", "nano"])
    }

    /// A busy model does not starve the other: once a caller waits to switch,
    /// new callers for the resident model queue behind it.
    @Test func callersForTheResidentModelQueueBehindASwitch() async throws {
        let cache = CohereTranscribeModelCache<String>()
        let loader = FakeLoader()
        await loader.open()
        let gate = Gate()
        let transcription = try await Self.transcribing2B(on: cache, loader: loader, gate: gate)

        let nano = Task { try await cache.models(for: "nano") { try await loader.load("nano") } }
        try await Task.sleep(nanoseconds: 100_000_000)
        let later2B = Task { try await cache.models(for: "2b") { try await loader.load("2b") } }
        try await Task.sleep(nanoseconds: 100_000_000)
        // The later 2B caller waits although the 2B is resident.
        #expect(await cache.activeLeases == 1)

        await gate.open()
        _ = try await transcription.value
        #expect(try await nano.value == "models:nano")
        #expect(try await later2B.value == "models:2b")
        #expect(await loader.calls == ["2b", "nano", "2b"])
        #expect(await loader.mostAtOnce == 1)
        #expect(await cache.activeLeases == 0)
    }
}
