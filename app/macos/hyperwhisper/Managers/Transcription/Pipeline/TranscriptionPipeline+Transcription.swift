//
//  TranscriptionPipeline+Transcription.swift
//  hyperwhisper
//
//  Core transcription flow, state handling, and instrumentation.
//

import AVFoundation
import CoreMedia
import Foundation

extension TranscriptionPipeline {

    /// Convenience wrapper returning only the final text.
    func transcribe(audioURL: URL, mode: Mode?, recordingSession: RecordingSession? = nil) async throws -> String {
        let result = try await transcribeWithDetails(audioURL: audioURL, mode: mode, recordingSession: recordingSession)
        return result.text
    }

    /// Full transcription pipeline returning raw and processed text.
    ///
    /// **Flow:**
    /// 1. Ensure manager is idle (cancel previous if needed)
    /// 2. Select provider and transcribe
    /// 3. Apply vocabulary and post-processing
    /// 4. Cache and return the result
    ///
    /// The run reads `sessionGenerationAtStart` before the first
    /// suspension. A newer flow that takes `recordingState` over (a record
    /// toggle, a pending-file retry, a file import starting from `.idle`)
    /// bumps the generation past this value, and this run then leaves
    /// `recordingState` to it (#1394). Those flows bump BEFORE they call
    /// here, so their own run reads its own generation. Two callers come in
    /// without a bump of their own, and are still safe:
    /// - an auto-stop or lost-capture stop's dictation reads the
    ///   generation its start's toggle began. Nothing bumps during that
    ///   stop: every toggle is ignored while `isStopInProgress`, the start
    ///   cleared the pending-file Retry, and a file import bumps only
    ///   from `.idle`.
    /// - both History retries are `.fileJob` runs: they keep the #1425
    ///   rule (only their own `.transcribing`, never over a dictation), and
    ///   a file import that starts after them moves the generation on.
    ///
    /// - Parameters:
    ///   - audioURL: URL of the audio file to transcribe
    ///   - vadTrimmed: True only when the file is VAD's accepted output.
    ///   - mode: Transcription mode with settings
    ///   - recordingSession: Optional recording session for tracking
    ///   - applicationContext: Optional app context captured at recording start
    ///   - recordingID: The recording's saved id (`RecordingID`). nil makes one
    ///     for this call alone.
    /// - Returns: Full transcription result with both raw and processed text
    func transcribeWithDetails(
        audioURL: URL,
        vadTrimmed: Bool = false,
        mode: Mode?,
        recordingSession: RecordingSession? = nil,
        applicationContext: ApplicationContext? = nil,
        audioDurationSeconds: TimeInterval? = nil,
        refuseDeletedMode: Bool = false,
        jobKind: TranscriptionJobKind = .dictation,
        recordingID: String? = nil
    ) async throws -> TranscriptionResult {
        let recordingID = recordingID ?? RecordingID.make()
        lastFailedAttemptDiagnostics = nil

        let sessionGenerationAtStart = appState?.transcriptionSessionGeneration

        // If a run of the SAME kind is in flight, cancel it so the latest
        // request wins: rapid hotkey presses and re-records. A run of the other
        // kind is left alone: a dictation during a file job runs beside it, and
        // a file job never gets here over another one without the user's say
        // (`FileJobGate`, Ray #1425).
        if let previous = runningTasks[jobKind] {
            AppLogger.transcription.info("Cancelling previous \(jobKind.rawValue, privacy: .public) transcription to start new one (was in state: \(self.jobStates[jobKind]?.description ?? "idle", privacy: .public))")

            previous.cancel()
            // The engine-wide cancel would also stop the other kind's pass.
            // Without it the task cancel above still reaches the engine.
            if !hasRunningJob(otherThan: jobKind) {
                localProvider?.cancelTranscription()
            }

            // Brief wait for cancellation to propagate through async boundaries.
            try await Task.sleep(nanoseconds: 100_000_000) // 100ms

            if runningTasks[jobKind] == previous {
                runningTasks[jobKind] = nil
                setJobState(.idle, for: jobKind)
            }
        }

        setJobState(.transcribing(provider: "Starting...", progress: 0.0), for: jobKind)

        // Capture metadata for error reporting.
        //
        // `reportedModePreset` is the ONLY mode identity this function reports,
        // to a log line or to Sentry (issue #795). It is read once here, next to
        // the other captured metadata, and `PresetType.reportingValue(for:)`
        // maps it onto the known preset set first: `Mode.preset` is an
        // unvalidated `String` column that the Local API and a restored backup
        // can both fill with free text, so the raw column is no safer to report
        // than the Mode's name was.
        let reportedModePreset: String = PresetType.reportingValue(for: mode)
        var capturedProviderName: String = "Unknown"
        var capturedModelString: String = mode?.model ?? "base"
        var capturedUseCloud: Bool = (mode?.model ?? "base").lowercased() == "cloud"
        var capturedLanguage: String = "auto"
        var capturedPostProcessingMode: String = "off"
        var capturedPostProcessingProvider: String = "unknown"
        var capturedShouldRunPostProcessing: Bool = false
        var capturedIsHyperwhisperTranscription: Bool = false

        let transcriptionStart = Date()
        var stage = "start"
        var stageStart = transcriptionStart
        var stageTimeline: [String] = []

        let audioDurationTask = Self.makeAudioDurationTask(audioURL: audioURL, audioDurationSeconds: audioDurationSeconds)

        // Track stage timings for diagnostics and Sentry breadcrumbs.
        func markStage(_ newStage: String) {
            let now = Date()
            let elapsedMs = Int(now.timeIntervalSince(stageStart) * 1000)
            let totalMs = Int(now.timeIntervalSince(transcriptionStart) * 1000)
            let completedStage = stage
            let stageSummary = "\(completedStage)=\(elapsedMs)ms@\(totalMs)ms"
            stageTimeline.append(stageSummary)
            AppLogger.transcription.debug(
                "Transcription stage completed · stage=\(completedStage, privacy: .public) · elapsedMs=\(elapsedMs, privacy: .public) · totalMs=\(totalMs, privacy: .public)"
            )
            stage = newStage
            stageStart = now

            if AppLogger.isErrorLoggingEnabled {
                SentryService.addBreadcrumb(
                    message: "transcription_stage",
                    category: "transcription",
                    data: ["stage": newStage, "totalMs": totalMs]
                )
            }
        }

        var parakeetFailure: ParakeetProvider.FailureDiagnostics?
        let task: Task<TranscriptionResult, Error> = Task { () -> TranscriptionResult in
            // Snapshot vocabulary for this run.
            markStage("fetch_vocabulary")
            let vocabulary = PersistenceController.shared.fetchAllVocabularyItems()

            // A retry's mode can be deleted while this run waited (the cancel
            // sleep, the engine wait, the MainActor hops). Its nil model would
            // route the audio to Cloud (#1620), so check right before the
            // router reads it (no suspension in between, both on the
            // MainActor), and again after a slow local model load, before
            // anything else reads the mode.
            func refuseIfModeDeleted() throws {
                if refuseDeletedMode, let mode, !RetryModeChoices.isLive(mode) {
                    throw TranscriptionRetryError.modeDeletedDuringRetry
                }
            }

            // An engine that runs one pass at a time serves one kind at a time:
            // a dictation waits for a file job on it, and the other way round,
            // instead of cancelling it (#1425). Taken BEFORE provider selection,
            // because selecting stages this run's model or key on the shared
            // instance (Whisper `setModel`, Parakeet/Qwen3 `prepareIfNeeded`,
            // OpenAI/Groq `configure`): staged while the other kind holds the
            // engine, it could be overwritten before this run starts. Held
            // through the reads of the provider's per-call state below,
            // released right after them.
            var heldEngine: ObjectIdentifier?
            @MainActor func releaseEngine() {
                if let key = heldEngine {
                    heldEngine = nil
                    engineAccess.release(key, for: jobKind)
                }
            }
            @MainActor func holdEngine(_ key: ObjectIdentifier) async throws {
                markStage("wait_for_engine")
                try await engineAccess.acquire(key, for: jobKind)
                heldEngine = key
            }
            defer { releaseEngine() }
            try refuseIfModeDeleted()
            if let engine = providerCoordinator.serializedEngine(for: mode) {
                try await holdEngine(TranscriptionEngineAccess.key(for: engine))
            }

            // Select provider using the coordinator (local/cloud routing + health checks).
            markStage("select_provider")
            // Capture before provider selection reads a credential. A key edit
            // while this request is in flight makes its later outcome stale.
            let healthManager = providerCoordinator.providerHealthManager
            let credentialGeneration = healthManager?.captureTranscriptionCredentialGeneration()
            try refuseIfModeDeleted()
            let selection = try await providerCoordinator.selectProvider(for: mode, vocabulary: vocabulary)
            try refuseIfModeDeleted()
            let provider = selection.provider
            // Health feedback (issue #379): the cloud identity comes out of the
            // router's own resolution — never re-derived from the Mode here,
            // because `CloudProvider.parse(...) ?? .hyperwhisper` is a billing
            // decision with exactly one implementation. nil for local engines.
            let cloudProviderType = selection.cloudProviderType

            capturedProviderName = provider.name
            capturedModelString = mode?.model ?? "base"
            capturedUseCloud = (mode?.model ?? "base").lowercased() == "cloud"
            // The History label, from the mode as this selection read it. A
            // mode edit while the request runs must not relabel the result.
            // HyperWhisper Cloud picks its tier/model only after an awaited
            // licence lookup, so its label is rebuilt below from what the
            // call reports it sent.
            var modeLabel = mode.map { historyLabel(for: $0, providerName: provider.name) }

            // The peek above and the selection route the same way. Should they
            // ever disagree, hold the engine that actually runs this pass.
            let engineKey = TranscriptionEngineAccess.key(for: provider)
            if heldEngine != nil, heldEngine != engineKey {
                releaseEngine()
            }
            if !provider.supportsConcurrentPasses, heldEngine == nil {
                AppLogger.transcription.warning("Engine peek missed \(provider.name, privacy: .public); holding it after selection")
                try await holdEngine(engineKey)
                try refuseIfModeDeleted()
            }

            setJobState(.transcribing(provider: provider.name, progress: 0.1), for: jobKind)

            // Convert "auto" to nil for provider auto-detection — through the
            // one shared copy of that rule (#318).
            let languageArg: String? = ModeSnapshot.effectiveLanguage(mode?.language)
            capturedLanguage = languageArg ?? "auto"

            // Thread pre-captured application context to HyperWhisper Cloud provider
            // so server-side post-processing sees the user's actual app, not HyperWhisper.
            if let hwProvider = provider as? HyperWhisperCloudProvider {
                hwProvider.applicationContext = applicationContext
            }

            // Resolve post-processing mode and provider before transcription so we can
            // pre-flight the health check concurrently with the transcribe call.
            let processingMode = mode.flatMap { PostProcessingMode(rawValue: $0.postProcessingMode) } ?? .off
            let needsPostProcessing = processingMode != .off
            capturedPostProcessingMode = String(describing: processingMode)

            let resolvedPostProcessingProviderId: String = {
                if processingMode == .local {
                    return PostProcessingProvider.localLLM.rawValue
                }
                return mode?.postProcessingProvider ?? processingMode.defaultProvider?.rawValue ?? PostProcessingProvider.hyperwhisper.rawValue
            }()
            let resolvedPostProcessingProvider = PostProcessingProvider(rawValue: resolvedPostProcessingProviderId)
            capturedPostProcessingProvider = resolvedPostProcessingProviderId

            // Pre-flight the health check during transcription for providers that need it.
            // For non-HyperWhisper PP providers, shouldRunPostProcessing is guaranteed true
            // regardless of transcription result, so the check will always be needed.
            let preflightHealthCheck: Task<Void, Error>?
            if needsPostProcessing,
               let postProvider = resolvedPostProcessingProvider,
               postProvider != .hyperwhisper,
               postProvider.requiresHealthCheck {
                preflightHealthCheck = Task {
                    try await self.providerCoordinator.checkPostProcessingProviderHealth(for: mode)
                }
            } else {
                preflightHealthCheck = nil
            }

            // Auto-capture timestamps (gated by setting). Whisper produces them;
            // every other provider ignores this no-op and pays nothing.
            if self.settingsManager?.storeWordTimestamps == true {
                provider.setTimestampGranularities([.segment, .word])
            }

            markStage("transcribe")
            // HEALTH FEEDBACK (issue #379): report the real outcome of THIS call —
            // and only this call — back to the health manager. The do/catch is
            // deliberately wrapped around `transcribe(...)` alone rather than
            // reusing the outer catch further down, which also sees
            // post-processing, vocabulary and cache failures that say nothing
            // about whether the cloud provider is up.
            //
            // `TranscriptionPipeline` is `@MainActor`, so this unstructured `Task`
            // inherits main-actor isolation and the call below is a plain
            // synchronous call — no hop that could be reordered after the next
            // health probe.
            //
            // PER-CALL RESULTS (#754): `transcribeDetailed` returns this call's
            // detected language, timestamps and server-corrected text in its
            // outcome, instead of leaving them on the shared provider instance.
            // A failed attempt's diagnostics ride on `TranscriptionAttemptFailure`,
            // which is unwrapped right here: everything below, the catch included,
            // sees the provider's ORIGINAL error, exactly as before.
            let outcome: TranscriptionOutcome
            var failedAttemptProviderDiagnostics: TranscriptionAttemptDiagnostics?
            let providerClock = ContinuousClock()
            let providerStart = providerClock.now
            do {
                do {
                    outcome = try await provider.transcribeDetailed(
                        audioURL: audioURL,
                        vadTrimmed: vadTrimmed,
                        language: languageArg,
                        mode: mode,
                        vocabulary: vocabulary,
                        recordingID: recordingID
                    )
                } catch let failure as TranscriptionAttemptFailure {
                    failedAttemptProviderDiagnostics = failure.diagnostics
                    parakeetFailure = failure.parakeet
                    throw failure.underlying
                }
                _ = providerStart.duration(to: providerClock.now)
                if let cloudProviderType {
                    if let credentialGeneration {
                        healthManager?.recordTranscriptionOutcome(
                            for: cloudProviderType,
                            credentialGeneration: credentialGeneration,
                            error: nil
                        )
                    }
                }
            } catch {
                let providerAttemptMs = Self.elapsedMilliseconds(
                    providerStart.duration(to: providerClock.now)
                )
                if let transcriptionError = error as? TranscriptionError,
                   case .noSpeechDetected = transcriptionError {
                    let diagnostics = TranscriptionAttemptDiagnostics.failureSnapshot(
                        providerDiagnostics: failedAttemptProviderDiagnostics,
                        providerDisplayName: provider.name,
                        providerAttemptMs: providerAttemptMs
                    )
                    lastFailedAttemptDiagnostics = diagnostics
                    let httpStatus = diagnostics.httpStatusCode.map(String.init) ?? "unknown"
                    let responseLatencyMs = diagnostics.responseLatencyMs.map(String.init) ?? "unknown"
                    AppLogger.transcription.warning(
                        "Provider no-speech failure · source=\(diagnostics.attemptSource, privacy: .public) · provider=\(diagnostics.providerDisplayName, privacy: .public) · backendProvider=\(diagnostics.backendSTTProvider ?? "unknown", privacy: .public) · backendModel=\(diagnostics.backendSTTModel ?? "unknown", privacy: .public) · status=\(httpStatus, privacy: .public) · responseLatencyMs=\(responseLatencyMs, privacy: .public) · providerAttemptMs=\(providerAttemptMs, privacy: .public) · requestId=\(diagnostics.backendRequestId ?? "unknown", privacy: .public)"
                    )
                }
                if let cloudProviderType {
                    if let credentialGeneration {
                        healthManager?.recordTranscriptionOutcome(
                            for: cloudProviderType,
                            credentialGeneration: credentialGeneration,
                            error: error
                        )
                    }
                }
                throw error
            }

            // The engine's raw text for THIS call.
            if let label = TranscriptionLabel.forSentCloudModel(
                accuracyTier: outcome.sentAccuracyTier,
                modelId: outcome.sentModelId
            ) {
                modeLabel = label.forAnswer(reported: outcome.diagnostics?.backendSTTProvider)
            }
            let text = outcome.text

            // Timestamps produced by THIS call (nil unless the engine produced them).
            let timestamps = outcome.timestamps

            // Provider-detected language for THIS call (nil unless the provider
            // surfaces one, e.g. HyperWhisper Cloud). Used to gate filler-word
            // removal when the requested language was "auto".
            let detectedLanguage = outcome.detectedLanguage

            // The local engine's own vocabulary correction (the Parakeet
            // family's phonetic pass), run ONCE, here, after `text` is kept as
            // the raw transcript (`rawText: text` below, the History row's
            // `transcribedText`). It used to run inside the engine, together
            // with an unanchored substring pass, so the raw transcript already
            // held the swaps and every replacement row then ran a second time
            // in `applyVocabularyReplacements` below (issue #1622, as Windows
            // #1596). Everything below works on `correctedText`; the `\b` pass
            // runs once over it in whichever branch is taken.
            let correctedText = VocabularyProcessor.applyLocalEngineVocabularyCorrection(
                to: text,
                provider: provider,
                vocabulary: vocabulary
            )

            // Use server-provided AI-enhanced text when HyperWhisper Cloud returns
            // it for THIS call (every other provider returns nil).
            let hyperwhisperCloudAIText: String?
            if let aiText = outcome.serverCorrectedText {
                hyperwhisperCloudAIText = aiText
                AppLogger.transcription.info("🔄 HyperWhisper Cloud returned AI-enhanced text · chars=\(aiText.count, privacy: .public)")
            } else {
                hyperwhisperCloudAIText = nil
            }
            // Done with the engine for this call.
            releaseEngine()

            // Decide whether to run client-side AI post-processing.
            // We run it when post-processing is enabled AND:
            // - Provider is not HyperWhisper Cloud, or
            // - HyperWhisper Cloud is only used for post-processing, or
            // - HyperWhisper Cloud transcription returned no AI text.
            let isHyperwhisperTranscription = provider is HyperWhisperCloudProvider
            capturedIsHyperwhisperTranscription = isHyperwhisperTranscription
            let shouldRunPostProcessing = needsPostProcessing && (
                resolvedPostProcessingProvider != .hyperwhisper ||
                !isHyperwhisperTranscription ||
                hyperwhisperCloudAIText == nil
            )
            capturedShouldRunPostProcessing = shouldRunPostProcessing

            // Issues #1538 and #1547: `text` already holds a finished transcript
            // here. A post-processing pre-flight that fails — the LOCAL LLM
            // runtime cannot start (#1538), or a cloud / BYOK post-processing
            // provider fails its health check (#1547: bad key, endpoint down) —
            // must not throw that transcript away. It skips the AI step instead,
            // the same way `AIPostProcessor` does when the provider fails
            // mid-pass, and the user hears about it through the same non-fatal
            // channel. Cancellation still ends the run. The SPEECH provider's
            // health check is not here: it runs in `selectProvider` above,
            // before any transcript exists, and still fails the run.
            var postProcessingPreflightFailure: TranscriptionError?
            if shouldRunPostProcessing {
                markStage("post_processing_health_check")
                postProcessingPreflightFailure = try await Self.awaitPostProcessingPreflight {
                    if let preflightHealthCheck {
                        try await preflightHealthCheck.value
                    } else {
                        try await self.providerCoordinator.checkPostProcessingProviderHealth(for: mode)
                    }
                }
            }
            if let postProcessingPreflightFailure {
                AppLogger.transcription.warning(
                    "Post-processing pre-flight failed with a non-fatal error; keeping the raw transcript and skipping AI post-processing · error=\(AppLogger.errorSummary(postProcessingPreflightFailure), privacy: .public)"
                )
                // Only report the skip when the raw transcript is what the user
                // gets. Server-side AI text, when present, is used below and
                // never needed the client-side post-processing provider.
                if hyperwhisperCloudAIText == nil {
                    reportNonFatalPostProcessingPreflightFailure(
                        postProcessingPreflightFailure,
                        providerDisplayName: resolvedPostProcessingProvider?.displayName ?? resolvedPostProcessingProviderId
                    )
                }
                // Issue #1547: before the skip, a cloud / BYOK pre-flight failure
                // left this function and reached the `catch` below, which
                // captured it in Sentry when `shouldCaptureTranscriptionErrorInSentry`
                // says so (a pre-flight `.unauthorized` is the HYPERWHISPER-T2
                // signal). Absorbing it must not silence that. Same filter, same
                // sanitised error, same fingerprint, so the events stay in the
                // issue they always grouped into; the `post_processing_preflight`
                // tag marks the ones where the transcript was kept. Only enum and
                // category values are sent — never the transcript, the error
                // text or the Mode's name.
                if AppLogger.isErrorLoggingEnabled,
                   shouldCaptureTranscriptionErrorInSentry(postProcessingPreflightFailure) {
                    let classification = classifyTranscriptionError(postProcessingPreflightFailure)
                    var preflightTags: [String: String] = [
                        "component": "transcription",
                        "error_class": classification.category,
                        "error_stage": stage,
                        "post_processing_preflight": "non_fatal"
                    ]
                    if let httpStatus = classification.httpStatus {
                        preflightTags["error_http_status"] = String(httpStatus)
                    }
                    SentryService.capture(
                        error: Self.sentrySafeTranscriptionError(postProcessingPreflightFailure),
                        message: "TranscriptionPipeline post-processing pre-flight failed (non-fatal, raw transcript kept)",
                        extras: [
                            "errorCategory": classification.category,
                            "errorKind": classification.kind,
                            "postProcessingProvider": resolvedPostProcessingProvider?.rawValue ?? "unknown",
                            "isHyperwhisperTranscription": isHyperwhisperTranscription
                        ],
                        tags: preflightTags,
                        fingerprint: Self.sentryFingerprintForTranscriptionFailure(
                            classification: classification,
                            stage: stage
                        )
                    )
                }
            }
            let runClientPostProcessing = shouldRunPostProcessing && postProcessingPreflightFailure == nil

            AppLogger.transcription.info("🔍 Post-processing check:")
            // The Mode's name is NOT logged here (issue #795). This line is
            // `.info`, and `AppLogger.getRecentLogs` runs `log show` with no
            // `--info` and no `--debug`, so an `.info` record does NOT reach the
            // `recent_logs` extra today. The name is gone for the simpler
            // reason that it is free text the user typed, and the level of a log
            // line is something a later change can raise. Do not read this
            // comment as "`.info` is a channel to Sentry".
            AppLogger.transcription.info("  - Preset: \(reportedModePreset)")
            AppLogger.transcription.info("  - postProcessingMode value: \(processingMode.rawValue) (0=off, 1=cloud, 2=local)")
            AppLogger.transcription.info("  - needsPostProcessing: \(needsPostProcessing)")
            AppLogger.transcription.info("  - aiPostProcessor exists: \(self.aiPostProcessor != nil)")
            AppLogger.transcription.info("  - resolved postProcessingProvider: \(resolvedPostProcessingProviderId)")
            AppLogger.transcription.info("  - shouldRunPostProcessing: \(shouldRunPostProcessing)")

            let finalText: String
            if let aiText = hyperwhisperCloudAIText {
                // Branch: server-side AI already applied.
                finalText = vocabularyProcessor.applyVocabularyReplacements(aiText, mode: mode)
                AppLogger.transcription.info("✅ Using HyperWhisper Cloud AI-enhanced text with vocabulary replacements applied")
            } else if runClientPostProcessing {
                // A cancelled engine can still return text after the job went idle.
                try Task.checkCancellation()
                setJobState(.postProcessing, for: jobKind)
                // A file job moves the shared `recordingState` only while it is
                // the one showing it, so it never relabels a dictation (#1425).
                // No run moves it once a newer flow owns it, or once it is
                // cancelled: the post-processing health check is not reached
                // by the cancel, so a superseded retry gets here and would set
                // `.postProcessing` over a new recording (#1394).
                if Self.mayShowPostProcessingState(
                    jobKind: jobKind,
                    dictationRunning: runningTasks[.dictation] != nil,
                    recordingState: appState?.recordingState,
                    sessionGenerationAtStart: sessionGenerationAtStart,
                    currentSessionGeneration: appState?.transcriptionSessionGeneration,
                    isCancelled: Task.isCancelled
                ) {
                    appState?.recordingState = .postProcessing
                }
                markStage("post_processing")

                let aiProcessedText: String
                if let processor = self.aiPostProcessor {
                    let providerName = resolvedPostProcessingProvider?.displayName ?? resolvedPostProcessingProviderId
                    AppLogger.transcription.info("✅ Starting AI post-processing with provider: \(providerName, privacy: .public)")
                    aiProcessedText = try await RecordingID.$current.withValue(recordingID) {
                        try await processor.performAIPostProcessingPreservingBreaks(
                            text: correctedText,
                            mode: mode,
                            applicationContext: applicationContext
                        )
                    }
                } else {
                    AppLogger.transcription.warning("⚠️ Post-processing needed but aiPostProcessor is nil! Check initialization.")
                    aiProcessedText = correctedText
                }

                // Apply vocabulary replacements after AI processing.
                finalText = vocabularyProcessor.applyVocabularyReplacements(aiProcessedText, mode: mode)
            } else {
                // Branch: no post-processing — off, handled by HyperWhisper
                // Cloud, or skipped because the post-processing pre-flight
                // failed (issues #1538, #1547). The kept transcript gets exactly
                // the deterministic clean-up a post-processing-off run gets.
                if postProcessingPreflightFailure != nil {
                    AppLogger.transcription.info("ℹ️ AI post-processing skipped: the post-processing provider failed its pre-flight; saving the raw transcript")
                } else if needsPostProcessing {
                    AppLogger.transcription.info("ℹ️ Post-processing handled by HyperWhisper Cloud; skipping client-side step")
                } else {
                    AppLogger.transcription.info("ℹ️ Post-processing skipped (mode setting = \(mode?.postProcessingMode ?? -1) or nil mode)")
                }
                let withoutFillers = settingsManager?.removeFillerWords == false
                    ? correctedText
                    : TranscriptionTextProcessing.removeFillerWords(correctedText, language: detectedLanguage ?? languageArg)
                // Honor dictated break commands ("new line" / "new paragraph")
                // in the batch path too — they were streaming-only, so with AI
                // post-processing off they were silently dropped (issue #1).
                let withCommands = TranscriptionTextProcessing.processVoiceCommands(withoutFillers)
                // Vocabulary replacements are the user's own spelling corrections and
                // are independent of any AI step, so they must apply here too (issue
                // #80). Applied last, mirroring the two post-processing branches
                // above; deliberately not hoisted out of the if/else, because those
                // branches would then run replacements twice and pairs aren't
                // guaranteed idempotent when one entry's output is another's input.
                finalText = vocabularyProcessor.applyVocabularyReplacements(withCommands, mode: mode)
            }

            markStage("cache_result")
            markStage("finalize")

            // Determine if post-processing occurred and by which provider.
            let wasPostProcessed: Bool
            let postProcessingProvider: String?
            let postProcessingSkipped: Bool

            if hyperwhisperCloudAIText != nil {
                wasPostProcessed = true
                postProcessingProvider = "hyperwhisper"
                postProcessingSkipped = false
            } else if postProcessingPreflightFailure != nil {
                // The AI step never ran, so `didMutateLastRun` would only be a
                // leftover from an earlier run. Report the skip directly.
                wasPostProcessed = false
                postProcessingProvider = nil
                postProcessingSkipped = true
            } else if shouldRunPostProcessing {
                // HONEST SIGNAL: only mark wasPostProcessed if AIPostProcessor actually ran an
                // LLM and returned mutated text. When the local runtime is dead or a catch
                // swallowed the error and returned the raw transcript, didMutateLastRun stays
                // false and we report `postProcessingSkipped=true` so the log line reflects reality.
                let didMutate = self.aiPostProcessor?.didMutateLastRun ?? false
                wasPostProcessed = didMutate
                postProcessingProvider = didMutate ? resolvedPostProcessingProviderId : nil
                postProcessingSkipped = !didMutate
            } else {
                wasPostProcessed = false
                postProcessingProvider = nil
                postProcessingSkipped = false
            }

            let result = TranscriptionResult(
                text: finalText,
                rawText: text,
                timestamp: Date(),
                duration: 0,
                mode: mode,
                provider: provider.name,
                wasPostProcessed: wasPostProcessed,
                postProcessingProvider: postProcessingProvider,
                postProcessingSkipped: postProcessingSkipped,
                timestamps: timestamps,
                modeLabel: modeLabel
            )

            return result
        }

        runningTasks[jobKind] = task

        do {
            let result = try await Self.value(of: task)
            // A step that ignores the cancel still returns text. Nobody may
            // paste or save it (#3115).
            if task.isCancelled || Task.isCancelled { throw CancellationError() }
            lastTranscription = result
            // As in the cancel branch below: a superseded run that still
            // finishes must not idle the pipeline under the newer run (#1743).
            if runningTasks[jobKind] == task {
                runningTasks[jobKind] = nil
                setJobState(.idle, for: jobKind)
            }

            let now = Date()
            await reportTranscriptionCompleted(
                result, now: now, audioDurationTask: audioDurationTask,
                transcriptionStart: transcriptionStart,
                stage: stage, stageStart: stageStart, stageTimeline: stageTimeline,
                mode: mode, recordingSession: recordingSession, reportedModePreset: reportedModePreset,
                capturedProviderName: capturedProviderName, capturedLanguage: capturedLanguage,
                capturedPostProcessingMode: capturedPostProcessingMode,
                capturedPostProcessingProvider: capturedPostProcessingProvider,
                capturedShouldRunPostProcessing: capturedShouldRunPostProcessing,
                capturedIsHyperwhisperTranscription: capturedIsHyperwhisperTranscription
            )

            return result
        } catch let caught {
            // Selection can fail before transcribeDetailed gets a chance to run.
            let failure = caught as? TranscriptionAttemptFailure
            let error = failure?.underlying ?? caught
            if let snapshot = failure?.parakeet {
                parakeetFailure = snapshot
                capturedProviderName = ParakeetProvider.engineName
            }
            // A cancelled run is not a failure, whatever the engine threw on the
            // way out: local Whisper reports its abort as `streamingInterrupted`
            // (#1743), which must not reach Sentry or the error state.
            if error is CancellationError || task.isCancelled {
                // Only the run that still owns the pipeline resets it. A run a
                // newer dictation took over (#1425) now aborts within a window,
                // so its cancel lands while the newer run is transcribing, and
                // `.idle` there would let a third request skip the takeover.
                if runningTasks[jobKind] == task {
                    runningTasks[jobKind] = nil
                    setJobState(.idle, for: jobKind)
                }
                throw CancellationError()
            } else {
                // The phase the run was in when it failed, read before the
                // `.error` overwrite below. Read after it, the Sentry extra
                // would always say `error` (issue #805).
                let stateAtFailure = jobStates[jobKind] ?? state
                // Only the run that still owns its kind reports the failure:
                // a superseded run must not show its error over the newer run.
                if runningTasks[jobKind] == task {
                    runningTasks[jobKind] = nil
                    setJobState(.error(message: error.localizedDescription), for: jobKind)
                }
                captureTranscriptionFailureInSentry(
                    error, audioURL: audioURL, stateAtFailure: stateAtFailure,
                    parakeetFailure: parakeetFailure,
                    transcriptionStart: transcriptionStart,
                    stage: stage, stageStart: stageStart, stageTimeline: stageTimeline,
                    mode: mode, recordingSession: recordingSession, reportedModePreset: reportedModePreset,
                    capturedProviderName: capturedProviderName, capturedLanguage: capturedLanguage,
                    capturedModelString: capturedModelString, capturedUseCloud: capturedUseCloud,
                    capturedPostProcessingMode: capturedPostProcessingMode,
                    capturedPostProcessingProvider: capturedPostProcessingProvider,
                    capturedShouldRunPostProcessing: capturedShouldRunPostProcessing,
                    capturedIsHyperwhisperTranscription: capturedIsHyperwhisperTranscription
                )
            }
            throw error
        }
    }

    /// Resolve audio duration concurrently with the transcription itself so it
    /// doesn't add latency to the hot path. Prefers the caller-supplied duration
    /// (e.g. the VAD-trimmed length the audio pipeline already computed) and
    /// falls back to reading the file directly for callers that don't have it.
    private static func makeAudioDurationTask(audioURL: URL, audioDurationSeconds: TimeInterval?) -> Task<Double, Never> {
        Task<Double, Never> {
            if let audioDurationSeconds, audioDurationSeconds > 0 { return audioDurationSeconds }
            let asset = AVURLAsset(url: audioURL)
            guard let durationCM = try? await asset.load(.duration) else { return 0 }
            let seconds = CMTimeGetSeconds(durationCM)
            return seconds.isFinite && seconds > 0 ? seconds : 0
        }
    }

    nonisolated static func slowTranscriptionThresholds(
        isLocalLLM: Bool,
        wasPostProcessed: Bool,
        audioDurationSeconds: Double
    ) -> (baseMs: Int, effectiveMs: Int, durationAllowanceMs: Int) {
        // Base thresholds cover fixed overhead (network round-trip, model warmup,
        // queueing). HYPERWHISPER-P3: these used to be flat cutoffs, so a routine
        // multi-minute dictation (which legitimately takes longer to transcribe
        // than a 10s clip) tripped the same 8s bar as a 10s clip and flooded
        // Sentry with "slow" events that were really just long recordings.
        // `slowTranscriptionPerAudioSecondMs` adds an allowance proportional to
        // the audio actually sent to the provider, so the bar scales with input
        // size instead of penalizing longer (but proportionally fast) calls.
        let slowTranscriptionThresholdMs = 8_000
        let slowTranscriptionWithPostProcessingThresholdMs = 15_000
        let slowTranscriptionWithLocalLLMThresholdMs = 45_000
        let slowTranscriptionPerAudioSecondMs = 150.0

        let durationAllowanceMs = Int(audioDurationSeconds * slowTranscriptionPerAudioSecondMs)
        let baseThreshold: Int
        if isLocalLLM {
            baseThreshold = slowTranscriptionWithLocalLLMThresholdMs
        } else if wasPostProcessed {
            baseThreshold = slowTranscriptionWithPostProcessingThresholdMs
        } else {
            baseThreshold = slowTranscriptionThresholdMs
        }
        let effectiveThreshold = baseThreshold + durationAllowanceMs
        return (baseThreshold, effectiveThreshold, durationAllowanceMs)
    }

    private func reportTranscriptionCompleted(
        _ result: TranscriptionResult,
        now: Date,
        audioDurationTask: Task<Double, Never>,
        transcriptionStart: Date,
        stage: String,
        stageStart: Date,
        stageTimeline: [String],
        mode: Mode?,
        recordingSession: RecordingSession?,
        reportedModePreset: String,
        capturedProviderName: String,
        capturedLanguage: String,
        capturedPostProcessingMode: String,
        capturedPostProcessingProvider: String,
        capturedShouldRunPostProcessing: Bool,
        capturedIsHyperwhisperTranscription: Bool
    ) async {
        let totalElapsedMs = Int(now.timeIntervalSince(transcriptionStart) * 1000)
        let currentStageElapsedMs = Int(now.timeIntervalSince(stageStart) * 1000)
        let stageTimelineSnapshot = stageTimeline + ["\(stage)=\(currentStageElapsedMs)ms@\(totalElapsedMs)ms (completed)"]
        let stageTimelineSummary = stageTimelineSnapshot.joined(separator: " | ")
        let skippedSuffix = result.postProcessingSkipped ? " · postProcessingSkipped=true" : ""
        let logMessage =
            "Transcription completed · provider=\(capturedProviderName) · modePreset=\(reportedModePreset) · totalMs=\(totalElapsedMs) · postProcessed=\(result.wasPostProcessed)\(skippedSuffix) · stageTimeline=\(stageTimelineSummary)"

        let wasPostProcessed = result.wasPostProcessed
        let isLocalLLM = result.postProcessingProvider == PostProcessingProvider.localLLM.rawValue
        let audioDurationSecondsResolved = await audioDurationTask.value
        let (baseThreshold, effectiveThreshold, durationAllowanceMs) = Self.slowTranscriptionThresholds(
            isLocalLLM: isLocalLLM,
            wasPostProcessed: wasPostProcessed,
            audioDurationSeconds: audioDurationSecondsResolved
        )
        if totalElapsedMs >= effectiveThreshold {
            AppLogger.transcription.warning("\(logMessage, privacy: .public)")
            if AppLogger.isErrorLoggingEnabled {
                // Successful slow transcriptions are expected for longer audio,
                // cloud providers, and post-processing. Keep local diagnostics
                // without creating high-volume non-actionable Sentry issues.
                SentryService.addBreadcrumb(
                    message: "slow_transcription_completed",
                    category: "transcription.performance",
                    level: .warning,
                    data: Self.slowTranscriptionBreadcrumbData(
                        modePreset: reportedModePreset,
                        modeIsSystemProvided: mode?.isSystemProvided ?? false,
                        actualProvider: capturedProviderName,
                        language: capturedLanguage,
                        postProcessingMode: capturedPostProcessingMode,
                        postProcessingProvider: capturedPostProcessingProvider,
                        shouldRunPostProcessing: capturedShouldRunPostProcessing,
                        wasPostProcessed: wasPostProcessed,
                        isHyperwhisperTranscription: capturedIsHyperwhisperTranscription,
                        totalElapsedMs: totalElapsedMs,
                        effectiveThresholdMs: effectiveThreshold,
                        baseThresholdMs: baseThreshold,
                        audioDurationSeconds: audioDurationSecondsResolved,
                        durationAllowanceMs: durationAllowanceMs,
                        finalStage: stage,
                        stageTimeline: stageTimelineSnapshot,
                        recordingSessionID: recordingSession?.id?.uuidString ?? "nil"
                    )
                )
            }
        } else {
            AppLogger.transcription.info("\(logMessage, privacy: .public)")
        }
    }

    private func captureTranscriptionFailureInSentry(
        _ error: Error,
        audioURL: URL,
        stateAtFailure: TranscriptionState,
        parakeetFailure: ParakeetProvider.FailureDiagnostics?,
        transcriptionStart: Date,
        stage: String,
        stageStart: Date,
        stageTimeline: [String],
        mode: Mode?,
        recordingSession: RecordingSession?,
        reportedModePreset: String,
        capturedProviderName: String,
        capturedLanguage: String,
        capturedModelString: String,
        capturedUseCloud: Bool,
        capturedPostProcessingMode: String,
        capturedPostProcessingProvider: String,
        capturedShouldRunPostProcessing: Bool,
        capturedIsHyperwhisperTranscription: Bool
    ) {
        if AppLogger.isErrorLoggingEnabled {
            // Include audio + provider context for diagnostics.
            let fileExists = FileManager.default.fileExists(atPath: audioURL.path)
            let fileReadable = FileManager.default.isReadableFile(atPath: audioURL.path)
            let fileSize = (try? FileManager.default.attributesOfItem(atPath: audioURL.path)[.size] as? Int64) ?? -1
            let classification = classifyTranscriptionError(error)
            let now = Date()
            let totalElapsedMs = Int(now.timeIntervalSince(transcriptionStart) * 1000)
            let currentStageElapsedMs = Int(now.timeIntervalSince(stageStart) * 1000)
            let stageTimelineSnapshot = stageTimeline + ["\(stage)=\(currentStageElapsedMs)ms@\(totalElapsedMs)ms (failed)"]

            var extras = Self.transcriptionFailureExtras(
                modePreset: reportedModePreset,
                modeIsSystemProvided: mode?.isSystemProvided ?? false,
                actualProvider: capturedProviderName,
                modelString: capturedModelString,
                useCloud: capturedUseCloud,
                language: capturedLanguage,
                postProcessingMode: capturedPostProcessingMode,
                postProcessingProvider: capturedPostProcessingProvider,
                shouldRunPostProcessing: capturedShouldRunPostProcessing,
                isHyperwhisperTranscription: capturedIsHyperwhisperTranscription,
                audioURL: audioURL,
                fileExists: fileExists,
                fileReadable: fileReadable,
                fileSizeBytes: fileSize,
                error: error,
                classification: classification,
                stage: stage,
                stageElapsedMs: currentStageElapsedMs,
                totalElapsedMs: totalElapsedMs,
                stageTimeline: stageTimelineSnapshot,
                transcriptionState: stateAtFailure,
                recordingSessionID: recordingSession?.id?.uuidString ?? "nil"
            )

            // The status also goes on a TAG, not just an extra. Sentry's
            // server-side scrubbing turns the `errorCategory` /
            // `errorKind` extras into "[Filtered]" on exactly the auth
            // events HYPERWHISPER-T2 is made of, while the `error_class`
            // tag carrying the same value survives. A tag is also the
            // only form you can search and group by, which is the whole
            // point of separating the 401s from the 403s. Low
            // cardinality: an HTTP status, or absent.
            var errorTags: [String: String] = [
                "component": "transcription",
                "error_class": classification.category,
                "error_stage": stage
            ]
            if let httpStatus = classification.httpStatus {
                errorTags["error_http_status"] = String(httpStatus)
            }

            if let parakeetFailure {
                errorTags.merge(parakeetFailure.tags) { _, value in value }
                extras["model_files_present"] = parakeetFailure.filesPresent
            }

            if shouldCaptureTranscriptionErrorInSentry(error, parakeetFailure: parakeetFailure) {
                SentryService.capture(
                    error: Self.sentrySafeTranscriptionError(error),
                    message: "TranscriptionPipeline.transcribeWithDetails failed",
                    extras: extras,
                    tags: errorTags,
                    fingerprint: Self.sentryFingerprintForTranscriptionFailure(
                        classification: classification,
                        stage: stage
                    )
                )
            }
        }
    }

    /// Records `kind`'s state and publishes the merged one (#1425).
    func setJobState(_ newState: TranscriptionState, for kind: TranscriptionJobKind) {
        jobStates[kind] = newState
        state = TranscriptionState.merged(written: newState, perKind: jobStates)
    }

    /// True while a run of a kind other than `kind` is in flight.
    func hasRunningJob(otherThan kind: TranscriptionJobKind) -> Bool {
        runningTasks.contains { $0.key != kind }
    }

    /// True when the manager can accept a new transcription request.
    func state_isReadyForTranscription() -> Bool {
        switch state {
        case .idle, .error:
            return true
        default:
            return false
        }
    }

    // MARK: - Post-processing pre-flight (issues #1538, #1547)

    /// Whether a post-processing pre-flight failure may be absorbed once a
    /// transcript exists: the transcript is kept and the AI step is skipped.
    ///
    /// Exactly the errors `TranscriptionProviderRouter.checkPostProcessingProviderHealth`
    /// throws for an unhealthy post-processing provider qualify:
    /// - `.localRuntimeUnavailable` — `runLocalLLMHealthCheck`, every way the
    ///   embedded llama-server can fail to start (issue #1538).
    /// - `.unauthorized`, `.transientNetwork`, `.modelNotDownloaded`,
    ///   `.providerNotAvailable` — `errorForHealthStatus`, a cloud or BYOK
    ///   post-processing provider that failed its health check (issue #1547).
    ///   `AIPostProcessor` already keeps the raw transcript when the same
    ///   provider fails during the pass; the pre-flight now agrees with it.
    ///
    /// Everything else stays fatal: cancellation (a user cancel is not a
    /// provider failure), any error that is not a `TranscriptionError`, and
    /// any `TranscriptionError` case the health check does not produce — a new
    /// throw site has to opt in here, not inherit the skip by accident.
    ///
    /// The SPEECH provider's health check builds the same errors (through the
    /// shared core's preflight, `TranscriptionProviderRouter.preflightCloudProvider`),
    /// but it runs in `selectProvider` before any transcript exists and never
    /// passes through this decision.
    nonisolated static func isNonFatalPostProcessingPreflightError(_ error: Error) -> Bool {
        guard let transcriptionError = error as? TranscriptionError else { return false }
        switch transcriptionError {
        case .localRuntimeUnavailable,
             .unauthorized,
             .transientNetwork,
             .modelNotDownloaded,
             .providerNotAvailable:
            return true
        default:
            return false
        }
    }

    /// Await a post-processing pre-flight after the transcript exists.
    ///
    /// - Returns: `nil` when the check passed, or the non-fatal error to report
    ///   when the run should keep its raw transcript and skip AI post-processing.
    /// - Throws: every pre-flight error that is not non-fatal, unchanged — and
    ///   a `CancellationError` for ANY pre-flight failure when the run itself
    ///   has been cancelled. A health probe that failed because the user
    ///   cancelled (or the run was superseded) cannot turn the cancel into a
    ///   saved `completed` row, and it cannot turn it into a provider failure
    ///   either: callers' `catch is CancellationError` arms take the quiet
    ///   cancel path, with no "API key rejected" toast, no failed row and no
    ///   Sentry event. A `CancellationError` from the check itself is
    ///   rethrown as is. The concurrent pre-flight is an unstructured `Task`
    ///   the run does not cancel, so its `.value` can surface the provider's
    ///   own error after a cancel — this is the place that catches that.
    static func awaitPostProcessingPreflight(
        _ check: () async throws -> Void
    ) async throws -> TranscriptionError? {
        do {
            try await check()
            return nil
        } catch {
            if Task.isCancelled {
                if error is CancellationError { throw error }
                throw CancellationError()
            }
            guard isNonFatalPostProcessingPreflightError(error),
                  let transcriptionError = error as? TranscriptionError else {
                throw error
            }
            return transcriptionError
        }
    }

    /// Whether a run that reached client-side post-processing may set the
    /// shared `recordingState` to `.postProcessing` (#1394).
    ///
    /// - A cancelled run never does. Its post-processing health check is an
    ///   unstructured task the cancel does not reach, so a run can get past it
    ///   after the cancel.
    /// - A run whose session a newer flow took over never does: a new
    ///   recording, a newer pending-file retry or a file import bumps
    ///   `AppState.transcriptionSessionGeneration` before it starts, so the
    ///   state is that flow's now. Checking `.transcribing` alone would not do:
    ///   a newer retry that supersedes an older one is `.transcribing` too.
    /// - Otherwise, as before (#1425): a dictation does; a file job only while
    ///   no dictation runs and it is the one showing `.transcribing`.
    ///
    /// `nil` generations mean no `AppState`; the write is then a no-op anyway.
    nonisolated static func mayShowPostProcessingState(
        jobKind: TranscriptionJobKind,
        dictationRunning: Bool,
        recordingState: RecordingState?,
        sessionGenerationAtStart: UInt64?,
        currentSessionGeneration: UInt64?,
        isCancelled: Bool
    ) -> Bool {
        guard !isCancelled else { return false }
        guard sessionGenerationAtStart == currentSessionGeneration else { return false }
        if jobKind == .dictation { return true }
        return !dictationRunning && recordingState == .transcribing
    }

    /// Surface a non-fatal post-processing failure through the channel
    /// `AIPostProcessor` uses for the same failure (`onPostProcessingError`,
    /// wired to the inline error toast in `setupAIPostProcessor()`).
    func reportNonFatalPostProcessingError(_ error: TranscriptionError) {
        if let report = aiPostProcessor?.onPostProcessingError {
            report(error)
        } else {
            appState?.showInlineError(error)
        }
    }

    /// The inline toast text for a cloud / BYOK post-processing pre-flight
    /// failure that was absorbed (issue #1547), or `nil` for any other error.
    ///
    /// The error's own `localizedDescription` is the copy for a FAILED
    /// dictation ("Network error: Provider unreachable", "Please download a
    /// model first"), and two of the four cases do not carry the provider at
    /// all. Here the dictation succeeded, so the toast names the
    /// post-processing provider and the problem, and says the raw transcript
    /// was kept — the shape `transcription.error.localRuntimeUnavailable`
    /// already uses for the local runtime. The four cases are exactly what
    /// `TranscriptionProviderRouter.errorForHealthStatus` returns; that
    /// function and the error enum are untouched, so the SPEECH provider's
    /// health-check copy and the Local API mapping do not change.
    ///
    /// - Parameter localize: key → format string; tests pass the English Base
    ///   values so the result does not depend on the test process's language.
    nonisolated static func postProcessingPreflightToastMessage(
        for error: TranscriptionError,
        providerDisplayName: String,
        localize: (String) -> String = { $0.localized }
    ) -> String? {
        let key: String
        switch error {
        case .unauthorized:
            key = "transcription.error.postProcessingPreflight.unauthorized"
        case .transientNetwork:
            key = "transcription.error.postProcessingPreflight.unreachable"
        case .modelNotDownloaded:
            key = "transcription.error.postProcessingPreflight.notInstalled"
        case .providerNotAvailable:
            key = "transcription.error.postProcessingPreflight.unavailable"
        default:
            return nil
        }
        return String(format: localize(key), providerDisplayName)
    }

    /// Surface an absorbed post-processing pre-flight failure. A cloud / BYOK
    /// health-check failure gets the provider-naming copy above, with the
    /// error's own Open Settings rule (a rejected key offers Settings); every
    /// other error (`.localRuntimeUnavailable`, whose copy already says the
    /// transcript was kept) goes through `reportNonFatalPostProcessingError`
    /// unchanged.
    func reportNonFatalPostProcessingPreflightFailure(
        _ error: TranscriptionError,
        providerDisplayName: String
    ) {
        guard let message = Self.postProcessingPreflightToastMessage(
            for: error,
            providerDisplayName: providerDisplayName
        ) else {
            reportNonFatalPostProcessingError(error)
            return
        }
        appState?.showInlineError(message: message, showSettingsButton: error.showSettingsButton)
    }

    /// Build the Sentry `extras` payload for a transcription failure.
    ///
    /// Lifted out of the `catch` block so the key set is testable
    /// (`TranscriptionFailureExtrasTests`), mirroring the Windows assertion in
    /// `HyperWhisper.SmokeTests/Program.cs`. No behaviour change.
    ///
    /// **`modeName` is deliberately absent and must not come back (issue #795).**
    /// A Mode's `name` is free text the user typed — the app itself only ever
    /// writes one name, the seeded default — and people name a Mode after what
    /// they dictate into it, so the value is user content, not metadata. Do not
    /// truncate it (a truncated mode name is still the mode name) and do not
    /// hash it (a hash is a stable per-person identifier). `modePreset` is the
    /// enum and answers the only diagnostic question the field was there for:
    /// which kind of Mode was running.
    ///
    /// `modePreset` must arrive already mapped through
    /// `PresetType.reportingValue(for:)`. `Mode.preset` is an unvalidated
    /// `String` column, so the raw value is free text too — passing it straight
    /// through here would swap one user-content field for another. This builder
    /// re-checks the value with `PresetType.sanitizedReportingValue(_:)` anyway,
    /// so a call site that forgets cannot put free text in a Sentry payload.
    ///
    /// Every key here must be on `SentryService.allowedExtraKeys`, or
    /// `beforeSend` replaces its String value with `[redacted]` (issue #805).
    ///
    /// `nonisolated` on purpose: `TranscriptionPipeline` is `@MainActor`, and a
    /// pure payload builder must stay callable from a non-isolated test.
    /// `Mode` is kept out of the signature because a managed object is not
    /// `Sendable`; the caller does the two reads.
    nonisolated static func transcriptionFailureExtras(
        modePreset: String,
        modeIsSystemProvided: Bool,
        actualProvider: String,
        modelString: String,
        useCloud: Bool,
        language: String,
        postProcessingMode: String,
        postProcessingProvider: String,
        shouldRunPostProcessing: Bool,
        isHyperwhisperTranscription: Bool,
        audioURL: URL,
        fileExists: Bool,
        fileReadable: Bool,
        fileSizeBytes: Int64,
        error: Error,
        classification: TranscriptionErrorClassification,
        stage: String,
        stageElapsedMs: Int,
        totalElapsedMs: Int,
        stageTimeline: [String],
        transcriptionState: TranscriptionState,
        recordingSessionID: String
    ) -> [String: Any] {
        var extras: [String: Any] = [
            "actualProvider": actualProvider,
            "modelString": modelString,
            "useCloud": useCloud,
            // Re-checked at the boundary, not trusted from the caller: this is
            // the last line before the value reaches Sentry, and it is the only
            // guard that still holds if a future call site regresses to handing
            // over the raw `Mode.preset` column (issue #795).
            "modePreset": PresetType.sanitizedReportingValue(modePreset),
            "modeIsSystemProvided": modeIsSystemProvided,
            "language": language,
            "postProcessingMode": postProcessingMode,
            "postProcessingProvider": postProcessingProvider,
            "shouldRunPostProcessing": shouldRunPostProcessing,
            "isHyperwhisperTranscription": isHyperwhisperTranscription,
            // The recording path is deliberately absent. It is
            // `~/Documents/hyperwhisper/recordings/...`, so it
            // carries the account name — HYPERWHISPER-T2 events
            // shipped real user names in this extra for months.
            // `fileExists` / `fileReadable` / `fileSizeBytes` /
            // `fileExtension` below answer every question the path
            // was there to answer.
            "fileExists": fileExists,
            "fileReadable": fileReadable,
            "fileSizeBytes": fileSizeBytes,
            "fileExtension": AudioConstants.diagnosticAudioFormat(audioURL.pathExtension),
            "usedCAFFallback": audioURL.pathExtension.lowercased() == "caf",
            "errorType": String(describing: type(of: error)),
            "errorDomain": (error as NSError).domain,
            "errorCode": (error as NSError).code,
            "errorCategory": classification.category,
            "errorKind": classification.kind,
            "errorRetryable": classification.retryable,
            "errorStage": stage,
            "stageElapsedMs": stageElapsedMs,
            "totalElapsedMs": totalElapsedMs,
            "stageTimeline": stageTimeline,
            // The case name only. An `.error(message:)` state carries an
            // error's `localizedDescription`, and that text can hold a file
            // name, a path or a provider's response (issue #805). `transcriptionState` is on Sentry's allow-list, so
            // the value has to be safe on its own.
            "transcriptionState": transcriptionState.reportingName,
            "recordingSessionID": recordingSessionID
        ]
        if let httpStatus = classification.httpStatus {
            extras["errorHttpStatus"] = httpStatus
        }
        return extras
    }

    /// Build the `slow_transcription_completed` breadcrumb payload.
    ///
    /// Lifted out of the call site for the same reason as
    /// `transcriptionFailureExtras(...)`: while it was an inline dictionary
    /// literal no test could reach it, so re-adding the Mode's name here stayed
    /// green. No behaviour change.
    ///
    /// **`modeName` is deliberately absent and must not come back (issue #795),**
    /// for the same reasons spelled out on `transcriptionFailureExtras(...)`.
    /// This payload is a breadcrumb, and `SentryService.beforeSend` sets
    /// `event.breadcrumbs = nil`, so it does not leave the machine TODAY — that
    /// is one line in shared code away from changing, which is exactly why the
    /// name must not sit here waiting.
    ///
    /// `modePreset` must arrive already mapped through
    /// `PresetType.reportingValue(for:)`; the raw `Mode.preset` column is
    /// unvalidated free text. Re-checked here with
    /// `PresetType.sanitizedReportingValue(_:)` for the same reason as
    /// `transcriptionFailureExtras(...)`.
    nonisolated static func slowTranscriptionBreadcrumbData(
        modePreset: String,
        modeIsSystemProvided: Bool,
        actualProvider: String,
        language: String,
        postProcessingMode: String,
        postProcessingProvider: String,
        shouldRunPostProcessing: Bool,
        wasPostProcessed: Bool,
        isHyperwhisperTranscription: Bool,
        totalElapsedMs: Int,
        effectiveThresholdMs: Int,
        baseThresholdMs: Int,
        audioDurationSeconds: TimeInterval,
        durationAllowanceMs: Int,
        finalStage: String,
        stageTimeline: [String],
        recordingSessionID: String
    ) -> [String: Any] {
        let data: [String: Any] = [
            "actualProvider": actualProvider,
            // Re-checked at the boundary — see `transcriptionFailureExtras`.
            "modePreset": PresetType.sanitizedReportingValue(modePreset),
            "modeIsSystemProvided": modeIsSystemProvided,
            "language": language,
            "postProcessingMode": postProcessingMode,
            "postProcessingProvider": postProcessingProvider,
            "shouldRunPostProcessing": shouldRunPostProcessing,
            "wasPostProcessed": wasPostProcessed,
            "isHyperwhisperTranscription": isHyperwhisperTranscription,
            "totalElapsedMs": totalElapsedMs,
            "effectiveThresholdMs": effectiveThresholdMs,
            "baseThresholdMs": baseThresholdMs,
            "audioDurationSeconds": audioDurationSeconds,
            "durationAllowanceMs": durationAllowanceMs,
            "finalStage": finalStage,
            "stageTimeline": stageTimeline,
            "recordingSessionID": recordingSessionID
        ]
        return data
    }

    /// Awaits `task`, cancelling it when the awaiting task is cancelled.
    ///
    /// The pipeline's transcription task is unstructured, so it does not
    /// inherit the caller's cancellation. Without this, cancelling the caller
    /// (the Transcribe File HUD's Cancel) stopped only the wait: the provider
    /// ran on through the whole file (issue #1507).
    nonisolated static func value<T: Sendable>(of task: Task<T, Error>) async throws -> T {
        try await withTaskCancellationHandler {
            try await task.value
        } onCancel: {
            task.cancel()
        }
    }

    private static func elapsedMilliseconds(_ duration: Duration) -> Int {
        let components = duration.components
        return Int(components.seconds) * 1_000 + Int(components.attoseconds / 1_000_000_000_000_000)
    }
}
