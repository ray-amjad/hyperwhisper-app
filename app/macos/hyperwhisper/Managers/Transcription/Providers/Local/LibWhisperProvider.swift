//
//  LibWhisperProvider.swift
//  hyperwhisper
//
//  Transcription provider using libwhisper.cpp
//  Replaces LocalWhisperProvider with instant model loading (no warm-up!)
//

import Foundation
import AVFoundation
import os

// Stable residency id for the loaded whisper.cpp context (one at a time).
// Shared by load/cleanup (registration) and transcribe (busy markers).
private let libWhisperResidencyId = "stt.libwhisper"

/// LibWhisper provider for local transcription using whisper.cpp
/// Key advantage: NO WARM-UP NEEDED - models load in 2-5 seconds!
class LibWhisperProvider: TranscriptionProvider {
    // MARK: - Properties

    /// Returns the display name of the currently loaded model
    /// Falls back to "LibWhisper" if no model is loaded
    var name: String {
        currentModel?.displayName ?? "LibWhisper"
    }

    /// The name Model Library shows for a whisper.cpp model id ("tiny.en" →
    /// "Tiny (English-only)"), which is also what `name` returns once that
    /// model is loaded. An id no `WhisperModel` has comes back as it is.
    /// Used to name a missing model (issue #1518).
    static func modelDisplayName(for modelName: String) -> String {
        WhisperModel(rawValue: modelName)?.name ?? modelName
    }

    /// The resident whisper.cpp context, or `nil` when nothing is loaded and
    /// when a memory-pressure eviction has freed it. Written ONLY while holding
    /// `lifecycleLock`.
    private var whisperContext: WhisperContext?

    /// The model this provider is configured to run — deliberately STICKY. It
    /// survives `cleanup()`, so an evicted provider still knows what to reload
    /// and can still answer `isEnglishOnly` correctly. Residency is
    /// `whisperContext` / `isModelReady`; this is only the selection.
    private var currentModel: WhisperCppModel?

    /// Serialises `loadModel` against `cleanup()` so the two can never
    /// interleave. See `ResidentRuntimeClaim.acquire` for why that is half the
    /// fix and this generation counter is the other half.
    private let lifecycleLock = AsyncSerialLock()

    /// Bumped every time the resident context is installed or torn down, and
    /// captured by the evict closure at REGISTRATION, so every teardown carries
    /// the identity of the context it was actually sent for. A teardown that is
    /// superseded while it waits for `lifecycleLock` recognises itself as stale
    /// and leaves the newer context alone.
    private var contextGeneration: UInt64 = 0

    /// Serialises Local API passes among themselves, FIFO (issue #1465). The
    /// router hands every request the same provider, and a new pass supersedes
    /// the running one, so overlapping `/transcribe` calls used to cancel each
    /// other. Held across the whole request: arming, the pass, and the reads of
    /// per-pass state afterwards.
    private let localAPIQueue = AsyncSerialLock()

    /// Counts the passes running on this provider, so a queued Local API pass
    /// can wait for an in-app dictation to finish instead of superseding it.
    private let passGate = LibWhisperPassGate()

    /// Bumped by every `cancelTranscription()` and by every new pass. A pass
    /// compares it after its claim/reload, because that reload can take seconds
    /// and the unstructured `Task` it creates afterwards inherits no
    /// cancellation.
    private var cancellationEpoch: UInt64 = 0

    /// Model manager for accessing downloaded models
    /// DEPENDENCY INJECTION: This is now provided from the app's shared instance
    /// to avoid state drift between UI and provider
    private let modelManager: WhisperModelManager
    
    /// Logger
    private let logger = Logger(subsystem: "com.hyperwhisper.app", category: "LibWhisperProvider")
    
    /// Current transcription task
    private var transcriptionTask: Task<TranscriptionOutcome, Error>?
    
    /// Pending model to load (set by setModel, loaded on transcribe)
    private var pendingModel: WhisperModel?

    /// The model the app last chose through `setModel`. A Local API pass loads
    /// its own model without touching this, so the next in-app pass can see
    /// that the resident model is no longer the one the app chose, and load it
    /// back (issue #1465).
    private var inAppModel: WhisperModel?
    
    /// Track if model is ready
    private var isModelReady: Bool = false

    /// Timestamp granularities requested for the next transcribe(...) call.
    /// Empty = text only (default; zero extra cost).
    private var requestedGranularities: TimestampGranularities = []

    // A pass's timestamps are returned in its `TranscriptionOutcome`, never
    // stored on this shared instance (#754).

    // MARK: - Initialization
    
    /// Initialize with the shared model manager
    /// - Parameter modelManager: The app's shared WhisperModelManager instance
    init(modelManager: WhisperModelManager) {
        self.modelManager = modelManager
        logger.debug("🎨 LibWhisperProvider initialized with injected model manager")
    }
    
    // MARK: - TranscriptionProvider Protocol

    /// Opt into timestamp extraction for the next transcribe(...) call.
    func setTimestampGranularities(_ granularities: TimestampGranularities) {
        requestedGranularities = granularities
    }

    /// Check if provider is available
    var isAvailable: Bool {
        // Provider is available if we have a context OR if we can load a model
        let hasContext = whisperContext != nil
        let hasDownloadedModels = !modelManager.downloadedModels.isEmpty
        let available = hasContext || hasDownloadedModels
        
        logger.debug("🔍 Provider availability check: hasContext=\(hasContext), hasDownloadedModels=\(hasDownloadedModels), available=\(available)")
        return available
    }
    
    /// Initialize the provider
    func initialize() async throws {
        logger.info("🎉 LibWhisperProvider initialized")
        
        // ENSURE MODELS ARE SCANNED: Scan once during initialization
        // This ensures the model list is populated before any operations
        if modelManager.downloadedModels.isEmpty {
            logger.debug("🔍 Initial model scan...")
            await modelManager.scanDownloadedModels()
        }
    }
    
    /// Load a model for transcription
    /// - Parameters:
    ///   - modelName: Name of the model (e.g., "tiny", "base.en")
    ///   - forceReload: Rebuild even when exactly this model looks resident. Set
    ///     ONLY by the `.evicting` reload path — see `performLoad`.
    ///
    /// Serialised against `cleanup()` — and against any other load — by
    /// `lifecycleLock`, so a load and a memory-pressure teardown can never
    /// interleave. `ResidentRuntimeClaim.acquire` documents why.
    func loadModel(named modelName: String, forceReload: Bool = false) async throws {
        try await lifecycleLock.withLock { () async throws -> Void in
            try await self.performLoad(named: modelName, forceReload: forceReload)
        }
    }

    /// The body of `loadModel`. MUST be called with `lifecycleLock` held: with
    /// `cleanup()` it is one of only two writers of `whisperContext`, and it
    /// assumes nothing else can touch that state across its suspension points.
    private func performLoad(named modelName: String, forceReload: Bool) async throws {
        // Somebody may have loaded exactly this model while we waited for the
        // lock — typically a claim that landed in the window between the context
        // being built and its registry entry existing, and reloaded defensively.
        // Tearing a live, registered context down to rebuild the same one IS the
        // destructive cold reload this guards against.
        //
        // `forceReload` is the one case where "already resident" is a LIE, and
        // skipping the rebuild costs the user their dictation. A teardown that
        // has been committed (`markBusy` answered `.evicting`) but has not yet
        // taken `lifecycleLock` leaves the context installed and `isModelReady`
        // true, so this guard would match and return without bumping
        // `contextGeneration` — and the parked teardown would then pass its own
        // generation check and free the very context we just declared resident.
        // The second claim is refused, the pass throws
        // `localSpeechModelEvicted`, and that error is not retryable. Rebuilding
        // instead bumps the generation twice, which stands the parked teardown
        // down and registers a fresh entry for the claim that follows.
        if !forceReload, whisperContext != nil, isModelReady, currentModel?.name == modelName {
            logger.debug("📦 Model already resident, skipping reload: \(modelName, privacy: .public)")
            return
        }
        if forceReload {
            logger.notice("♻️ Forcing a rebuild of \(modelName, privacy: .public): the resident context is being torn down")
        }

        logger.info("📦 Loading model: \(modelName)")

        // PERFORMANCE: Only scan if we truly have no models
        // This check is cheap compared to filesystem scanning
        if modelManager.downloadedModels.isEmpty {
            logger.debug("🔍 No models in cache, scanning...")
            await modelManager.scanDownloadedModels()
        }

        // Find the model in downloaded models
        guard let model = self.modelManager.downloadedModels.first(where: { $0.name == modelName }),
              let modelPath = model.url?.path else {
            logger.error("❌ Model not found: \(modelName). Available models: \(self.modelManager.downloadedModels.map { $0.name })")
            throw TranscriptionError.modelNotDownloaded(model: Self.modelDisplayName(for: modelName))
        }

        logger.info("🔧 Found model at path: \(modelPath)")

        // Retire the resident context BEFORE freeing it, with no suspension in
        // between: from here on a concurrent claim is refused and a concurrent
        // read sees `nil`, so nothing can be handed the context we are about to
        // free. The old order freed it first and left `whisperContext` pointing
        // at a dead object across two awaits, which handed an HONORED claim a
        // freed context.
        if let retired = whisperContext {
            whisperContext = nil
            isModelReady = false
            contextGeneration &+= 1
            await ModelResidencyRegistry.shared.deregister(id: libWhisperResidencyId)
            logger.info("♾️ Releasing previous model context")
            await retired.releaseResources()
        }

        // Create new context with the model
        // THIS IS FAST! No warm-up needed!
        do {
            logger.info("🎨 Creating WhisperContext for \(modelName)...")
            let coldLoadStart = Date()
            let context = try await WhisperContext.createContext(path: modelPath, model: model.name)
            whisperContext = context
            currentModel = model
            isModelReady = true
            contextGeneration &+= 1
            let installedGeneration = contextGeneration
            logger.info("✅ Model loaded successfully: \(modelName) - READY TO TRANSCRIBE!")

            // Telemetry + register for memory-pressure eviction (weak capture).
            // Still under `lifecycleLock`, so the window between the context
            // existing and its entry existing is closed to anyone who reloads:
            // they queue on the lock and find both.
            //
            // The evict closure names its victim by capturing the generation of
            // the context it is being registered FOR. A teardown therefore
            // carries its own identity instead of re-deriving one at invocation
            // time, and a teardown that finds a different generation when it
            // finally takes the lock knows it was superseded — no read-ordering
            // convention to preserve, and nothing for a later edit to break.
            let coldMs = Int(Date().timeIntervalSince(coldLoadStart) * 1000)
            AppLogger.memory.info("model.load.cold id=\(libWhisperResidencyId, privacy: .public) durationMs=\(coldMs, privacy: .public) footprintMB=\(MemoryFootprint.currentMB(), privacy: .public)")
            await ModelResidencyRegistry.shared.register(id: libWhisperResidencyId, tier: .stt) { [weak self] in
                await self?.tearDownContext(registeredGeneration: installedGeneration)
            }
        } catch {
            logger.error("❌ Failed to load model: \(error)")
            isModelReady = false
            throw TranscriptionError.providerNotAvailable(provider: "Local Whisper", reason: "Failed to load model '\(modelName)'")
        }
    }

    /// Transcribe audio file
    /// - Parameters:
    ///   - audioURL: URL of the audio file
    ///   - language: Language code for transcription
    ///   - mode: Optional mode with settings
    ///   - vocabulary: Custom vocabulary list
    /// - Returns: Transcribed text
    func transcribe(audioURL: URL, language: String?, mode: Mode?, vocabulary: [Vocabulary]) async throws -> String {
        try await transcribeDetailed(audioURL: audioURL, language: language, mode: mode, vocabulary: vocabulary).text
    }

    /// The in-app pass, with THIS pass's timestamps (nil when none were armed
    /// through `setTimestampGranularities` or the run kept no text). whisper.cpp
    /// reports no detected language here, so `detectedLanguage` stays nil, as
    /// the protocol default always returned.
    func transcribeDetailed(audioURL: URL, language: String?, mode: Mode?, vocabulary: [Vocabulary]) async throws -> TranscriptionOutcome {
        // An in-app pass starts at once and supersedes whatever is running,
        // Local API passes included: the latest in-app request wins (#1425).
        await passGate.begin()
        do {
            let outcome = try await performTranscribe(audioURL: audioURL, language: language, vocabulary: vocabulary, requiredModel: nil)
            await passGate.end()
            return outcome
        } catch {
            await passGate.end()
            throw error
        }
    }

    /// One Local API `/transcribe` pass, queued behind every earlier Local API
    /// pass on this provider (issue #1465, Ray 2026-10-08: queue on the one
    /// shared provider, no per-request provider).
    ///
    /// - Waits its turn among Local API calls, FIFO.
    /// - Then waits for any in-app pass already running, rather than
    ///   superseding it: an in-app dictation wins over the API.
    /// - Can itself still be superseded by an in-app pass that starts while it
    ///   runs. It then throws `streamingInterrupted`, which the endpoint words
    ///   as a cancellation.
    ///
    /// `model` is loaded for THIS pass only. It never goes through
    /// `pendingModel`, so a request that resolves while another pass runs can
    /// no longer change the model under it.
    func transcribeQueuedForLocalAPI(
        model: WhisperModel?,
        audioURL: URL,
        language: String?,
        vocabulary: [Vocabulary],
        granularities: TimestampGranularities
    ) async throws -> TranscriptionOutcome {
        try await localAPIQueue.withLock { () async throws -> TranscriptionOutcome in
            await self.passGate.beginWhenIdle()
            do {
                self.requestedGranularities = granularities
                // The pass's own outcome: its timestamps travel with it, so
                // nothing is read back off the shared instance (#754).
                let result = try await self.performTranscribe(audioURL: audioURL, language: language, vocabulary: vocabulary, requiredModel: model)
                await self.passGate.end()
                return result
            } catch {
                await self.passGate.end()
                throw error
            }
        }
    }

    /// The whisper.cpp `initial_prompt` for a pass: the vocabulary words that
    /// have no replacement, space-joined, or nil when there are none.
    static func vocabularyPrompt(for vocabulary: [Vocabulary]) -> String? {
        let words = vocabulary
            .filter { ($0.replacement ?? "").isEmpty }
            .compactMap { $0.word }
            .filter { !$0.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty }
        return words.isEmpty ? nil : words.joined(separator: " ")
    }

    /// Sets the pass's prompt on the resident context, every pass, so a nil
    /// prompt clears the one an earlier mode left there (#2048).
    static func applyVocabularyPrompt(_ vocabulary: [Vocabulary], to context: WhisperContext) async {
        await context.setPrompt(vocabularyPrompt(for: vocabulary))
    }

    /// The body of a pass. `requiredModel` is set only by the Local API, which
    /// loads its own model instead of the one `setModel` staged.
    private func performTranscribe(audioURL: URL, language: String?, vocabulary: [Vocabulary], requiredModel: WhisperModel?) async throws -> TranscriptionOutcome {
        // Snapshot the requested granularities for this run, then clear so they
        // don't leak into the next call on this shared provider instance — each
        // call must re-arm via setTimestampGranularities (matches "arm next call").
        let granularities = requestedGranularities
        requestedGranularities = []
        let wantTimestamps = !granularities.isEmpty
        let includeWords = granularities.contains(.word)

        // Supersede whatever pass is still running, and open a cancellation
        // epoch for THIS one. The loads below can take seconds (a cold
        // `createContext` is 2-5s), and the task created afterwards is
        // unstructured, so it inherits nothing: without the epoch a user cancel
        // landing in that window would cancel only the already-finished previous
        // task and let a full whisper decode run on a recording the user had
        // abandoned.
        //
        // This MUST stay above the deferred `pendingModel` load. `setModel` only
        // stashes `pendingModel`, so that load — not the claim's reload — is the
        // slow one on the first pass after launch, after a model switch, and
        // after an eviction. Opening the epoch after it would leave the whole
        // cold load unwatched: the cancel bumps to N+1 against a nil task, this
        // pass then bumps to N+2 and captures that, and both checks below
        // compare equal.
        transcriptionTask?.cancel()
        transcriptionTask = nil
        cancellationEpoch &+= 1
        let epoch = cancellationEpoch

        // If we have a pending model but haven't loaded it yet, load it now.
        // A Local API pass loads the model it asked for instead, and leaves the
        // staged one for the next in-app pass.
        if let requiredModel {
            try await loadModel(named: requiredModel.rawValue)
        } else if let pending = pendingModel {
            logger.info("🔄 Loading pending model before transcription: \(pending.rawValue)")
            try await loadModel(named: pending.rawValue)
            pendingModel = nil
        } else if let inAppModel, let resident = currentModel?.name, resident != inAppModel.rawValue {
            // A Local API pass swapped the model after `setModel` had found the
            // app's choice already resident and staged nothing.
            logger.info("🔄 Restoring the app's model after a Local API pass: \(inAppModel.rawValue)")
            try await loadModel(named: inAppModel.rawValue)
        }

        // Claim residency, THEN read the context under that claim. See
        // `ResidentRuntimeClaim.acquire` for why, and for the caller obligations
        // the branches below discharge — it is the canonical account of
        // HYPERWHISPER-SQ's whisper.cpp arm and is not restated here.
        let acquisition: ResidentRuntimeClaim.Acquisition<WhisperContext> =
            try await ResidentRuntimeClaim.acquire(
                claim: { await ModelResidencyRegistry.shared.markBusy(id: libWhisperResidencyId) },
                release: { await ModelResidencyRegistry.shared.markIdle($0) },
                runtime: { self.whisperContext },
                reload: { refusal in
                    guard let modelName = self.currentModel?.name else {
                        // Nothing was ever loaded, so this is not an eviction:
                        // the user has no model. Same four diagnostics and the
                        // same reason string as before, byte for byte, so that
                        // pre-existing Sentry signature is untouched.
                        let availableModels = self.modelManager.downloadedModels.map { $0.name }.joined(separator: ", ")
                        self.logger.error("❌ No whisper context available for transcription")
                        self.logger.error("   Available models: \(availableModels, privacy: .public)")
                        self.logger.error("   Current model: none")
                        self.logger.error("   Model ready: \(self.isModelReady, privacy: .public)")
                        throw TranscriptionError.providerNotAvailable(provider: "Local Whisper", reason: "No model loaded. Please download a model first.")
                    }
                    // `.evicting` means a teardown of the context we can still
                    // see is already committed, so the cheap "already resident"
                    // answer inside `performLoad` would be wrong — see the guard
                    // there, and `ResidentRuntimeClaim.acquire`'s `reload`
                    // parameter, for why that costs the user the dictation.
                    let forceReload = (refusal == .evicting)
                    self.logger.notice("♻️ Whisper context was freed to reclaim memory - reloading \(modelName, privacy: .public) (force=\(forceReload, privacy: .public))")
                    try await self.loadModel(named: modelName, forceReload: forceReload)
                }
            )

        let context: WhisperContext
        // The token travels with the context for the rest of this pass: it is
        // the only thing that can repay the claim taken above, and every exit
        // below releases with THIS one rather than with the id. A pass that
        // finishes after a model switch would otherwise repay itself out of the
        // switched-to runtime's claim.
        let claimToken: ModelResidencyRegistry.ClaimToken
        switch acquisition {
        case .claimed(let live, let token):
            context = live
            claimToken = token
        case .unavailable(let stillEvicting):
            // Reloaded fine and lost it again: pressure is sustained, and
            // retrying here would livelock. Fail honestly, in the dedicated
            // error case — `TranscriptionError.localSpeechModelEvicted` explains
            // why this cannot be a `providerNotAvailable` reason string.
            logger.error("❌ Whisper context could not be reclaimed after reload (stillEvicting=\(stillEvicting, privacy: .public))")
            throw TranscriptionError.localSpeechModelEvicted(model: currentModel?.name)
        }

        // The reload above may have taken seconds. If the user cancelled during
        // it, stop here — we hold a claim, so release it on the way out. The
        // caller's own cancel counts too: a cancel aimed at one job only
        // (#1425) cancels its task, not the provider-wide epoch.
        if cancellationEpoch != epoch || Task.isCancelled {
            await ModelResidencyRegistry.shared.markIdle(claimToken)
            logger.info("Transcription cancelled before decoding started")
            throw TranscriptionError.streamingInterrupted
        }

        logger.info("Starting transcription with model: \(self.currentModel?.name ?? "unknown")")

        // Create new transcription task
        let task = Task<TranscriptionOutcome, Error> {
            try Task.checkCancellation()

            // Load and convert audio to required format
            let samples = try await Self.loadAndConvertAudio(from: audioURL, logger: logger)
            logger.info("🎧 Loaded audio samples: \(samples.count)")
            if samples.isEmpty {
                logger.error("❌ No audio samples after conversion")
            }

            // Abandon a cancelled pass before the expensive part.
            try Task.checkCancellation()

            // Early no-speech guard: avoid hallucinated text on near-silent recordings.
            if self.isLikelySilent(samples) {
                logger.info("🔇 Audio appears near-silent - returning no speech detected")
                throw TranscriptionError.noSpeechDetected()
            }
            
            // Set language - always call setLanguage to ensure proper state
            if let language = language {
                // Specific language requested
                await context.setLanguage(language)
            } else if currentModel?.isEnglishOnly == true {
                // English-only model requires language to be set to "en"
                await context.setLanguage("en")
            } else {
                // Automatic language detection - pass nil to enable auto-detect
                await context.setLanguage(nil)
            }
            
            // Set custom vocabulary/prompt, or clear it: the context outlives
            // this pass, so a mode with no prompt words must not inherit the
            // last mode's (#2048).
            await Self.applyVocabularyPrompt(vocabulary, to: context)
            
            // When timestamps are requested, read text + timings together from the
            // same whisper run so the captured timings always belong to the *kept*
            // text (handles the empty-output retries below). Otherwise use the
            // byte-identical text-only path. Captured timestamps are returned in
            // this pass's outcome only after a non-empty result survives.
            var capturedTimed: TranscriptionTimestamps?
            func readKeptText() async -> String {
                guard wantTimestamps else {
                    capturedTimed = nil
                    return await context.getTranscription()
                }
                let timed = await context.getTimedTranscription(includeWords: includeWords)
                capturedTimed = TranscriptionTimestamps(
                    segments: timed.segments.map {
                        TranscriptionSegmentTimestamp(id: $0.id, start: $0.start, end: $0.end, text: $0.text)
                    },
                    words: timed.words?.map {
                        TranscriptionWordTimestamp(word: $0.word, start: $0.start, end: $0.end, probability: $0.probability)
                    },
                    rawText: timed.rawText
                )
                return timed.cleanedText
            }

            // Perform transcription. A cancel stops whisper.cpp mid-decode
            // through the abort signal; on its own `fullTranscribe` would run
            // through the whole file (#1743).
            let abortSignal = WhisperAbortSignal()
            func decode(translate: Bool = false) async -> Bool {
                await withTaskCancellationHandler {
                    await context.fullTranscribe(samples: samples, translate: translate, wordTimestamps: includeWords, abortSignal: abortSignal)
                } onCancel: {
                    abortSignal.trigger()
                }
            }
            var success = await decode()

            // An aborted decode returns false or partial text: report the cancel.
            try Task.checkCancellation()

            guard success else {
                // The old wording here ("the audio may be corrupted or too
                // short") was an invented diagnosis, and it was the message
                // users and Sentry got for HYPERWHISPER-SQ — where the real
                // cause was a context freed under the claim, nothing to do with
                // the audio. That path is closed above, so a `false` from a LIVE
                // context is now genuinely a decode failure. Say only that.
                throw TranscriptionError.providerNotAvailable(provider: "Local Whisper", reason: "Whisper produced no result for this recording.")
            }

            // Get transcription result
            var text = await readKeptText()

            // Fallbacks for empty output:
            // 1) Force the detected language (if any) and retry once. Helps when auto-detect is
            //    correct but decoding returns an empty string.
            // 2) If still empty, retry with translation→English to recover usable text.
            if text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
                if let detected = await context.getDetectedLanguage() {
                    logger.warning("⚠️ Empty result. Retrying with detected language forced: \(detected)")
                    await context.setLanguage(detected)
                    success = await decode()
                    if success {
                        text = await readKeptText()
                    }
                }
                // If still empty, try translation to English
                if text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
                    logger.warning("⚠️ Still empty after forcing language. Retrying with translation → English")
                    success = await decode(translate: true)
                    if success {
                        text = await readKeptText()
                    }
                }
            }

            try Task.checkCancellation()

            if text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
                logger.info("🔇 Whisper output remained empty after retries")
                // No-speech: no outcome, so no timestamps (graceful omission).
                throw TranscriptionError.noSpeechDetected()
            }

            // PRIVACY: Never log transcript content - only metadata
            // This ensures user speech is never exposed in system logs or diagnostics
            logger.info("Transcription completed - length: \(text.count, privacy: .public) chars")

            // Timings from the run that produced the kept text, returned with it.
            return TranscriptionOutcome(text: text, timestamps: capturedTimed)
        }
        
        transcriptionTask = task
        if cancellationEpoch != epoch || Task.isCancelled {
            // A cancel landed between the check above and this assignment, so it
            // saw no task to cancel. Hand it to this one; the `checkCancellation`
            // at the top of the closure picks it up before any real work.
            task.cancel()
        }

        // Residency already claimed above (before the task could start). Release
        // it once the pass finishes, on every exit path.
        do {
            // The pass task is unstructured, so it does not inherit the caller's
            // cancellation: forward it, or a cancelled caller (a deleted row's
            // Retry, #1743) leaves the decode running to the end of the file.
            let output = try await withTaskCancellationHandler {
                try await task.value
            } onCancel: {
                task.cancel()
            }
            await ModelResidencyRegistry.shared.markIdle(claimToken)
            // A pass cancelled in its last window can still finish and hand
            // back its text. Drop it: the
            // caller was cancelled or superseded, and a Local API request must
            // answer with the cancellation, not a transcript (issue #1465).
            if task.isCancelled || cancellationEpoch != epoch {
                logger.info("Transcription cancelled during decode; result discarded")
                throw TranscriptionError.streamingInterrupted
            }
            return output
        } catch {
            await ModelResidencyRegistry.shared.markIdle(claimToken)
            if error is CancellationError {
                logger.info("Transcription cancelled")
                throw TranscriptionError.streamingInterrupted
            }
            throw error
        }
    }
    
    /// Cancel current transcription
    func cancelTranscription() {
        // Bump the epoch as well as cancelling the task: a pass that is still
        // inside its claim/reload has no task to cancel yet, and the one it
        // creates afterwards is unstructured, so it would inherit nothing.
        cancellationEpoch &+= 1
        transcriptionTask?.cancel()
        transcriptionTask = nil
        logger.info("Transcription cancelled")
    }

    /// Clean up resources — and the registry's memory-pressure evict closure.
    ///
    /// `currentModel` is deliberately NOT cleared: it is the selection, not the
    /// residency, and clearing it would erase the only record of what to reload
    /// and turn every eviction back into a "No model loaded. Please download a
    /// model first." dead end.
    func cleanup() async {
        // No generation: an explicit cleanup is the owner asking for whatever is
        // resident to go, not a teardown queued for one particular context.
        await tearDownContext(registeredGeneration: nil)
    }

    /// Frees the resident context, unless this teardown has been superseded.
    ///
    /// - Parameter registeredGeneration: the `contextGeneration` of the context
    ///   this teardown was registered for, or `nil` for an unconditional
    ///   `cleanup()`. If a load completes while this teardown waits for the
    ///   lock, that load already freed the context this teardown was sent for
    ///   and installed a newer one — tearing THAT down is HYPERWHISPER-SQ from
    ///   the other side, so a mismatch makes this call a no-op.
    private func tearDownContext(registeredGeneration: UInt64?) async {
        transcriptionTask?.cancel()

        await lifecycleLock.withLock { () async -> Void in
            if let registeredGeneration = registeredGeneration, registeredGeneration != self.contextGeneration {
                self.logger.info("🧽 Skipping superseded cleanup (generation \(registeredGeneration, privacy: .public), now \(self.contextGeneration, privacy: .public))")
                return
            }

            // Retire before freeing, in that order and with no suspension
            // between, for the same reason as `performLoad`: a claim arriving
            // during `releaseResources()` must not be handed a context already
            // going away.
            let retired = self.whisperContext
            self.whisperContext = nil
            self.isModelReady = false
            self.contextGeneration &+= 1
            await ModelResidencyRegistry.shared.deregister(id: libWhisperResidencyId)
            await retired?.releaseResources()
            self.logger.info("🧽 Provider cleaned up")
        }
    }
    
    // MARK: - Compatibility Methods for TranscriptionPipeline
    
    /// Set model (compatibility method for TranscriptionPipeline)
    /// This defers actual loading until transcription time for efficiency
    func setModel(_ model: WhisperModel) {
        inAppModel = model
        if currentModel?.name == model.rawValue, whisperContext != nil, isModelReady {
            if pendingModel != nil {
                logger.debug("🎯 Clearing pending model reload because \(model.rawValue) is already active")
            } else {
                logger.debug("🎯 Skipping model reload because \(model.rawValue) is already active")
            }
            pendingModel = nil
            return
        }

        if pendingModel == model {
            logger.debug("🎯 Pending model already set: \(model.rawValue)")
            return
        }

        logger.info("🎯 setModel called with: \(model.rawValue)")
        pendingModel = model
        // Don't load immediately - defer until transcription
    }
    
    /// Check if a model is downloaded (compatibility method)
    func isModelDownloaded(_ modelName: String) -> Bool {
        // PERFORMANCE: Don't trigger async scans here - this method is called frequently
        // The model manager already scans on init and after downloads
        // Just check the current cached state
        
        let isDownloaded = self.modelManager.downloadedModels.contains { $0.name == modelName }
        
        // Only log in debug builds to avoid log spam
        #if DEBUG
        if !isDownloaded && modelManager.downloadedModels.isEmpty {
            logger.debug("⚠️ No models cached, may need scan")
        }
        #endif
        
        return isDownloaded
    }
    
    // MARK: - Audio Processing

    /// Keep the shared core's short tail after speech, unless VAD already trimmed
    /// this pass. Send only whole 50 ms windows across UniFFI for long recordings.
    private static func trimTrailingSilence(_ samples: inout [Float]) throws {
        guard !VADProcessingResult.currentAudioWasTrimmed else { return }
        let window = 16_000 / 20
        var rms = [Double]()
        rms.reserveCapacity(samples.count / window)
        for i in 0..<(samples.count / window) {
            try Task.checkCancellation()
            let start = i * window
            var sum = 0.0
            for sample in samples[start..<(start + window)] {
                sum += Double(sample) * Double(sample)
            }
            rms.append(sqrt(sum / Double(window)))
        }
        let keep = audioTrailingSilenceTrimPointFromWindows(
            windowRms: rms, sampleCount: UInt64(samples.count), sampleRate: 16_000
        )
        samples.removeLast(samples.count - Int(keep))
    }

    /// Lightweight silence detector for already-normalized Float32 PCM samples.
    /// Uses both peak and RMS to avoid false positives on very short clicks.
    private func isLikelySilent(_ samples: [Float]) -> Bool {
        guard !samples.isEmpty else { return true }

        let stride = max(1, samples.count / 48_000) // cap work to ~48k points
        var peak: Float = 0
        var sumSquares: Double = 0
        var measured = 0
        var index = 0

        while index < samples.count {
            let amplitude = abs(samples[index])
            if amplitude > peak {
                peak = amplitude
            }
            sumSquares += Double(amplitude * amplitude)
            measured += 1
            index += stride
        }

        let rms = sqrt(sumSquares / Double(max(1, measured)))
        return peak < 0.003 && rms < 0.0008
    }

    /// Load and convert audio to the format required by whisper.cpp
    /// 
    /// ROBUST CONVERSION PIPELINE:
    /// - Handles any common format (WAV/AIFF/MP3/AAC/M4A)
    /// - Processes in chunks to minimize memory usage
    /// - Smart downmixing for multi-channel audio
    /// - Comprehensive error handling and recovery
    /// - Optional normalization to prevent clipping
    /// 
    /// - Parameter audioURL: URL of the audio file
    /// - Returns: Audio samples in Float32 format at 16kHz mono
    static func loadAndConvertAudio(from audioURL: URL, logger: Logger) async throws -> [Float] {
        // Use the new robust AudioConverter utility
        let converter = AudioConverter()
        
        // Configure conversion options for whisper.cpp
        let options = AudioConverter.ConversionOptions(
            chunkSize: 32768,  // 32K frames for balanced memory/performance
            targetSampleRate: 16000.0,  // Required by whisper.cpp
            normalize: false,  // Don't alter audio levels by default
            progressHandler: { progress in
                // Log progress for long conversions
                if progress.truncatingRemainder(dividingBy: 0.25) < 0.01 {
                    logger.debug("🎵 Audio conversion: \(Int(progress * 100))%")
                }
            }
        )
        
        do {
            // Perform robust chunked conversion
            var samples = try await converter.convert(from: audioURL, options: options)
            
            // Validate output
            guard !samples.isEmpty else {
                logger.error("❌ Audio conversion produced empty output")
                throw TranscriptionError.audioConversionFailed
            }
            
            // Log conversion success
            let duration = Float(samples.count) / 16000.0
            logger.info("✅ Audio converted: \(samples.count) samples (\(String(format: "%.1f", duration))s @ 16kHz)")
            
            // Additional validation for whisper.cpp requirements
            if samples.count < 1600 {  // Less than 0.1 seconds
                logger.warning("⚠️ Very short audio: \(samples.count) samples")
            }
            
            try Self.trimTrailingSilence(&samples)
            return samples
            
        } catch let error as AudioConverter.ConversionError {
            // Map AudioConverter errors to TranscriptionError
            logger.error("❌ Audio conversion error: \(error.localizedDescription)")

            switch error {
            case .invalidAudioFile, .unsupportedFormat:
                throw TranscriptionError.invalidAudioFormat
            case .emptyAudioFile:
                throw TranscriptionError.audioFileNotFound
            case .conversionFailed:
                throw TranscriptionError.audioConversionFailed
            }

        } catch is CancellationError {
            // A cancelled pass stops the decode at its next chunk; keep the
            // cancel so the pass answers `streamingInterrupted` (#1743).
            throw CancellationError()
        } catch {
            // Unexpected errors
            logger.error("❌ Unexpected audio conversion error: \(error)")
            throw TranscriptionError.audioConversionFailed
        }
    }
    
    // MARK: - Model Management
    
    /// Preload a model exclusively (for compatibility)
    func preloadExclusively(_ model: WhisperModel, language: String?, preferEnglishOptimized: Bool) async throws {
        // In libwhisper.cpp, models load instantly so we just load the model
        var modelName = model.rawValue
        
        // If English is preferred and available, use English variant
        if preferEnglishOptimized && !modelName.hasSuffix(".en") {
            let englishVariant = modelName + ".en"
            if isModelDownloaded(englishVariant) {
                modelName = englishVariant
            }
        }
        
        try await loadModel(named: modelName)
    }
    
    /// Delete a model (for compatibility)
    func deleteModel(_ model: WhisperModel) throws {
        Task {
            if let modelToDelete = modelManager.downloadedModels.first(where: { $0.name == model.rawValue }) {
                await modelManager.deleteModel(modelToDelete)
            }
        }
    }
    
    /// Get total size of downloaded models
    func getModelsSize() -> Int64 {
        return modelManager.downloadedModels.reduce(0) { $0 + $1.sizeInBytes }
    }
}

/// How many passes are running on one `LibWhisperProvider`, and a way to wait
/// until none is (issue #1465).
///
/// An actor so the "is anything running?" check and the "I am running now"
/// mark happen in one turn: a dictation that starts between the two would
/// otherwise be superseded by the Local API pass that had just seen it idle.
actor LibWhisperPassGate {
    private var running = 0
    private var idleWaiters: [CheckedContinuation<Void, Never>] = []

    /// An in-app pass: starts at once, whatever is running.
    func begin() {
        running += 1
    }

    /// A Local API pass: waits until no pass is running, then starts. Loops,
    /// because a dictation can start between the wake-up and this turn.
    func beginWhenIdle() async {
        while running > 0 {
            await withCheckedContinuation { (continuation: CheckedContinuation<Void, Never>) in
                idleWaiters.append(continuation)
            }
        }
        running += 1
    }

    /// Every `begin`/`beginWhenIdle` is balanced by exactly one `end`.
    func end() {
        running = max(0, running - 1)
        guard running == 0 else { return }
        let waiters = idleWaiters
        idleWaiters.removeAll()
        waiters.forEach { $0.resume() }
    }
}
