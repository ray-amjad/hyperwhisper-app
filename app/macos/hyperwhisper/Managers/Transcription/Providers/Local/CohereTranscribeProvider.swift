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

final class CohereTranscribeProvider: TranscriptionProvider {

    /// The loaded models, one entry per checkpoint, kept across calls. The 2B
    /// keeps about 4 GB resident, so loading one checkpoint drops the other.
    private actor Runtime {
        private var loaded: (modelId: String, models: CoherePipeline.LoadedModels)?
        private let pipeline = CoherePipeline()
        private var loadGeneration = 0
        private let logger = Logger(subsystem: "com.hyperwhisper.app", category: "CohereTranscribeProvider")

        private static func milliseconds(since start: ContinuousClock.Instant) -> Int {
            let elapsed = ContinuousClock.now - start
            return Int(elapsed.components.seconds * 1000)
                + Int(elapsed.components.attoseconds / 1_000_000_000_000_000)
        }

        func ensureLoaded(modelId: String, directory: URL, checkpoint: CohereAsrConfig.Model) async throws -> CoherePipeline.LoadedModels {
            if let loaded, loaded.modelId == modelId {
                return loaded.models
            }
            // Drop the other checkpoint first: two resident models can need
            // several GB.
            loaded = nil

            let generation = loadGeneration
            let start = ContinuousClock.now
            let result: Qwen3AsrRuntimeLoad.Loaded<CoherePipeline.LoadedModels>
            do {
                result = try await Qwen3AsrRuntimeLoad.loadWithFallback(
                    attempts: CohereTranscribeRuntimeLoad.computeUnitAttempts
                ) { units in
                    try await CoherePipeline.loadModels(
                        encoderDir: directory,
                        decoderDir: directory,
                        vocabDir: directory,
                        model: checkpoint,
                        computeUnits: units
                    )
                }
            } catch let error as Qwen3AsrRuntimeLoad.AllAttemptsFailedError {
                let elapsedMs = Self.milliseconds(since: start)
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

            let elapsedMs = Self.milliseconds(since: start)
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
            guard loadGeneration == generation else {
                throw CancellationError()
            }
            loaded = (modelId, result.value)
            return result.value
        }

        func transcribe(
            samples: [Float],
            models: CoherePipeline.LoadedModels,
            language: CohereAsrConfig.Language?
        ) async throws -> CoherePipeline.TranscriptionResult {
            try await pipeline.transcribeLong(
                audio: samples,
                models: models,
                language: language,
                transcriptMode: .clean,
                // Silent windows never reach the decoder, so a silent
                // recording returns "" instead of a hallucination.
                skipSilentWindows: true
            )
        }

        func reset(modelId: String?) {
            guard modelId == nil || loaded?.modelId == modelId else { return }
            loadGeneration += 1
            loaded = nil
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
        _ = try await loadModels(model)
        logger.info("Cohere Transcribe runtime ready model=\(model.id, privacy: .public)")
    }

    private func loadModels(_ model: (id: String, directory: URL, checkpoint: CohereAsrConfig.Model)) async throws -> CoherePipeline.LoadedModels {
        do {
            return try await runtime.ensureLoaded(modelId: model.id, directory: model.directory, checkpoint: model.checkpoint)
        } catch is Qwen3AsrRuntimeLoad.AllAttemptsFailedError {
            // Logged and sent to Sentry inside `ensureLoaded`.
            await runtime.reset(modelId: nil)
            throw CohereTranscribeRuntimeLoad.userFacingError()
        } catch is CancellationError {
            throw CancellationError()
        } catch {
            let nsError = error as NSError
            logger.error("Failed to load Cohere Transcribe; errorDomain=\(nsError.domain, privacy: .public) errorCode=\(nsError.code, privacy: .public)")
            await runtime.reset(modelId: nil)
            throw TranscriptionError.providerNotAvailable(provider: Self.engineName, reason: "Failed to load runtime")
        }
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
        let models = try await loadModels(model)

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
        logger.info("Cohere Transcribe transcribing model=\(model.id, privacy: .public) samples=\(audioSamples.count, privacy: .public) language=\(languageLabel, privacy: .public)")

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
                        "audioFileExtension": audioURL.pathExtension,
                        "language": languageLabel,
                        "modelId": model.id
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
