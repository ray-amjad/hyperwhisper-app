import Foundation
import AVFoundation
import os
import FluidAudio

// Stable residency id for the batch Parakeet runtime — one manager is resident
// at a time, so a V2→V3 switch reuses this slot. Shared by the Runtime (load/
// release + registration) and `transcribe` (busy markers).
private let parakeetResidencyId = "stt.parakeet"

// PARAKEET PROVIDER:
// TranscriptionProvider implementation for NVIDIA's Parakeet ASR models
// Supports both V2 (English-only) and V3 (Multilingual) with version-aware loading
// Automatically switches runtime when mode uses a different version
@available(macOS 13.0, *)
final class ParakeetProvider: TranscriptionProvider {

    struct FailureDiagnostics: Sendable {
        enum Reason: String, CaseIterable, Sendable {
            case unknownModel = "unknown_model"
            case initializeRuntime = "init_runtime"
            case loadRuntime = "load_runtime"
            case fileMissing = "file_missing"
            case fileUnreadable = "file_unreadable"
            case unsupportedLanguage = "unsupported_language"
            case evicting
            case decodeFailed = "decode_failed"
        }

        enum Residency: String, Sendable {
            case loaded, evicting, evicted, loading
        }

        let reason: Reason
        let residency: Residency
        let filesPresent: Bool

        var tags: [String: String] {
            ["provider_reason": reason.rawValue, "model_residency": residency.rawValue]
        }

        func wrapping(_ error: TranscriptionError) -> TranscriptionAttemptFailure {
            TranscriptionAttemptFailure(underlying: error, diagnostics: nil, parakeet: self)
        }
    }

    enum ReportedFailureReason {
        static let initializeRuntime = "Failed to initialize Parakeet runtime"
        static let loadRuntime = "Failed to load Parakeet runtime"
        static let unknownModelPrefix = "Unknown Parakeet model '"
    }

    // Keep the state from before the runtime removes the failed load task.
    private struct LoadFailure: Error {
        let underlying: Error
        let residency: FailureDiagnostics.Residency
    }

    // RUNTIME ACTOR:
    // Manages the AsrManager singleton with version tracking
    // Reloads the manager when switching between V2 and V3 models
    private actor Runtime {
        private var manager: AsrManager?
        // VARIANT-KEYED LOAD TASKS:
        // Keyed by AsrModelVersion so an in-flight V2 load can't be returned
        // to a caller asking for V3 (and vice versa). The previous single-task
        // shape returned whatever version was loading regardless of what was
        // requested.
        private var loadTasks: [AsrModelVersion: Task<AsrManager, Error>] = [:]
        private var activeVersion: AsrModelVersion?  // Tracks which version is loaded
        // INVALIDATION GENERATION:
        // Bumped by reset()/invalidate(version:). A load that was already in
        // flight when an invalidation landed detects the bump on resume and
        // discards its result instead of caching it. Without this, deleting a
        // model while its load is awaiting would repopulate `manager`/
        // `activeVersion` with the pre-delete weights once the load finishes
        // (cancel() only helps if downloadAndLoad cooperatively throws).
        private var generation = 0

        private let memoryLog = Logger(subsystem: "com.hyperwhisper.app", category: "memory")

        // VERSION-AWARE MANAGER ACCESS:
        // Returns cached manager if version matches, otherwise reloads
        // This ensures the correct model is loaded for transcription
        func currentManager(for version: AsrModelVersion, reason: FailureDiagnostics.Reason) async throws -> AsrManager {
            // STEP 1: Return cached manager if version matches
            if let manager, activeVersion == version {
                // Cache hit — NOT a load. (The provider-level "runtime ready" log
                // fires on this path too, so this distinguishes a warm reuse from
                // an actual cold load in the telemetry.)
                memoryLog.info("model.cache.hit id=\(parakeetResidencyId, privacy: .public)")
                return manager
            }

            // STEP 2: Wait for an existing load task for THIS version.
            if let inFlight = loadTasks[version] {
                do {
                    return try await inFlight.value
                } catch {
                    throw LoadFailure(underlying: error, residency: residency(for: version))
                }
            }

            // STEP 2.5: If ANOTHER version is already loading, drain it before
            // proceeding. Without this, two near-simultaneous requests for
            // different versions would both see `activeVersion == nil` (because
            // neither load has finished yet), each spawn its own load task, and
            // overlap — the second to finish overwrites `manager`/`activeVersion`,
            // orphaning the first ~700 MB manager instance. Awaiting the in-flight
            // task serializes version transitions without a global lock.
            let anotherVersionWasLoading = !loadTasks.isEmpty
            for (otherVersion, otherTask) in loadTasks where otherVersion != version {
                _ = try? await otherTask.value
            }

            // STEP 3: Reset if switching versions (only after we know we'll
            // start a new load — switching while ANOTHER version is mid-load
            // would orphan that task).
            let activeVersionBeforeLoad = activeVersion
            if activeVersion != nil && activeVersion != version {
                await reset()
            }

            // STEP 4: Create new load task keyed to this version.
            // Capture the generation now so an invalidate() that lands while
            // the load is in flight makes us discard the result below.
            let loadGeneration = generation
            let coldLoadStart = Date()
            // Last FluidAudio load phase, for the failure report only (#1017).
            let phaseRecorder = LocalModelLoadPhaseRecorder()
            // Tell the recording dialog a cold load is in flight, so a
            // dictation that queues behind it reads "Loading model…" rather
            // than "Transcribing…". Recorded synchronously, before `loadTasks`
            // is written, so there is no reentrancy window; ended inside the
            // task so every exit (success, failure, cancellation) clears it.
            let loadActivityToken = LocalModelLoadActivity.shared.begin(modelId: parakeetResidencyId)
            let task = Task<AsrManager, Error> {
                defer { LocalModelLoadActivity.shared.end(loadActivityToken) }
                SentryService.localEngine(.parakeet, starting: true)
                defer { SentryService.localEngine(.parakeet, starting: false) }
                // Use version-specific loading API from FluidAudio
                let models = try await AsrModels.downloadAndLoad(
                    version: version,
                    progressHandler: { progress in phaseRecorder.record(progress) }
                )
                // FluidAudio 0.15.x: AsrManager became an `actor`; legacy
                // `initialize(models:)` and `resetDecoderState()` are gone. Pass
                // models at init and clear the shared ML array cache via reset().
                let manager = AsrManager(config: .default, models: models)
                await manager.reset()
                return manager
            }

            loadTasks[version] = task
            var failureStage = "download_and_load"
            do {
                let value = try await task.value
                // Only clear our own entry — an invalidate() during the await
                // may have removed it and a newer load may now occupy the key.
                if loadTasks[version] == task {
                    loadTasks[version] = nil
                }
                // GENERATION CHECK:
                // If the version was invalidated (model deleted) while this
                // load was awaiting, do NOT cache the stale result.
                guard generation == loadGeneration else {
                    failureStage = "invalidated_after_load"
                    await value.cleanup()
                    throw CancellationError()
                }
                manager = value
                activeVersion = version  // Track which version is loaded

                // Telemetry: a genuine COLD load (distinct from the cache hits above).
                let coldMs = Int(Date().timeIntervalSince(coldLoadStart) * 1000)
                memoryLog.info("model.load.cold id=\(parakeetResidencyId, privacy: .public) version=\(String(describing: version), privacy: .public) durationMs=\(coldMs, privacy: .public) footprintMB=\(MemoryFootprint.currentMB(), privacy: .public)")

                // Register for memory-pressure eviction. Stable id, so this also
                // overwrites the prior entry on a version switch. Weak capture so
                // the registry never keeps this Runtime alive.
                await ModelResidencyRegistry.shared.register(id: parakeetResidencyId, tier: .stt) { [weak self] in
                    await self?.reset()
                }
                return value
            } catch {
                let state = residency(for: version)
                if loadTasks[version] == task {
                    loadTasks[version] = nil
                }
                let elapsedMs = Int(Date().timeIntervalSince(coldLoadStart) * 1000)
                let nsError = error as NSError
                let isCancellation = error is CancellationError
                    || (nsError.domain == NSURLErrorDomain
                        && nsError.code == URLError.cancelled.rawValue)
                if isCancellation && failureStage == "download_and_load" {
                    failureStage = "load_cancelled"
                }
                let requestedVersion = String(describing: version)
                let previousVersion = activeVersionBeforeLoad.map { String(describing: $0) } ?? "none"
                let failureDetail = LocalModelLoadFailureDetail.fields(for: error)
                let lastPhase = phaseRecorder.lastPhase

                if isCancellation {
                    memoryLog.info(
                        "model.load.cancelled id=\(parakeetResidencyId, privacy: .public) stage=\(failureStage, privacy: .public) version=\(requestedVersion, privacy: .public) previousVersion=\(previousVersion, privacy: .public) durationMs=\(elapsedMs, privacy: .public)"
                    )
                    if AppLogger.isErrorLoggingEnabled {
                        let cachePresentAfterFailure = AsrModels.modelsExist(
                            at: AsrModels.defaultCacheDirectory(for: version)
                        )
                        SentryService.captureMessage(
                            "Parakeet runtime load cancelled",
                            level: .info,
                            extras: Self.failureExtras(
                                stage: failureStage,
                                elapsedMs: elapsedMs,
                                generation: loadGeneration,
                                anotherVersionWasLoading: anotherVersionWasLoading,
                                cachePresent: cachePresentAfterFailure,
                                errorCode: nsError.code,
                                failureDetail: failureDetail,
                                lastPhase: lastPhase
                            ),
                            tags: Self.failureTags(
                                reason: reason,
                                residency: state,
                                requestedVersion: requestedVersion,
                                previousVersion: previousVersion,
                                errorDomain: nsError.domain
                            ),
                            includeRecentLogs: false
                        )
                    }
                } else {
                    let failureDetailSummary = LocalModelLoadFailureDetail.logSummary(for: failureDetail)
                    let lastPhaseSummary = LocalModelLoadFailureDetail.logSummary(for: lastPhase)
                    memoryLog.error(
                        "model.load.failed id=\(parakeetResidencyId, privacy: .public) stage=\(failureStage, privacy: .public) version=\(requestedVersion, privacy: .public) previousVersion=\(previousVersion, privacy: .public) durationMs=\(elapsedMs, privacy: .public) errorDomain=\(nsError.domain, privacy: .public) errorCode=\(nsError.code, privacy: .public) \(failureDetailSummary, privacy: .public) \(lastPhaseSummary, privacy: .public)"
                    )
                    if AppLogger.isErrorLoggingEnabled {
                        let cachePresentAfterFailure = AsrModels.modelsExist(
                            at: AsrModels.defaultCacheDirectory(for: version)
                        )
                        SentryService.capture(
                            error: SentryService.identifierOnlyError(error),
                            message: "Parakeet runtime load failed",
                            extras: Self.failureExtras(
                                stage: failureStage,
                                elapsedMs: elapsedMs,
                                generation: loadGeneration,
                                anotherVersionWasLoading: anotherVersionWasLoading,
                                cachePresent: cachePresentAfterFailure,
                                errorCode: nsError.code,
                                failureDetail: failureDetail,
                                lastPhase: lastPhase
                            ),
                            tags: Self.failureTags(
                                reason: reason,
                                residency: state,
                                requestedVersion: requestedVersion,
                                previousVersion: previousVersion,
                                errorDomain: nsError.domain
                            ),
                            fingerprint: [
                                "parakeet-runtime-load",
                                requestedVersion,
                                nsError.domain,
                                String(nsError.code),
                            ],
                            includeRecentLogs: false
                        )
                    }
                }
                throw LoadFailure(underlying: error, residency: state)
            }
        }

        private static func failureExtras(
            stage: String,
            elapsedMs: Int,
            generation: Int,
            anotherVersionWasLoading: Bool,
            cachePresent: Bool,
            errorCode: Int,
            failureDetail: LocalModelLoadFailureDetail.Fields,
            lastPhase: LocalModelLoadFailureDetail.LoadPhase?
        ) -> [String: Any] {
            var extras: [String: Any] = [
                "parakeet_load_stage": stage,
                "parakeet_load_duration_ms": elapsedMs,
                "parakeet_load_generation": generation,
                "parakeet_another_version_was_loading": anotherVersionWasLoading,
                "parakeet_cache_present_after_failure": cachePresent,
                "model_files_present": cachePresent,
                "parakeet_error_code": errorCode,
            ]
            // Why it failed (#1017): fixed slugs and numbers only, never a path.
            extras.merge(
                LocalModelLoadFailureDetail.extras(for: failureDetail, keyPrefix: "parakeet"),
                uniquingKeysWith: { current, _ in current }
            )
            extras.merge(
                LocalModelLoadFailureDetail.extras(for: lastPhase, keyPrefix: "parakeet"),
                uniquingKeysWith: { current, _ in current }
            )
            return extras
        }

        private static func failureTags(
            reason: FailureDiagnostics.Reason,
            residency: FailureDiagnostics.Residency,
            requestedVersion: String,
            previousVersion: String,
            errorDomain: String
        ) -> [String: String] {
            [
                "component": "models",
                "provider_reason": reason.rawValue,
                "model_residency": residency.rawValue,
                "parakeet_model_version": requestedVersion,
                "parakeet_previous_version": previousVersion,
                "parakeet_error_domain": errorDomain,
            ]
        }

        // cleanup() suspends while the old manager is still reachable.
        private var cleanups = 0

        func residency(for version: AsrModelVersion) -> FailureDiagnostics.Residency {
            if activeVersion == version, manager != nil {
                return cleanups > 0 ? .evicting : .loaded
            }
            return loadTasks[version] == nil ? .evicted : .loading
        }

        private func cleanUpManager() async {
            cleanups += 1
            defer { cleanups -= 1 }
            await manager?.cleanup()
        }

        func reset() async {
            generation += 1  // Invalidate any in-flight loads (see GENERATION CHECK)
            await cleanUpManager()
            manager = nil
            loadTasks.removeAll()
            activeVersion = nil
            await ModelResidencyRegistry.shared.deregister(id: parakeetResidencyId)
        }

        /// Drop the cached manager and any in-flight load for a single version.
        /// Used after `deleteModel` so the next transcription re-loads from
        /// disk instead of returning the stale in-memory manager.
        func invalidate(version: AsrModelVersion) async {
            generation += 1  // Invalidate any in-flight loads (see GENERATION CHECK)
            if let task = loadTasks.removeValue(forKey: version) {
                task.cancel()
            }
            if activeVersion == version {
                await cleanUpManager()
                manager = nil
                activeVersion = nil
                await ModelResidencyRegistry.shared.deregister(id: parakeetResidencyId)
            }
        }

        func isLoaded() -> Bool {
            manager != nil
        }

        func currentVersion() -> AsrModelVersion? {
            activeVersion
        }
    }

    /// The engine name `name` returns, which a completed History row stores as
    /// its `transcriptionProvider`. Static so a failed row can store the same
    /// value without an instance (issue #1518).
    static let engineName = "Parakeet TDT"

    let name: String = ParakeetProvider.engineName

    private let runtime = Runtime()
    private let logger = Logger(subsystem: "com.hyperwhisper.app", category: "ParakeetProvider")

    /// Weak back-reference so a failed load of an installed version marks it
    /// broken (Library row offers Re-download, #1632). Set by
    /// `TranscriptionPipeline.setParakeetModelManager(_:)`.
    weak var modelManager: ParakeetModelManager?

    let capability: SystemCapability

    init(capability: SystemCapability = .current) {
        self.capability = capability
    }

    // VERSION DETECTION HELPER:
    // Determines AsrModelVersion from model ID string
    // Matches the pattern used in ParakeetModelManager
    private func version(for modelId: String) -> AsrModelVersion? {
        guard let canonicalModelId = ParakeetModelManager.Constants.canonicalModelId(for: modelId) else {
            return nil
        }
        return canonicalModelId == ParakeetModelManager.Constants.v2ModelId ? .v2 : .v3
    }

    /// Report an unsupported model identifier without sending arbitrary text.
    /// A numeric version suffix is enough to identify stale catalog entries.
    private func reportUnknownModel(_ modelId: String) {
        let versionPrefix = "parakeet-tdt-0.6b-v"
        let versionNumber = modelId.hasPrefix(versionPrefix)
            ? Int(modelId.dropFirst(versionPrefix.count))
            : nil
        let identifierClass = versionNumber == nil ? "unrecognized_format" : "unsupported_version"

        logger.error("Parakeet rejected an unknown model id; idLength=\(modelId.count, privacy: .public) class=\(identifierClass, privacy: .public)")
        guard AppLogger.isErrorLoggingEnabled else { return }

        var extras: [String: Any] = [
            "parakeet_load_stage": "model_resolution",
            "model_files_present": false,
            "parakeet_model_id_length": modelId.count,
        ]
        if let versionNumber {
            extras["parakeet_unknown_model_version"] = versionNumber
        }
        SentryService.captureMessage(
            "Parakeet preparation rejected",
            level: .error,
            extras: extras,
            tags: [
                "component": "models",
                "parakeet_failure_kind": "unknown_model",
                "provider_reason": FailureDiagnostics.Reason.unknownModel.rawValue,
                "model_residency": FailureDiagnostics.Residency.evicted.rawValue,
                "parakeet_unknown_model_class": identifierClass,
            ],
            includeRecentLogs: false
        )
    }

    // ANY VERSION AVAILABLE:
    // Returns true if any Parakeet version is downloaded
    var isAvailable: Bool {
        let v2Available = AsrModels.modelsExist(at: AsrModels.defaultCacheDirectory(for: .v2))
        let v3Available = AsrModels.modelsExist(at: AsrModels.defaultCacheDirectory(for: .v3))
        return v2Available || v3Available
    }

    // SPECIFIC VERSION AVAILABLE:
    // Returns true if the specified model is downloaded
    func isAvailable(for modelId: String) -> Bool {
        guard let targetVersion = version(for: modelId) else {
            return false
        }
        return AsrModels.modelsExist(at: AsrModels.defaultCacheDirectory(for: targetVersion))
    }

    /// A load that failed for any reason but cancellation means the installed
    /// bundle could not be loaded: FluidAudio's `downloadAndLoad` already tried
    /// to repair it by re-fetching, so the files are damaged or unreachable.
    private func flagBrokenIfLoadFailed(_ error: Error, version: AsrModelVersion) async {
        let nsError = error as NSError
        let isCancellation = error is CancellationError
            || (nsError.domain == NSURLErrorDomain && nsError.code == URLError.cancelled.rawValue)
        guard !isCancellation else { return }
        let modelId = Self.modelId(for: version)
        await MainActor.run { [weak modelManager] in
            modelManager?.markModelBroken(modelId)
        }
    }

    private func clearBrokenFlag(for version: AsrModelVersion) async {
        let modelId = Self.modelId(for: version)
        await MainActor.run { [weak modelManager] in
            modelManager?.clearModelBroken(modelId)
        }
    }

    /// The name Model Library shows for a Parakeet version, used to name a
    /// missing model (issue #1518). Same V2-or-V3 rule as `modelId(for:)`.
    static func modelDisplayName(for version: AsrModelVersion) -> String {
        version == .v2 ? ParakeetModelManager.Constants.v2DisplayName : ParakeetModelManager.Constants.v3DisplayName
    }

    private static func modelId(for version: AsrModelVersion) -> String {
        version == .v2 ? ParakeetModelManager.Constants.v2ModelId : ParakeetModelManager.Constants.v3ModelId
    }

    /// Drop a version from the Runtime cache. Call after the on-disk install
    /// changes (delete, redownload) so the next transcription re-reads from
    /// disk instead of serving a stale in-memory `AsrManager`.
    func invalidateRuntime(for modelVersion: AsrModelVersion) async {
        await runtime.invalidate(version: modelVersion)
    }

    // PREPARE VERSION-SPECIFIC RUNTIME:
    // Loads the specified Parakeet version into memory
    // If no modelId provided, defaults to V3 for backward compatibility
    func prepareIfNeeded(language: String?, modelId: String? = nil) async throws {
        do {
            try await prepareForSelection(language: language, modelId: modelId)
        } catch let failure as TranscriptionAttemptFailure {
            throw failure.underlying
        }
    }

    func prepareForSelection(language: String?, modelId: String?) async throws {
        try capability.requireNativeSpeechRuntime(provider: name)
        let targetVersion: AsrModelVersion
        if let modelId {
            guard let version = version(for: modelId) else {
                reportUnknownModel(modelId)
                throw TranscriptionError.providerNotAvailable(
                    provider: "Parakeet",
                    reason: Self.ReportedFailureReason.unknownModelPrefix + modelId + "'"
                )
            }
            targetVersion = version
        } else {
            // Default to V3 for backward compatibility
            targetVersion = .v3
        }
        try AppleSiliconSpeechEngine.requireSupported(provider: "Parakeet", capability: capability)

        // Verify model is downloaded
        let directory = AsrModels.defaultCacheDirectory(for: targetVersion)
        guard AsrModels.modelsExist(at: directory) else {
            logger.error("Parakeet \(String(describing: targetVersion)) not downloaded")
            throw TranscriptionError.modelNotDownloaded(model: Self.modelDisplayName(for: targetVersion))
        }

        try await prepareRuntime(for: targetVersion) {
            _ = try await runtime.currentManager(for: targetVersion, reason: .initializeRuntime)
        }
    }

    func prepareRuntime(for targetVersion: AsrModelVersion, load: () async throws -> Void) async throws {
        do {
            try await load()
            logger.info("Parakeet \(String(describing: targetVersion)) runtime ready")
            await clearBrokenFlag(for: targetVersion)
        } catch let caught {
            let (error, failure) = await loadDiagnostics(caught, reason: .initializeRuntime, version: targetVersion)
            let nsError = error as NSError
            logger.error("Failed to initialize Parakeet \(String(describing: targetVersion)); errorDomain=\(nsError.domain, privacy: .public) errorCode=\(nsError.code, privacy: .public)")
            await runtime.reset()
            await flagBrokenIfLoadFailed(error, version: targetVersion)
            throw failure.wrapping(.providerNotAvailable(
                provider: "Parakeet",
                reason: Self.ReportedFailureReason.initializeRuntime
            ))
        }
    }

    private func loadDiagnostics(
        _ error: Error, reason: FailureDiagnostics.Reason, version: AsrModelVersion
    ) async -> (Error, FailureDiagnostics) {
        let failure = error as? LoadFailure
        let state: FailureDiagnostics.Residency
        if let failure {
            state = failure.residency
        } else {
            state = await runtime.residency(for: version)
        }
        let filesPresent = AsrModels.modelsExist(at: AsrModels.defaultCacheDirectory(for: version))
        return (failure?.underlying ?? error, FailureDiagnostics(reason: reason, residency: state, filesPresent: filesPresent))
    }

    // VERSION-AWARE TRANSCRIPTION:
    // Uses the model specified in the mode, defaulting to V3
    // Automatically switches runtime if mode uses different version
    func transcribe(audioURL: URL, language: String?, mode: Mode?, vocabulary: [Vocabulary]) async throws -> String {
        do {
            return try await transcribeDetailed(audioURL: audioURL, language: language, mode: mode, vocabulary: vocabulary).text
        } catch let failure as TranscriptionAttemptFailure {
            throw failure.underlying
        }
    }

    func transcribeDetailed(audioURL: URL, language: String?, mode: Mode?, vocabulary: [Vocabulary]) async throws -> TranscriptionOutcome {
        try capability.requireNativeSpeechRuntime(provider: name)
        // STEP 1: Determine which version to use from mode
        let modelId = mode?.model ?? ParakeetModelManager.Constants.v3ModelId
        guard let targetVersion = version(for: modelId) else {
            reportUnknownModel(modelId)
            throw TranscriptionError.providerNotAvailable(
                provider: "Parakeet",
                reason: Self.ReportedFailureReason.unknownModelPrefix + modelId + "'"
            )
        }

        try AppleSiliconSpeechEngine.requireSupported(provider: "Parakeet", capability: capability)

        // STEP 2: Verify model is downloaded
        let directory = AsrModels.defaultCacheDirectory(for: targetVersion)
        guard AsrModels.modelsExist(at: directory) else {
            logger.error("Parakeet \(String(describing: targetVersion)) transcription requested without model installed")
            throw TranscriptionError.modelNotDownloaded(model: Self.modelDisplayName(for: targetVersion))
        }

        // Snapshot this attempt before releasing its claim. The pipeline
        // may handle the error after a different version has been loaded.
        func diagnostics(_ reason: FailureDiagnostics.Reason) async -> FailureDiagnostics {
            let residency = await runtime.residency(for: targetVersion)
            return FailureDiagnostics(reason: reason, residency: residency, filesPresent: AsrModels.modelsExist(at: directory))
        }

        // STEP 2.5: PRE-FLIGHT AUDIO FILE VALIDATION
        // Catch obvious issues early before initializing the model runtime
        // This prevents confusing "audio corrupted" errors when the real issue is simpler
        let fm = FileManager.default
        guard fm.fileExists(atPath: audioURL.path) else {
            logger.error("Parakeet audio file not found")
            let failure = await diagnostics(.fileMissing)
            throw failure.wrapping(.providerNotAvailable(provider: "Parakeet", reason: "Audio file not found"))
        }

        guard fm.isReadableFile(atPath: audioURL.path) else {
            logger.error("Parakeet audio file not readable")
            let failure = await diagnostics(.fileUnreadable)
            throw failure.wrapping(.providerNotAvailable(provider: "Parakeet", reason: "Audio file is not readable"))
        }

        // A header-only WAV has no frames, even when it also fails the size check.
        try LocalAudioSampleLoader.refuseIfNoFrames(at: audioURL, providerName: "Parakeet", logger: logger)

        // Check minimum file size (at least 5KB for meaningful audio)
        // A 16kHz mono 16-bit WAV needs ~32KB per second, so 5KB is ~0.15 seconds
        if let attrs = try? fm.attributesOfItem(atPath: audioURL.path),
           let size = attrs[.size] as? Int64, size < 5000 {
            logger.error("Audio file too small: \(size) bytes")
            throw TranscriptionError.audioTooShort(fileSize: size)
        }

        // STEP 2.6: V2 LANGUAGE VALIDATION
        // Parakeet V2 only supports English - catch language mismatches early
        // with a clear error message instead of a confusing FluidAudio failure
        if targetVersion == .v2 {
            let effectiveLanguage = mode?.language ?? language ?? "en"
            // V2 supports: "en" (English) and "auto" (will default to English)
            if effectiveLanguage != "en" && effectiveLanguage != "auto" {
                logger.error("Parakeet V2 language mismatch")
                let failure = await diagnostics(.unsupportedLanguage)
                throw failure.wrapping(.providerNotAvailable(
                    provider: "Parakeet V2",
                    reason: "Parakeet V2 only supports English. Please switch to Parakeet V3 for other languages, or change your mode's language setting to English."
                ))
            }
        }

        // STEP 3: Get/load the appropriate runtime
        let manager: AsrManager
        do {
            manager = try await runtime.currentManager(for: targetVersion, reason: .loadRuntime)
        } catch let caught {
            let (error, failure) = await loadDiagnostics(caught, reason: .loadRuntime, version: targetVersion)
            let nsError = error as NSError
            logger.error("Failed to initialize Parakeet \(String(describing: targetVersion)) runtime; errorDomain=\(nsError.domain, privacy: .public) errorCode=\(nsError.code, privacy: .public)")
            await runtime.reset()
            await flagBrokenIfLoadFailed(error, version: targetVersion)
            throw failure.wrapping(.providerNotAvailable(
                provider: "Parakeet",
                reason: Self.ReportedFailureReason.loadRuntime
            ))
        }

        // Mark busy so a memory-pressure event can't evict the runtime mid-pass.
        //
        // SCOPE, stated exactly. This site does NOT implement the
        // `ResidentRuntimeClaim.acquire` contract — there is no claim-then-read
        // and no reload — and bringing it up to that contract is deliberately
        // out of HYPERWHISPER-SQ's scope, which is the whisper.cpp arm. What the
        // three branches below do and do not cover:
        //
        // - `.claimed` — the ordinary path, and the only one that owes a
        //   `markIdle`. A second concurrent claimer reaches this same shared
        //   provider (`TranscribeEndpoint`), so a release after a REFUSED claim
        //   would be a release this pass has no token for. Hence the optional
        //   token on both exits below: no token, no release.
        // - `.evicting` — HANDLED, by failing instead of transcribing. `manager`
        //   was fetched above, before the claim, and `ParakeetRuntime.reset()`
        //   suspends inside `await cleanUpManager()` while still holding the
        //   reference — and `Runtime` is a reentrant actor, so a concurrent
        //   `currentManager(for:)` takes the cache-hit branch and hands back
        //   that same manager for the whole ~700 MB CoreML teardown. Running
        //   `transcribe` against it is transcribing on a torn-down runtime. It
        //   used to do exactly that, silently.
        // - `.notResident` — NOT handled, on purpose, and this is the residual
        //   hole. Nothing is registered under this id, which per `ClaimResult`
        //   need not mean a teardown, so the pass proceeds UNCLAIMED (and
        //   therefore unprotected against an eviction starting mid-pass). For
        //   Parakeet specifically that reading is weaker than it is for the
        //   whisper arm, because `currentManager` registers inside its own cold
        //   load: a missing entry here more often means a completed eviction
        //   than an unfinished registration. Closing it needs the claim-first
        //   read this site does not have.
        let parakeetReceipt = await ModelResidencyRegistry.shared.markBusy(id: parakeetResidencyId)
        if parakeetReceipt.result == .evicting {
            logger.error("Parakeet residency claim refused: the runtime is being freed under memory pressure, so the manager fetched above is mid-teardown")
            let failure = FailureDiagnostics(reason: .evicting, residency: .evicting, filesPresent: AsrModels.modelsExist(at: directory))
            throw failure.wrapping(.localSpeechModelEvicted(model: modelId))
        }
        // The token IS the "did we claim?" flag, and it is also what repays the
        // claim: a `nil` here is the `.notResident` branch below, and there is
        // no way to spell a release without one.
        let parakeetToken = parakeetReceipt.token
        if parakeetToken == nil {
            logger.notice("Parakeet is not registered for residency; proceeding unclaimed (see the note above)")
        }

        // STEP 4: Perform transcription
        // FluidAudio 0.15.x removed the per-call `source:` arg and threads
        // decoder state through `decoderState: inout` so batch jobs can run on
        // a fresh state every call (no leftover hidden state from a prior pass).
        do {
            let text: String
            do {
                SentryService.localEngine(.parakeet, starting: true)
                defer { SentryService.localEngine(.parakeet, starting: false) }
                var decoderState = try TdtDecoderState()
                let result = try await manager.transcribe(audioURL, decoderState: &decoderState, language: nil)
                // Keep the raw text. The caller applies vocabulary once.
                text = result.text
            }
            if let parakeetToken {
                await ModelResidencyRegistry.shared.markIdle(parakeetToken)
            }
            return TranscriptionOutcome(text: text.trimmingCharacters(in: .whitespacesAndNewlines))
        } catch {
            let failure = await diagnostics(.decodeFailed)
            if let parakeetToken {
                await ModelResidencyRegistry.shared.markIdle(parakeetToken)
            }

            // `Task.isCancelled` is task-local: read it once here, at the catch
            // site, and hand the value to the policy — the policy never reads it.
            //
            // Deliberately AFTER the residency release above: a cancelled pass
            // still owes its `markIdle`, or the ~700 MB runtime stays pinned
            // against memory-pressure eviction for the process lifetime.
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
                logger.info("Parakeet transcription cancelled by the caller")
                throw CancellationError()
            }

            // Preserve the detailed error for the user-facing result. Logs keep
            // only the error identifiers because descriptions can contain paths.
            let errorDescription = error.localizedDescription
            let nsError = error as NSError

            logger.error("Parakeet \(String(describing: targetVersion)) transcription failed; errorDomain=\(nsError.domain, privacy: .public) errorCode=\(nsError.code, privacy: .public)")

            // Keep the breadcrumb behind the error-reporting opt-in gate.
            if AppLogger.isErrorLoggingEnabled {
                var diagnosticData: [String: Any] = [
                    "errorDomain": nsError.domain,
                    "errorCode": nsError.code,
                    "modelVersion": String(describing: targetVersion),
                    "modelId": modelId,
                    "audioFileExtension": AudioConstants.diagnosticAudioFormat(audioURL.pathExtension),
                ]
                if let attrs = try? fm.attributesOfItem(atPath: audioURL.path) {
                    if let size = attrs[.size] as? Int64 {
                        diagnosticData["fileSizeBytes"] = size
                        diagnosticData["estimatedDurationSec"] = String(
                            format: "%.2f",
                            Double(size) / 32000.0
                        )
                    }
                    if let modDate = attrs[.modificationDate] as? Date {
                        diagnosticData["fileModified"] = ISO8601DateFormatter().string(from: modDate)
                    }
                }
                diagnosticData["languageParam"] = language ?? "nil"
                diagnosticData["modeLanguage"] = mode?.language ?? "nil"
                diagnosticData["modeModel"] = mode?.model ?? "nil"
                diagnosticData["vocabularyCount"] = vocabulary.count
                SentryService.addBreadcrumb(
                    message: "FluidAudio transcription error",
                    category: "parakeet.transcription",
                    level: .error,
                    data: diagnosticData
                )
            }

            // Expose the actual error to the user instead of generic message
            throw failure.wrapping(.providerNotAvailable(
                provider: "Parakeet",
                reason: "Transcription failed: \(errorDescription)"
            ))
        }
    }
}

// MARK: - Local vocabulary correction (issue #1622)

extension ParakeetProvider: LocalVocabularyCorrecting {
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
