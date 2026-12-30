import Foundation
import CoreML
import os
import FluidAudio

// COHERE TRANSCRIBE 2 THROUGH FLUIDAUDIO:
// `CoherePipeline.transcribeLong` does the long-form work: audio that fits one
// 35 s encoder window is one window; longer audio is cut into 35 s windows
// every 30 s whose 5 s overlap is stitched at the longest common token run, or,
// for a named Japanese or Chinese, into pause-aligned chunks of at most 20 s.
// The app does not chunk Cohere itself (Qwen3 needs `Qwen3AsrChunker`; Cohere
// does not).
//
// LANGUAGE: the 2.0 checkpoints detect the language themselves (an
// `<|unklang|>` prompt slot), so Automatic and a language Cohere does not list
// pass `nil` and let the model detect it. Windows and Linux fall back to
// English there, because the sherpa-onnx export cannot detect. One FluidAudio
// limit: with detection, audio over 35 s always takes the sliding window, so
// long Japanese or Chinese is cut best with the language set in the mode.
//
// TRANSCRIPT MODE: clean (fillers and repetitions dropped), Ray's default.
//
// COMPUTE UNITS: FluidAudio's default, CPU + Neural Engine for both models.
// `.all` would let Core ML move the INT8 encoder to the GPU, where its weights
// are materialised at full precision (gigabytes more memory). When the Neural
// Engine load fails, one retry on CPU + GPU, as Qwen3 does.

/// Cohere's language for a mode language, or nil to let the model detect it.
/// Pure, so tests pin the rule.
enum CohereTranscribeLanguage {

    /// `en`, `pt-BR` -> pt, `zh-Hant` / `zh_TW` -> zh, an English name
    /// (`Japanese`) -> ja. nil for Automatic, empty, or a language Cohere does
    /// not transcribe: the 2.0 models then detect the language.
    static func language(for modeLanguage: String?) -> CohereAsrConfig.Language? {
        let trimmed = (modeLanguage ?? "").trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        guard !trimmed.isEmpty, trimmed != "auto", trimmed != LanguageData.automaticCode.lowercased() else {
            return nil
        }
        let base = String(trimmed.prefix { $0 != "-" && $0 != "_" })
        if let language = CohereAsrConfig.Language(rawValue: base) {
            return language
        }
        // A free-text name, as a hand-edited or imported mode may hold.
        let name = String(trimmed.prefix { $0 != "(" }).trimmingCharacters(in: .whitespaces)
        return CohereAsrConfig.Language.allCases.first { $0.englishName.lowercased() == name }
    }
}

/// Loads a Cohere checkpoint on the Neural Engine, then on CPU + GPU, and
/// reports what happened. The retry loop is Qwen3's (`loadWithFallback`); the
/// Sentry keys are Cohere's own and listed in `SentryService+Privacy`.
enum CohereTranscribeRuntimeLoad {

    static let providerName = "Cohere Transcribe"

    static let computeUnitAttempts: [MLComputeUnits] = [.cpuAndNeuralEngine, .cpuAndGPU]

    static let reportedFailureReason =
        "The model could not load on this Mac, on the Neural Engine or on CPU+GPU. Download it again, or choose another model."

    static func userFacingError() -> TranscriptionError {
        .providerNotAvailable(provider: providerName, reason: reportedFailureReason)
    }

    /// True for the error `userFacingError()` makes: Sentry already has it.
    static func isReportedAtSource(_ error: Error) -> Bool {
        guard case .providerNotAvailable(let provider, let reason)? = error as? TranscriptionError else {
            return false
        }
        return provider == providerName && reason == reportedFailureReason
    }

    /// Extras for one load that needed a fallback or failed outright.
    /// Identifiers only: an error's description can carry the model path.
    static func sentryExtras(
        modelId: String,
        failures: [Qwen3AsrRuntimeLoad.Failure],
        loadedOn: MLComputeUnits?,
        elapsedMs: Int
    ) -> [String: Any] {
        var extras: [String: Any] = [
            "modelId": modelId,
            "cohere_load_duration_ms": elapsedMs,
            "cohere_load_attempts": failures.map { Qwen3AsrRuntimeLoad.label(for: $0.computeUnits) },
        ]
        if let first = failures.first {
            extras["cohere_first_error_domain"] = first.errorDomain
            extras["cohere_first_error_code"] = first.errorCode
        }
        if let last = failures.last {
            extras["cohere_last_error_domain"] = last.errorDomain
            extras["cohere_last_error_code"] = last.errorCode
        }
        if let loadedOn {
            extras["cohere_loaded_compute_units"] = Qwen3AsrRuntimeLoad.label(for: loadedOn)
        }
        return extras
    }
}

/// The resident Cohere checkpoint, the one load in flight, and the
/// transcriptions using a model, shared by every caller. Concurrent callers
/// for the same model await the same load: two cold Local API requests, or
/// the prepare fan-out at launch, used to start one load each, and the 2B
/// alone is about 4 GB. A caller for the other model waits until the running
/// load has ended and no caller holds a lease (`withModels` is running its
/// body), then drops the resident model and starts its own load. So two
/// checkpoints never load at once, and a model is never dropped while a
/// transcription still uses it. While such a caller waits, new callers for
/// the resident model queue behind it, so a busy model cannot starve the
/// other. A cancelled caller stops waiting at once with `CancellationError`;
/// the load itself keeps running for the other callers and is stored for
/// later ones. Generic over the loaded value so the tests drive it with a
/// fake loader instead of a CoreML model.
actor CohereTranscribeModelCache<Models: Sendable> {

    private struct InFlight {
        let id: Int
        let modelId: String
    }

    private struct Waiter {
        let loadId: Int
        let continuation: CheckedContinuation<Models, Error>
    }

    /// Never set together with `inFlight`: a load starts by dropping the
    /// resident model and ends by storing its own.
    private var loaded: (modelId: String, models: Models)?
    private var inFlight: InFlight?
    /// The callers awaiting a load, by waiter id. The load resumes them when
    /// it ends, each with a lease on success; a cancelled caller is resumed
    /// early and removed.
    private var waiters: [Int: Waiter] = [:]
    /// The callers waiting for the state to change (a lease released, a load
    /// ended, a switch given up), by waiter id. Each looks again when woken.
    private var changeWaiters: [Int: CheckedContinuation<Void, Error>] = [:]
    /// Callers running a `withModels` body. Counted across models and across
    /// `reset`: a model dropped by a reset stays in memory until its last
    /// transcription ends, so no load starts before then.
    private var leases = 0
    /// Callers waiting to load a model other than the resident one.
    private var switchWaiters = 0
    /// Bumped by `reset`. A load that started before the bump is not stored,
    /// and its callers get a `CancellationError`.
    private var generation = 0
    private var nextLoadId = 0
    private var nextWaiterId = 0

    /// The model held in memory, if any.
    var residentModelId: String? { loaded?.modelId }

    /// The number of `withModels` bodies running.
    var activeLeases: Int { leases }

    /// Runs `body` with the models of `modelId` (the resident ones, the load
    /// already running for it, or a new load through `load`) and holds a
    /// lease on them until `body` returns or throws, so no switch to the
    /// other checkpoint drops them meanwhile. `load` runs once per load,
    /// however many callers await it, so it is the place to log and report a
    /// failure.
    nonisolated func withModels<T>(
        for modelId: String,
        load: @escaping @Sendable () async throws -> Models,
        body: (Models) async throws -> T
    ) async throws -> T {
        let models = try await acquire(for: modelId, load: load)
        // The one release point: reached on success, error and cancellation.
        let result: Result<T, Error>
        do {
            result = .success(try await body(models))
        } catch {
            result = .failure(error)
        }
        await release()
        return try result.get()
    }

    /// The models of `modelId`, loaded as `withModels` loads them, without
    /// holding them afterwards.
    nonisolated func models(
        for modelId: String,
        load: @escaping @Sendable () async throws -> Models
    ) async throws -> Models {
        try await withModels(for: modelId, load: load) { $0 }
    }

    /// Returns the models of `modelId` with a lease taken for the caller,
    /// which must `release()` it.
    private func acquire(
        for modelId: String,
        load: @escaping @Sendable () async throws -> Models
    ) async throws -> Models {
        var waitingToSwitch = false
        var everWaitedToSwitch = false
        defer {
            if waitingToSwitch { switchWaiters -= 1 }
            // A caller for the resident model may be queued behind this one.
            if everWaitedToSwitch { notifyChange() }
        }
        while true {
            if waitingToSwitch {
                switchWaiters -= 1
                waitingToSwitch = false
            }
            try Task.checkCancellation()
            if let loaded, loaded.modelId == modelId {
                if switchWaiters == 0 {
                    leases += 1
                    return loaded.models
                }
                // A caller for the other checkpoint is waiting for this one
                // to go idle: queue behind it.
                try await waitForChange()
                continue
            }
            if let running = inFlight, running.modelId == modelId {
                return try await wait(for: running.id)
            }
            if inFlight != nil || leases > 0 {
                // The other checkpoint is loading or in use. Let it end, then
                // look again. A cancelled caller leaves here.
                waitingToSwitch = true
                everWaitedToSwitch = true
                switchWaiters += 1
                try await waitForChange()
                continue
            }
            break
        }

        // Nothing uses the other checkpoint: drop it first, two resident
        // models can need several GB.
        loaded = nil
        nextLoadId += 1
        let running = InFlight(id: nextLoadId, modelId: modelId)
        let loadGeneration = generation
        inFlight = running
        // Unstructured on purpose: the load outlives any one caller, so a
        // cancelled caller does not cancel it for the others. The task is
        // isolated to this actor; `load` itself runs off it.
        Task {
            let result: Result<Models, Error>
            do {
                result = .success(try await load())
            } catch {
                result = .failure(error)
            }
            self.finish(running, generation: loadGeneration, result: result)
        }
        return try await wait(for: running.id)
    }

    private func release() {
        leases -= 1
        if leases == 0 {
            notifyChange()
        }
    }

    /// Suspends until load `loadId` ends, or throws `CancellationError` as
    /// soon as the calling task is cancelled. On success the caller holds a
    /// lease, taken by `finish`.
    private func wait(for loadId: Int) async throws -> Models {
        nextWaiterId += 1
        let waiterId = nextWaiterId
        return try await withTaskCancellationHandler {
            try await withCheckedThrowingContinuation { (continuation: CheckedContinuation<Models, Error>) in
                if Task.isCancelled {
                    continuation.resume(throwing: CancellationError())
                } else {
                    waiters[waiterId] = Waiter(loadId: loadId, continuation: continuation)
                }
            }
        } onCancel: {
            Task { await self.cancelWaiter(waiterId) }
        }
    }

    private func cancelWaiter(_ waiterId: Int) {
        waiters.removeValue(forKey: waiterId)?.continuation.resume(throwing: CancellationError())
    }

    /// Suspends until the next `notifyChange`, or throws `CancellationError`
    /// as soon as the calling task is cancelled.
    private func waitForChange() async throws {
        nextWaiterId += 1
        let waiterId = nextWaiterId
        try await withTaskCancellationHandler {
            try await withCheckedThrowingContinuation { (continuation: CheckedContinuation<Void, Error>) in
                if Task.isCancelled {
                    continuation.resume(throwing: CancellationError())
                } else {
                    changeWaiters[waiterId] = continuation
                }
            }
        } onCancel: {
            Task { await self.cancelChangeWaiter(waiterId) }
        }
    }

    private func cancelChangeWaiter(_ waiterId: Int) {
        changeWaiters.removeValue(forKey: waiterId)?.resume(throwing: CancellationError())
    }

    private func notifyChange() {
        let woken = changeWaiters.values
        changeWaiters.removeAll()
        for continuation in woken {
            continuation.resume()
        }
    }

    /// Runs once per load, when it ends. Stores the result (when no `reset`
    /// came in between), hands every caller still waiting the same value
    /// (with a lease each) or error, and wakes the callers waiting to switch.
    private func finish(_ running: InFlight, generation loadGeneration: Int, result: Result<Models, Error>) {
        if inFlight?.id == running.id {
            inFlight = nil
            if case .success(let models) = result, generation == loadGeneration {
                loaded = (running.modelId, models)
            }
        }
        let outcome: Result<Models, Error> = generation == loadGeneration ? result : .failure(CancellationError())
        let ids = waiters.filter { $0.value.loadId == running.id }.map(\.key)
        for id in ids {
            guard let waiter = waiters.removeValue(forKey: id) else { continue }
            if case .success = outcome {
                leases += 1
            }
            waiter.continuation.resume(with: outcome)
        }
        notifyChange()
    }

    /// Drop `modelId` (every model when nil), loaded or loading, so the next
    /// call reads the disk again. A load in flight finishes, but its result is
    /// discarded. A transcription still using a dropped model keeps its lease,
    /// so the next load waits for it.
    func reset(modelId: String?) {
        let dropsLoaded = loaded.map { modelId == nil || $0.modelId == modelId } ?? false
        let dropsInFlight = inFlight.map { modelId == nil || $0.modelId == modelId } ?? false
        guard modelId == nil || dropsLoaded || dropsInFlight else { return }
        generation += 1
        loaded = nil
        inFlight = nil
    }
}

final class CohereTranscribeProvider: TranscriptionProvider {

    /// The loaded models, one checkpoint at a time, kept across calls. The 2B
    /// keeps about 4 GB resident, so loading one checkpoint drops the other,
    /// but only once no transcription uses it, and concurrent callers share
    /// one load (`CohereTranscribeModelCache`).
    private actor Runtime {
        private let cache = CohereTranscribeModelCache<CoherePipeline.LoadedModels>()
        private let pipeline = CoherePipeline()
        private static let logger = Logger(subsystem: "com.hyperwhisper.app", category: "CohereTranscribeProvider")

        private static func milliseconds(since start: ContinuousClock.Instant) -> Int {
            let elapsed = ContinuousClock.now - start
            return Int(elapsed.components.seconds * 1000)
                + Int(elapsed.components.attoseconds / 1_000_000_000_000_000)
        }

        /// Runs `body` with the models of `modelId`, loading them first if
        /// need be. The models stay resident until `body` ends: a caller for
        /// the other checkpoint waits for that before it loads.
        nonisolated func withModels<T>(
            modelId: String,
            directory: URL,
            checkpoint: CohereAsrConfig.Model,
            body: (CoherePipeline.LoadedModels) async throws -> T
        ) async throws -> T {
            try await cache.withModels(
                for: modelId,
                load: { try await Self.loadReportingFailure(modelId: modelId, directory: directory, checkpoint: checkpoint) },
                body: body
            )
        }

        /// `load`, with its failure turned into the error the user sees. Runs
        /// once per load, so a failure is logged once.
        private static func loadReportingFailure(modelId: String, directory: URL, checkpoint: CohereAsrConfig.Model) async throws -> CoherePipeline.LoadedModels {
            do {
                return try await load(modelId: modelId, directory: directory, checkpoint: checkpoint)
            } catch is Qwen3AsrRuntimeLoad.AllAttemptsFailedError {
                // Logged and sent to Sentry inside `load`. A failed load
                // leaves nothing cached, so there is nothing to reset.
                throw CohereTranscribeRuntimeLoad.userFacingError()
            } catch is CancellationError {
                throw CancellationError()
            } catch {
                let nsError = error as NSError
                logger.error("Failed to load Cohere Transcribe; errorDomain=\(nsError.domain, privacy: .public) errorCode=\(nsError.code, privacy: .public)")
                throw TranscriptionError.providerNotAvailable(provider: CohereTranscribeProvider.engineName, reason: "Failed to load runtime")
            }
        }

        /// One load, on the Neural Engine and then on CPU + GPU. Runs once
        /// per load however many callers wait for it, so it logs and reports
        /// once.
        private static func load(modelId: String, directory: URL, checkpoint: CohereAsrConfig.Model) async throws -> CoherePipeline.LoadedModels {
            let start = ContinuousClock.now
            let result: Qwen3AsrRuntimeLoad.Loaded<CoherePipeline.LoadedModels>
            do {
                result = try await Qwen3AsrRuntimeLoad.loadWithFallback(
                    attempts: CohereTranscribeRuntimeLoad.computeUnitAttempts
                ) { units in
                    SentryService.localEngine(.cohere, starting: true)
                    defer { SentryService.localEngine(.cohere, starting: false) }
                    return try await CoherePipeline.loadModels(
                        encoderDir: directory,
                        decoderDir: directory,
                        vocabDir: directory,
                        model: checkpoint,
                        computeUnits: units
                    )
                }
            } catch let error as Qwen3AsrRuntimeLoad.AllAttemptsFailedError {
                let elapsedMs = milliseconds(since: start)
                for failure in error.failures {
                    let unitsLabel = Qwen3AsrRuntimeLoad.label(for: failure.computeUnits)
                    logger.error("Cohere Transcribe load failed model=\(modelId, privacy: .public) computeUnits=\(unitsLabel, privacy: .public) errorDomain=\(failure.errorDomain, privacy: .public) errorCode=\(failure.errorCode, privacy: .public)")
                }
                if AppLogger.isErrorLoggingEnabled {
                    SentryService.capture(
                        error: error.lastError,
                        message: "Cohere Transcribe runtime load failed",
                        extras: CohereTranscribeRuntimeLoad.sentryExtras(
                            modelId: modelId, failures: error.failures, loadedOn: nil, elapsedMs: elapsedMs
                        ),
                        tags: ["component": "transcription", "provider": CohereTranscribeRuntimeLoad.providerName],
                        fingerprint: ["cohere-transcribe-runtime-load", modelId],
                        includeRecentLogs: false
                    )
                }
                throw error
            }

            let elapsedMs = milliseconds(since: start)
            let unitsLabel = Qwen3AsrRuntimeLoad.label(for: result.computeUnits)
            logger.info("Cohere Transcribe loaded model=\(modelId, privacy: .public) computeUnits=\(unitsLabel, privacy: .public) durationMs=\(elapsedMs, privacy: .public) failedAttempts=\(result.failures.count, privacy: .public)")
            if !result.failures.isEmpty, AppLogger.isErrorLoggingEnabled {
                SentryService.captureDiagnosticMessage(
                    "Cohere Transcribe loaded on a fallback compute unit",
                    severity: .warning,
                    extras: CohereTranscribeRuntimeLoad.sentryExtras(
                        modelId: modelId, failures: result.failures, loadedOn: result.computeUnits, elapsedMs: elapsedMs
                    ),
                    tags: ["component": "transcription", "provider": CohereTranscribeRuntimeLoad.providerName],
                    includeRecentLogs: false
                )
            }
            return result.value
        }

        func transcribe(
            samples: [Float],
            models: CoherePipeline.LoadedModels,
            language: CohereAsrConfig.Language?
        ) async throws -> CoherePipeline.TranscriptionResult {
            SentryService.localEngine(.cohere, starting: true)
            defer { SentryService.localEngine(.cohere, starting: false) }
            return try await pipeline.transcribeLong(
                audio: samples,
                models: models,
                language: language,
                transcriptMode: .clean,
                // Silent windows never reach the decoder, so a silent
                // recording returns "" instead of a hallucination.
                skipSilentWindows: true
            )
        }

        func reset(modelId: String?) async {
            await cache.reset(modelId: modelId)
        }
    }

    /// The engine name a completed History row stores as its
    /// `transcriptionProvider` (issue #1518).
    static let engineName = "Cohere Transcribe"

    let name: String = CohereTranscribeProvider.engineName

    private let runtime = Runtime()
    private let logger = Logger(subsystem: "com.hyperwhisper.app", category: "CohereTranscribeProvider")

    /// The model the last `prepareIfNeeded` selected. Dictation and file
    /// transcription prepare before they transcribe (the router does), so
    /// `transcribe` runs this one unless the mode names another Cohere model.
    private let selectedModelLock = NSLock()
    private var _selectedModelId: String = CohereTranscribeModels.nanoModelId
    private var selectedModelId: String {
        get { selectedModelLock.lock(); defer { selectedModelLock.unlock() }; return _selectedModelId }
        set { selectedModelLock.lock(); _selectedModelId = newValue; selectedModelLock.unlock() }
    }

    init() {}

    /// Drop the loaded models of `modelId` (all when nil) so the next
    /// transcription re-reads from disk. Call after a delete or re-download.
    func invalidateRuntime(for modelId: String? = nil) async {
        await runtime.reset(modelId: modelId)
    }

    private static func resolvedModel(_ modelId: String) throws -> (id: String, directory: URL, checkpoint: CohereAsrConfig.Model) {
        guard let id = CohereTranscribeModels.canonicalModelId(for: modelId),
              let checkpoint = CohereTranscribeModels.checkpoint(for: id),
              let directory = CohereTranscribeModels.modelDirectory(for: id) else {
            throw TranscriptionError.providerNotAvailable(provider: engineName, reason: "Unknown local model: \(modelId)")
        }
        guard CohereTranscribeModels.modelsExist(at: directory) else {
            // Named as the Model Library names it (issue #1518).
            let name = CohereTranscribeModels.displayName(for: id) ?? id
            throw TranscriptionError.modelNotDownloaded(model: "\(CohereTranscribeModels.providerName) \(name)")
        }
        return (id, directory, checkpoint)
    }

    var isAvailable: Bool {
        CohereTranscribeModels.allModelIds.contains(where: CohereTranscribeModels.isModelInstalled)
    }

    func isAvailable(for modelId: String) -> Bool {
        CohereTranscribeModels.isModelInstalled(modelId)
    }

    func prepareIfNeeded(language: String?, modelId: String? = nil) async throws {
        let model = try Self.resolvedModel(modelId ?? selectedModelId)
        selectedModelId = model.id
        try await runtime.withModels(modelId: model.id, directory: model.directory, checkpoint: model.checkpoint) { _ in }
        logger.info("Cohere Transcribe runtime ready model=\(model.id, privacy: .public)")
    }

    func transcribe(audioURL: URL, language: String?, mode: Mode?, vocabulary: [Vocabulary]) async throws -> String {
        let fm = FileManager.default
        guard fm.fileExists(atPath: audioURL.path) else {
            logger.error("Cohere Transcribe audio file not found")
            throw TranscriptionError.providerNotAvailable(provider: Self.engineName, reason: "Audio file not found")
        }
        guard fm.isReadableFile(atPath: audioURL.path) else {
            logger.error("Cohere Transcribe audio file not readable")
            throw TranscriptionError.providerNotAvailable(provider: Self.engineName, reason: "Audio file is not readable")
        }
        if let attrs = try? fm.attributesOfItem(atPath: audioURL.path),
           let size = attrs[.size] as? Int64, size < 5000 {
            logger.error("Audio file too small: \(size) bytes")
            throw TranscriptionError.audioTooShort(fileSize: size)
        }

        // The mode's own model wins when it names a Cohere model; otherwise the
        // one `prepareIfNeeded` selected.
        let requestedId = mode?.model.flatMap(CohereTranscribeModels.canonicalModelId(for:)) ?? selectedModelId
        let model = try Self.resolvedModel(requestedId)
        // The models stay resident until this transcription ends: a request
        // for the other checkpoint waits for it instead of loading alongside.
        return try await runtime.withModels(modelId: model.id, directory: model.directory, checkpoint: model.checkpoint) { models in
            try await transcribeLoaded(audioURL: audioURL, language: language, mode: mode, modelId: model.id, models: models)
        }
    }

    /// The rest of `transcribe`, run while the models are leased.
    private func transcribeLoaded(
        audioURL: URL,
        language: String?,
        mode: Mode?,
        modelId: String,
        models: CoherePipeline.LoadedModels
    ) async throws -> String {
        let audioSamples: [Float]
        do {
            audioSamples = try LocalAudioSampleLoader.loadMono16kSamples(from: audioURL, providerName: Self.engineName, logger: logger)
        } catch let error as TranscriptionError {
            throw error
        } catch {
            // The file's fault, not the model's (issue #1426).
            let nsError = error as NSError
            logger.error("Cohere Transcribe audio conversion failed; errorDomain=\(nsError.domain, privacy: .public) errorCode=\(nsError.code, privacy: .public)")
            throw TranscriptionError.invalidAudioFormat
        }

        let cohereLanguage = CohereTranscribeLanguage.language(for: mode?.language ?? language)
        let languageLabel = cohereLanguage?.rawValue ?? "detect"
        logger.info("Cohere Transcribe transcribing model=\(modelId, privacy: .public) samples=\(audioSamples.count, privacy: .public) language=\(languageLabel, privacy: .public)")

        do {
            try Task.checkCancellation()
            let result = try await runtime.transcribe(samples: audioSamples, models: models, language: cohereLanguage)
            if result.cappedWindows > 0 {
                logger.warning("Cohere Transcribe: \(result.cappedWindows, privacy: .public) window(s) hit the decode cap; their tail was dropped")
            }
            // No vocabulary pass here (issue #1622): the pipeline runs the
            // phonetic pass (`LocalVocabularyCorrecting`) and the `\b`
            // replacement pass once each, after it keeps the raw text.
            return result.text.trimmingCharacters(in: .whitespacesAndNewlines)
        } catch {
            let isTaskCancelled = Task.isCancelled
            if TranscriptionCancellationPolicy.outcome(
                for: error,
                isTaskCancelled: isTaskCancelled
            ) == .genuineCancellation {
                logger.info("Cohere Transcribe transcription cancelled by the caller")
                throw CancellationError()
            }

            let errorDescription = error.localizedDescription
            let nsError = error as NSError
            logger.error("Cohere Transcribe transcription failed; errorDomain=\(nsError.domain, privacy: .public) errorCode=\(nsError.code, privacy: .public)")

            if AppLogger.isErrorLoggingEnabled {
                SentryService.addBreadcrumb(
                    message: "Cohere Transcribe transcription error",
                    category: "cohere.transcription",
                    level: .error,
                    data: [
                        "errorDomain": nsError.domain,
                        "errorCode": nsError.code,
                        "audioFileExtension": AudioConstants.diagnosticAudioFormat(audioURL.pathExtension),
                        "language": languageLabel,
                        "modelId": modelId
                    ]
                )
            }

            throw TranscriptionError.providerNotAvailable(
                provider: Self.engineName,
                reason: "Transcription failed: \(errorDescription)"
            )
        }
    }
}

// MARK: - Local vocabulary correction (issue #1622)

extension CohereTranscribeProvider: LocalVocabularyCorrecting {
    /// The phonetic (Beider-Morse) pass over the engine's raw text, as on
    /// Parakeet and Nemotron (and as Cohere gets on Windows and Linux). It
    /// corrects a misheard token towards a spelling-hint row; the core skips
    /// every row that carries a replacement.
    func applyLocalVocabularyCorrection(to rawText: String, vocabulary: [Vocabulary]) -> String {
        VocabularyProcessor.applyPhoneticVocabulary(to: rawText, vocabulary: vocabulary)
    }
}
