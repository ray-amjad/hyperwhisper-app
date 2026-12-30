import Foundation
import AVFoundation
import os
import FluidAudio

// NEMOTRON BATCH PROVIDER:
//
// Wraps FluidAudio's `StreamingNemotronMultilingualAsrManager` as a batch
// `TranscriptionProvider`. Even though the model is a streaming RNN-T under the hood,
// the provider contract here is "give me a finished audio file, return the final
// transcript" — we just feed the whole file in via `process(samples:)` and then call
// `finish()` to flush the tail.
//
// Two on-disk variants share this provider:
//   - nemotron-asr-3.5-latin         → ~6 Latin-script languages, smaller/faster
//   - nemotron-asr-3.5-multilingual  → ~40 languages incl. zh/ja/ko/ar
//
// Variant selection comes from `mode.model`; the language hint comes from
// `mode.language` (passed through `setLanguage(_:)` once per transcription).

@available(macOS 14.0, *)
final class NemotronProvider: TranscriptionProvider {
    /// Each call mints its own manager from the shared bundle, and keeps no per-call state here (#1425).
    var supportsConcurrentPasses: Bool { true }


    // RUNTIME ACTOR:
    // Caches the shared model bundle PER VARIANT. Each transcribe() call mints
    // its own `StreamingNemotronMultilingualAsrManager` from the cached bundle —
    // FluidAudio explicitly blesses this pattern (`SharedNemotronMultilingualModels`
    // is Sendable, MLModel prediction is thread-safe, loadFromShared is cheap).
    //
    // Why per-call manager:
    // 1. Two modes pinned to different variants don't fight over a single cached
    //    manager (B1: previously a V2-bound load could be returned to a V3-bound
    //    caller because the loadTask key didn't carry the variant).
    // 2. A foreground recording and a Local API batch call no longer share
    //    accumulated decoder state (B2).
    // 3. The per-call manager is freed at end of transcribe() via cleanup(), so
    //    no decoder state survives across calls (B3).
    private actor Runtime {
        private var sharedByVariant: [NemotronModelManager.Variant: SharedNemotronMultilingualModels] = [:]
        private var loadTasks: [NemotronModelManager.Variant: Task<SharedNemotronMultilingualModels, Error>] = [:]

        func currentShared(for variant: NemotronModelManager.Variant) async throws -> SharedNemotronMultilingualModels {
            if let cached = sharedByVariant[variant] { return cached }
            if let inFlight = loadTasks[variant] { return try await inFlight.value }

            // The one load point for batch (`prepareIfNeeded` / `transcribe`) and
            // live streaming (`sharedModels(for:)`), so the Sentry capture lives
            // here (#1980): it fires once per failed load, inside the task, not
            // once per caller awaiting it.
            let task = Task<SharedNemotronMultilingualModels, Error> {
                do {
                    SentryService.localEngine(.nemotron, starting: true)
                    defer { SentryService.localEngine(.nemotron, starting: false) }
                    // AN INSTALLED VARIANT LOADS WHAT IS ON DISK (FluidAudio 0.18.x).
                    // Since 0.18.4 `downloadAndPreloadShared` also fetches
                    // `encoder_v2.mlmodelc` (566 MB, FluidAudio #1141) for a 2240 ms
                    // variant cached by an earlier release, here, inside the first
                    // dictation, with no progress shown. 0.15.2 reused the cache. So an
                    // installed variant goes through `downloadVariant(includeEncoder:
                    // false)`, which only repairs a corrupt cached tokenizer and never
                    // fetches an encoder, then `preloadShared`, which opens
                    // `encoder_v2.mlmodelc` when present (a fresh 0.18 download) and
                    // `encoder.mlmodelc` otherwise (an older install). A variant that is
                    // not installed keeps the old download-and-load call.
                    let variantDirectory = NemotronModelManager.cacheDirectory(for: variant)
                    if NemotronModelManager.variantDirectoryIsInstalled(variantDirectory) {
                        let directory = try await StreamingNemotronMultilingualAsrManager.downloadVariant(
                            languageCode: variant.downloadLanguageHint,
                            chunkMs: NemotronModelManager.Constants.chunkMs,
                            to: nil,
                            includeEncoder: false,
                            progressHandler: nil
                        )
                        return try await StreamingNemotronMultilingualAsrManager.preloadShared(
                            from: directory,
                            configuration: nil
                        )
                    }
                    return try await StreamingNemotronMultilingualAsrManager.downloadAndPreloadShared(
                        languageCode: variant.downloadLanguageHint,
                        chunkMs: NemotronModelManager.Constants.chunkMs,
                        to: nil,
                        configuration: nil,
                        progressHandler: nil
                    )
                } catch {
                    // A load cancelled by reset() / invalidate() is not a failure,
                    // whatever error FluidAudio surfaces once it is cancelled.
                    if !NemotronProvider.isLoadCancellation(error), !Task.isCancelled {
                        NemotronProvider.reportRuntimeLoadFailure(error, variant: variant)
                    }
                    throw error
                }
            }
            loadTasks[variant] = task
            do {
                let shared = try await task.value
                loadTasks[variant] = nil
                sharedByVariant[variant] = shared
                return shared
            } catch {
                loadTasks[variant] = nil
                throw error
            }
        }

        func reset() async {
            sharedByVariant.removeAll()
            for (_, task) in loadTasks {
                task.cancel()
            }
            loadTasks.removeAll()
        }

        /// Drop the cached shared bundle for a single variant and cancel any
        /// in-flight load task for it. Used after `deleteModel` so the next
        /// `transcribe` / streaming session re-downloads and re-preloads from
        /// disk instead of returning the stale in-memory bundle.
        func invalidate(variant: NemotronModelManager.Variant) async {
            if let task = loadTasks.removeValue(forKey: variant) {
                task.cancel()
            }
            sharedByVariant.removeValue(forKey: variant)
        }
    }

    /// The engine name `name` returns, which a completed History row stores as
    /// its `transcriptionProvider`. Static so a failed row can store the same
    /// value without an instance (issue #1518).
    static let engineName = "Nemotron 3.5"

    let name: String = NemotronProvider.engineName

    /// The name Model Library shows for a Nemotron variant, used to name a
    /// missing model (issue #1518).
    static func modelDisplayName(for variant: NemotronModelManager.Variant) -> String {
        switch variant {
        case .latin: return NemotronModelManager.Constants.latinDisplayName
        case .multilingual: return NemotronModelManager.Constants.multilingualDisplayName
        }
    }

    private let runtime = Runtime()
    private let logger = Logger(subsystem: "com.hyperwhisper.app", category: "NemotronProvider")

    /// 30 s of 16 kHz audio per `process(samples:)` call: the longest a file
    /// pass runs between cancel checks. Each slice drops FluidAudio's prefetch
    /// for its last chunk only, so the cost is small.
    static let processSliceSamples = 30 * 16_000

    /// The contiguous ranges, in order, that one file pass feeds to
    /// `process(samples:)`: every sample once, none longer than
    /// `processSliceSamples`.
    static func processSlices(sampleCount: Int) -> [Range<Int>] {
        stride(from: 0, to: sampleCount, by: processSliceSamples).map { start in
            start..<min(start + processSliceSamples, sampleCount)
        }
    }

    /// Optional handle on the model manager used for actionable error
    /// surfacing — when a load fails on a variant that the metadata-only
    /// probe said was installed, we flip a "broken" flag the Library row
    /// reads to show "Re-download" instead of leaving the user guessing.
    weak var modelManager: NemotronModelManager?

    private let capability: SystemCapability

    init(capability: SystemCapability = .current) {
        self.capability = capability
    }

    var isAvailable: Bool {
        // Either variant counts as "available" for the generic provider check;
        // per-model availability is checked by `isAvailable(for:)`.
        NemotronModelManager.isVariantInstalled(NemotronModelManager.Constants.latinModelId)
            || NemotronModelManager.isVariantInstalled(NemotronModelManager.Constants.multilingualModelId)
    }

    func isAvailable(for modelId: String) -> Bool {
        NemotronModelManager.isVariantInstalled(modelId)
    }

    func prepareIfNeeded(language: String?, modelId: String? = nil) async throws {
        try capability.requireNativeSpeechRuntime(provider: name)
        guard let modelId, let variant = NemotronModelManager.variant(forModelId: modelId) else {
            logger.error("prepareIfNeeded called without a Nemotron modelId")
            throw TranscriptionError.providerNotAvailable(provider: "Nemotron", reason: "Missing Nemotron model id")
        }
        try AppleSiliconSpeechEngine.requireSupported(provider: "Nemotron", capability: capability)
        guard isAvailable(for: modelId) else {
            logger.error("Nemotron \(variant.rawValue, privacy: .public) not downloaded")
            throw TranscriptionError.modelNotDownloaded(model: Self.modelDisplayName(for: variant))
        }
        do {
            _ = try await runtime.currentShared(for: variant)
            logger.info("Nemotron \(variant.rawValue, privacy: .public) shared models ready")
            await clearBrokenFlag(for: modelId)
        } catch {
            let nsError = error as NSError
            // Fixed identifiers from the error chain (#1017); never a path.
            let failureDetailSummary = LocalModelLoadFailureDetail.logSummary(
                for: LocalModelLoadFailureDetail.fields(for: error)
            )
            logger.error("Failed to initialize Nemotron \(variant.rawValue, privacy: .public); errorDomain=\(nsError.domain, privacy: .public) errorCode=\(nsError.code, privacy: .public) \(failureDetailSummary, privacy: .public)")
            await runtime.reset()
            await flagBroken(for: modelId)
            throw TranscriptionError.providerNotAvailable(provider: "Nemotron", reason: "Failed to initialize Nemotron runtime")
        }
    }

    /// A cancelled load (reset / invalidate, or a cancelled download) is not a
    /// failure. Mirrors ParakeetProvider's load-failure check.
    static func isLoadCancellation(_ error: Error) -> Bool {
        if error is CancellationError { return true }
        let nsError = error as NSError
        return nsError.domain == NSURLErrorDomain && nsError.code == URLError.cancelled.rawValue
    }

    /// Its own Sentry event (#1980), so a HYPERWHISPER-W2-style failure carries
    /// the CoreML domain/code without relying on recent_logs. Called from the
    /// Runtime load task only, so batch and live loads both report, once each.
    fileprivate static func reportRuntimeLoadFailure(_ error: Error, variant: NemotronModelManager.Variant) {
        guard AppLogger.isErrorLoggingEnabled else { return }
        let nsError = error as NSError
        SentryService.capture(
            error: SentryService.identifierOnlyError(error),
            message: "Nemotron runtime load failed",
            extras: loadFailureExtras(for: error),
            tags: loadFailureTags(variantSlug: variant.rawValue, errorDomain: nsError.domain),
            fingerprint: [
                "nemotron-runtime-load",
                variant.rawValue,
                nsError.domain,
                String(nsError.code),
            ],
            includeRecentLogs: false
        )
    }

    /// Extras for the "Nemotron runtime load failed" event (#1980). Pure, so a
    /// test can build them from any error. Every key is on
    /// `SentryService.allowedExtraKeys`; every value is a number, a fixed slug
    /// or an NSError domain, never a path or `localizedDescription`.
    static func loadFailureExtras(for error: Error) -> [String: Any] {
        var extras: [String: Any] = [
            "nemotron_error_code": (error as NSError).code,
        ]
        extras.merge(
            LocalModelLoadFailureDetail.extras(
                for: LocalModelLoadFailureDetail.fields(for: error),
                keyPrefix: "nemotron"
            ),
            uniquingKeysWith: { current, _ in current }
        )
        return extras
    }

    static func loadFailureTags(variantSlug: String, errorDomain: String) -> [String: String] {
        [
            "component": "models",
            "nemotron_variant": variantSlug,
            "nemotron_error_domain": errorDomain,
        ]
    }

    /// Public, cache-reusing access to the preloaded `SharedNemotronMultilingualModels`
    /// for a given variant. Streaming sessions share the Runtime actor's cache so
    /// the first PTT after a batch transcribe (or another streaming session) skips
    /// the ~1–3 s CoreML compile+load.
    func sharedModels(for variant: NemotronModelManager.Variant) async throws -> SharedNemotronMultilingualModels {
        try capability.requireNativeSpeechRuntime(provider: name)
        try AppleSiliconSpeechEngine.requireSupported(provider: "Nemotron", capability: capability)
        return try await runtime.currentShared(for: variant)
    }

    /// Drop a variant from the Runtime cache. Call after the on-disk install
    /// changes (delete, redownload) so the next session re-reads from disk
    /// instead of returning a stale bundle.
    func invalidateRuntime(for variant: NemotronModelManager.Variant) async {
        await runtime.invalidate(variant: variant)
    }

    private func flagBroken(for modelId: String) async {
        await MainActor.run { [weak modelManager] in
            modelManager?.markVariantBroken(modelId)
        }
    }

    private func clearBrokenFlag(for modelId: String) async {
        await MainActor.run { [weak modelManager] in
            modelManager?.clearVariantBroken(modelId)
        }
    }

    func transcribe(audioURL: URL, language: String?, mode: Mode?, vocabulary: [Vocabulary]) async throws -> String {
        try capability.requireNativeSpeechRuntime(provider: name)
        guard let modelId = mode?.model,
              let variant = NemotronModelManager.variant(forModelId: modelId)
        else {
            logger.error("transcribe called without a Nemotron modelId")
            throw TranscriptionError.providerNotAvailable(provider: "Nemotron", reason: "Mode is missing a Nemotron model")
        }
        try AppleSiliconSpeechEngine.requireSupported(provider: "Nemotron", capability: capability)

        // PRE-FLIGHT FILE VALIDATION (matches Parakeet path):
        let fm = FileManager.default
        guard fm.fileExists(atPath: audioURL.path) else {
            logger.error("Nemotron audio file not found")
            throw TranscriptionError.providerNotAvailable(provider: "Nemotron", reason: "Audio file not found")
        }
        guard fm.isReadableFile(atPath: audioURL.path) else {
            logger.error("Nemotron audio file not readable")
            throw TranscriptionError.providerNotAvailable(provider: "Nemotron", reason: "Audio file is not readable")
        }
        if let attrs = try? fm.attributesOfItem(atPath: audioURL.path),
           let size = attrs[.size] as? Int64, size < 5000 {
            logger.error("Audio file too small: \(size) bytes")
            throw TranscriptionError.audioTooShort(fileSize: size)
        }

        guard isAvailable(for: modelId) else {
            logger.error("Nemotron \(variant.rawValue, privacy: .public) transcription requested without model installed")
            throw TranscriptionError.modelNotDownloaded(model: Self.modelDisplayName(for: variant))
        }

        let shared: SharedNemotronMultilingualModels
        do {
            shared = try await runtime.currentShared(for: variant)
        } catch {
            let nsError = error as NSError
            logger.error("Failed to load Nemotron \(variant.rawValue, privacy: .public) shared models; errorDomain=\(nsError.domain, privacy: .public) errorCode=\(nsError.code, privacy: .public)")
            await runtime.reset()
            await flagBroken(for: modelId)
            throw TranscriptionError.providerNotAvailable(provider: "Nemotron", reason: "Failed to load Nemotron runtime")
        }

        // Resolve language: mode.language wins, falling back to `language` arg, then "auto".
        // FluidAudio's `promptId(forLanguage:)` accepts bare codes ("en") and BCP-47
        // forms ("en-US") — we just pass through whatever the mode has.
        let effective = (mode?.language?.isEmpty == false ? mode?.language : nil) ?? language
        let langHint: String? = (effective == nil || effective == "auto") ? nil : effective

        // Mint a fresh per-call manager from the cached shared bundle. Concurrent
        // calls for the SAME variant won't fight over decoder state; concurrent
        // calls for DIFFERENT variants don't churn the cache because each variant
        // has its own slot. Cleanup at end-of-call frees the per-stream buffers.
        let manager = StreamingNemotronMultilingualAsrManager()
        do {
            SentryService.localEngine(.nemotron, starting: true)
            defer { SentryService.localEngine(.nemotron, starting: false) }
            try await manager.loadFromShared(shared)
        } catch {
            let nsError = error as NSError
            logger.error("loadFromShared failed for Nemotron \(variant.rawValue, privacy: .public); errorDomain=\(nsError.domain, privacy: .public) errorCode=\(nsError.code, privacy: .public)")
            await manager.cleanup()
            await flagBroken(for: modelId)
            throw TranscriptionError.providerNotAvailable(provider: "Nemotron", reason: "Failed to load Nemotron runtime")
        }
        await manager.setLanguage(langHint)

        let samples: [Float]
        do {
            samples = try LocalAudioSampleLoader.loadMono16kSamples(from: audioURL, providerName: "Nemotron", logger: logger)
        } catch let error as TranscriptionError {
            // The loader's own faults already name the provider; do not wrap twice.
            await manager.cleanup()
            throw error
        } catch {
            // `AVAudioFile(forReading:)` could not open the file. That is the
            // file's fault, not the model's: say so, without AVFoundation's raw
            // code (issue #1426).
            let nsError = error as NSError
            logger.error("Nemotron audio conversion failed; errorDomain=\(nsError.domain, privacy: .public) errorCode=\(nsError.code, privacy: .public)")
            await manager.cleanup()
            throw TranscriptionError.invalidAudioFormat
        }

        do {
            SentryService.localEngine(.nemotron, starting: true)
            defer { SentryService.localEngine(.nemotron, starting: false) }
            // FluidAudio's `process(samples:)` runs every chunk it is given
            // without checking for cancellation, so a whole file in one call
            // cannot be cancelled (issue #1507). The manager streams, so feeding
            // it in slices gives the same text and a cancel check per slice.
            for slice in Self.processSlices(sampleCount: samples.count) {
                try Task.checkCancellation()
                _ = try await manager.process(samples: Array(samples[slice]))
            }
            try Task.checkCancellation()
            // The engine's own text, untouched: it is the History row's raw
            // transcript. The phonetic pass (`applyLocalVocabularyCorrection`
            // below) and the `\b` replacement pass run once each, in the
            // caller, after that raw text is kept (issue #1622).
            let text = try await manager.finish()
            await manager.cleanup()

            return text.trimmingCharacters(in: .whitespacesAndNewlines)
        } catch {
            await manager.cleanup()

            // `Task.isCancelled` is task-local: read it once here, at the catch
            // site, and hand the value to the policy — the policy never reads it.
            //
            // Deliberately AFTER `manager.cleanup()` above: a cancelled pass still
            // owes the teardown of its per-call manager's buffers.
            let isTaskCancelled = Task.isCancelled

            // A cancellation that the caller actually asked for is benign: the
            // pipeline already maps `CancellationError` to `.idle` without a
            // Sentry capture. Re-wrapping it as `.providerNotAvailable` is what
            // defeated that and produced HYPERWHISPER-SQ. Note this is NOT the
            // same as a bare `CancellationError` — see TranscriptionCancellationPolicy.
            if TranscriptionCancellationPolicy.outcome(
                for: error,
                isTaskCancelled: isTaskCancelled
            ) == .genuineCancellation {
                logger.info("Nemotron transcription cancelled by the caller")
                throw CancellationError()
            }

            let errorDescription = error.localizedDescription
            let nsError = error as NSError
            logger.error("Nemotron \(variant.rawValue, privacy: .public) transcription failed; errorDomain=\(nsError.domain, privacy: .public) errorCode=\(nsError.code, privacy: .public)")

            if AppLogger.isErrorLoggingEnabled {
                var diagnostic: [String: Any] = [
                    "errorDomain": nsError.domain,
                    "errorCode": nsError.code,
                    "variant": variant.rawValue,
                    "modelId": modelId,
                    "audioFileExtension": AudioConstants.diagnosticAudioFormat(audioURL.pathExtension),
                ]
                if let attrs = try? fm.attributesOfItem(atPath: audioURL.path),
                   let size = attrs[.size] as? Int64 {
                    diagnostic["fileSizeBytes"] = size
                }
                diagnostic["languageParam"] = language ?? "nil"
                diagnostic["modeLanguage"] = mode?.language ?? "nil"
                diagnostic["modeModel"] = mode?.model ?? "nil"
                diagnostic["vocabularyCount"] = vocabulary.count
                SentryService.addBreadcrumb(
                    message: "Nemotron transcription error",
                    category: "nemotron.transcription",
                    level: .error,
                    data: diagnostic
                )
            }

            throw TranscriptionError.providerNotAvailable(provider: "Nemotron", reason: "Transcription failed: \(errorDescription)")
        }
    }
}

// MARK: - Local vocabulary correction (issue #1622)

extension NemotronProvider: LocalVocabularyCorrecting {
    /// The phonetic (Beider-Morse) pass over the engine's raw text. It corrects
    /// a misheard token towards a spelling-hint row (a vocabulary row with NO
    /// replacement); the core skips every row that carries a replacement, so
    /// this never applies a swap. The caller runs it once, after it has kept
    /// the raw text, and then runs the `\b` replacement pass once
    /// (`VocabularyProcessor.applyLocalEngineVocabularyCorrection`).
    func applyLocalVocabularyCorrection(to rawText: String, vocabulary: [Vocabulary]) -> String {
        VocabularyProcessor.applyPhoneticVocabulary(to: rawText, vocabulary: vocabulary)
    }
}
