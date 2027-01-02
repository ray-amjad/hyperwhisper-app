//
//  HyperWhisperCloudProvider.swift
//  hyperwhisper
//
//  HYPERWHISPER CLOUD TRANSCRIPTION PROVIDER (v2 - Streaming)
//  Built-in cloud transcription using Cloudflare Workers edge network.
//
//  KEY FEATURES:
//  - No API key required (uses device_id or license_key for identification)
//  - Credit-based usage ($0.50 for trial, $5.00 for licensed users)
//  - Edge-based processing for low latency
//  - Automatic credit deduction after transcription
//  - Returns updated credit balance in response
//
//  ARCHITECTURE (v2 STREAMING):
//  - POST /transcribe: Raw binary audio streaming (no multipart buffering)
//    → Eliminates ~34MB memory overhead for large files
//    → Account key in `Authorization: Bearer`, never in the URL
//    → Query params: device_id (no key), language, mode, initial_prompt
//    → Headers: Content-Type: audio/*, Content-Length: required
//    → Response: { text, language, duration, cost, metadata }
//
//  - POST /post-process: Standalone text correction (separate from transcription)
//    → JSON body: { text, prompt, license_key/device_id }
//    → Response: { corrected, cost }
//
//  WHY STREAMING?
//  - Cloudflare Workers have 128MB memory limit
//  - Old multipart approach: ~34MB for 17MB file (2x overhead)
//  - New streaming approach: ~0MB (pipes through without buffering)
//  - The server caps a body at 128 MB (MAX_AUDIO_SIZE_BYTES); the app checks
//    that before the upload (CloudProvider.maxFileSizeBytes, #2030)
//
//  CUSTOM VOCABULARY (KEYTERM):
//  - Max 100 terms supported by Deepgram
//  - Terms are sent as comma-separated string via initial_prompt query param
//  - Backend converts to Deepgram format with boost intensifiers (term:1.5)
//  - KEYTERM only works with explicit language (not auto-detect)
//
//  CREDIT MODEL:
//  - 1 credit = $0.001 USD (precise charging based on actual API costs)
//  - Typical cost: ~4.3 credits per audio minute (based on Deepgram pricing)
//  - Trial users: 150 credits (~24 minutes)
//  - Licensed users: Credits purchased via Polar meters
//
//  CLIENT RETRY STRATEGY:
//  - 4 attempts with exponential backoff (1s, 2s, 4s delays)
//  - Only retries on network/server errors, not validation errors
//

import Foundation

/// HyperWhisper Cloud transcription provider (v2 - Streaming)
/// Uses Cloudflare Workers for edge-based speech-to-text processing
class HyperWhisperCloudProvider: TranscriptionProvider {

    // MARK: - Send-path model resolution

    /// The `X-STT-Model` header value for a mode's stored model within `tier`.
    /// An empty result means "omit the header" and let the backend apply the
    /// provider default.
    ///
    /// `dictationModels`, NOT `models`: a live-only id such as
    /// `gemini-3.5-transcribe-live` IS a member of its tier, so a plain
    /// membership test accepts it and the backend answers every dictation with a
    /// 400 ("WebSocket-only model and is not served by /transcribe"). The Mode
    /// editor's picker no longer offers one, but a backup restore, a Local API
    /// PATCH or a mode saved before that filter existed can all still put one in
    /// the field, so the SEND path has to reject it too — a picker filter is not
    /// a validation.
    ///
    /// `cloudTranscriptionModel` is shared with the BYOK path (Core Data default
    /// `"whisper-1"`), so an unrelated id is the normal case, not an edge one.
    ///
    /// Static and pure so the resolution is testable on its own — the caller
    /// needs a license manager, a credit manager and an audio file.
    static func resolvedSTTModelId(tier: CloudAccuracyTier, storedModelId: String?) -> String {
        let raw = (storedModelId ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        return tier.dictationModels.contains { $0.id == raw } ? raw : tier.defaultModelId
    }

    // MARK: - Properties

    /// License manager for getting device ID / license key
    private let licenseManager: LicenseManager

    /// Credit manager for balance tracking
    private let creditManager: HyperWhisperCloudManager

    /// Settings manager for prompt configuration
    private weak var settingsManager: SettingsManager?

    /// Always available (no API key required)
    var isAvailable: Bool { true }

    /// Provider name for display
    var name: String { "HyperWhisper Cloud" }

    // The server-corrected text (/post-process), the language the backend
    // detected and the final response's diagnostics are per-call results:
    // `transcribeDetailed(...)` returns them in its `TranscriptionOutcome`
    // (and the diagnostics of a no-speech parse failure on the thrown
    // `TranscriptionAttemptFailure`). They are NOT stored on this instance,
    // which the router caches and the GUI pipeline and the Local API share (#754).

    /// Pre-captured application context from the pipeline.
    /// Set by TranscriptionPipeline before calling transcribe() so that server-side
    /// post-processing sees the user's actual foreground app (not HyperWhisper's recording dialog).
    var applicationContext: ApplicationContext?

    /// Shared URLSession reused across every transcribe() call AND across the
    /// sibling HW-Cloud-routed providers (`AzureMAIProvider`, `GoogleChirpProvider`).
    /// Owned by `HyperWhisperRoutedTranscription` so all three providers coalesce
    /// HTTP/2 connections to `transcribe.hyperwhisper.com` — meaning a warmup
    /// fired before a recording primes the same connection the subsequent upload
    /// uses, regardless of which STT engine the backend dispatches to.
    /// Never call `invalidate` on this; `reset` is gated by
    /// `HyperWhisperRoutedTranscription.resetSharedSessionAfterDnsFailure` for
    /// one-shot DNS-flush recovery only.
    private var session: URLSession { sessionOverride ?? HyperWhisperRoutedTranscription.sharedSession }

    /// Test-only transport seam (nil in the app). It replaces the URLSession
    /// only: the licence check, the request the core builds and the response
    /// parsing all run unchanged, and the backend still enforces entitlement.
    private let sessionOverride: URLSession?

    // MARK: - Connection Pre-Warm

    private var lastWarmupAt: Date?
    // Forced keepalives carry no key, so they cannot debounce the next hotkey check.
    private var lastHotkeyWarmupAt: Date?
    private var hotkeyWarmupPending = false
    private static let warmupMinInterval: TimeInterval = 60

    private enum WarmupCredentialMode: Equatable {
        case none
        case optional
    }

    /// Fires a HEAD /warmup to pre-establish the TLS/HTTP2 connection to Fly.
    /// Call on hotkey-down / recording-start paths when cloud is the active provider.
    /// Fire-and-forget — callers must not await this. Uses the same `session` as
    /// `transcribe(...)` so the pooled connection is reused for the subsequent POST.
    @MainActor
    func prewarmConnection() {
        guard !hotkeyWarmupPending else { return }
        if let last = lastWarmupAt, Date().timeIntervalSince(last) < Self.warmupMinInterval {
            if let lastHotkey = lastHotkeyWarmupAt,
               Date().timeIntervalSince(lastHotkey) < Self.warmupMinInterval {
                return
            }
            sendWarmup(credentialMode: .optional)
            return
        }
        sendWarmup(credentialMode: .optional)
    }

    /// Bypasses the 60s warmup debounce. Used by the foreground keepalive
    /// ticker, which fires on its own ~45s cadence and would otherwise be
    /// absorbed into the debounce and throttled back to 60s — defeating the
    /// purpose of ticking faster than `URLSession`'s pool-idle window.
    @MainActor
    func prewarmConnectionForced() {
        sendWarmup(credentialMode: .none)
    }

    @MainActor
    private func sendWarmup(credentialMode: WarmupCredentialMode) {
        guard credentialMode != .none else {
            startWarmup(licenseKey: nil)
            return
        }

        hotkeyWarmupPending = true
        Task { @MainActor [weak self] in
            guard let self else { return }
            let licenseKey = await self.licenseManager.getActiveTranscriptionKeyForWarmup()
            self.hotkeyWarmupPending = false
            if let licenseKey {
                self.lastHotkeyWarmupAt = Date()
                self.startWarmup(licenseKey: licenseKey)
            } else if credentialMode == .optional {
                self.lastHotkeyWarmupAt = Date()
                self.startWarmup(licenseKey: nil)
            }
        }
    }

    @MainActor
    private func startWarmup(licenseKey: String?) {
        lastWarmupAt = Date()

        guard let url = URL(string: NetworkConfig.hyperwhisperCloudURL + "/warmup") else { return }
        var req = URLRequest(url: url)
        req.httpMethod = "HEAD"
        req.timeoutInterval = 5
        HyperWhisperClientInfo.apply(to: &req)
        if let licenseKey {
            req.setValue("Bearer \(licenseKey)", forHTTPHeaderField: "Authorization")
        }

        session.dataTask(with: req) { [weak self] _, response, error in
            if let error = error {
                let nsError = error as NSError
                // Failed attempt shouldn't burn the debounce window — clear so the next hotkey retries.
                Task { @MainActor in
                    self?.lastWarmupAt = nil
                    self?.lastHotkeyWarmupAt = nil
                }
                // A transport error (no server body), but an error description is
                // free text: its domain and code are public, the description private (#1679).
                AppLogger.network.debug("Cloud warmup failed · errorDomain=\(nsError.domain, privacy: .public) · errorCode=\(nsError.code, privacy: .public) · description=\(error.localizedDescription, privacy: .private)")
                if let urlError = error as? URLError, HyperWhisperRoutedTranscription.isDnsError(urlError) {
                    Task { @MainActor in await HyperWhisperRoutedTranscription.resetSharedSessionAfterDnsFailure() }
                }
                return
            }
            if let http = response as? HTTPURLResponse {
                let region = http.value(forHTTPHeaderField: "fly-region") ?? "?"
                AppLogger.network.debug("Cloud warmup ok · status=\(http.statusCode, privacy: .public) · region=\(region, privacy: .public)")
            }
        }.resume()
    }

    // MARK: - Retry Configuration

    /// Maximum number of retry attempts for network failures
    private static let maxRetryAttempts = 4

    /// Initial delay between retries (doubles each attempt)
    private static let initialRetryDelaySeconds: Double = 1.0

    // MARK: - Initialization

    init(
        licenseManager: LicenseManager,
        creditManager: HyperWhisperCloudManager,
        settingsManager: SettingsManager?,
        session: URLSession? = nil
    ) {
        self.licenseManager = licenseManager
        self.creditManager = creditManager
        self.settingsManager = settingsManager
        self.sessionOverride = session
    }

    // MARK: - TranscriptionProvider Protocol

    /// The plain-text entry point. A no-speech parse failure leaves
    /// `transcribeDetailed` wrapped in `TranscriptionAttemptFailure`; this
    /// unwraps it so a `transcribe` caller sees the ORIGINAL error, exactly as
    /// before the per-call outcome existed.
    func transcribe(audioURL: URL, language: String?, mode: Mode?, vocabulary: [Vocabulary]) async throws -> String {
        do {
            return try await transcribeDetailed(audioURL: audioURL, language: language, mode: mode, vocabulary: vocabulary).text
        } catch let failure as TranscriptionAttemptFailure {
            throw failure.underlying
        }
    }

    func transcribeDetailed(audioURL: URL, language: String?, mode: Mode?, vocabulary: [Vocabulary]) async throws -> TranscriptionOutcome {
        // The file NAME is not logged. `transcribe` also serves the file-import
        // flow, where the name is a document the user chose and is user content.
        // The extension is what the 415 format recovery below turns on, so that
        // is what a diagnosis needs.
        AppLogger.network.info("HyperWhisper Cloud transcription started (streaming v2) · fileExtension=\(audioURL.pathExtension, privacy: .public)")

        let (identifier, isLicensed) = try await preflightLicensedIdentifier(for: audioURL)

        let postProcessing = await resolvePostProcessing(mode: mode, vocabulary: vocabulary)

        let (accuracyTier, selectedModelId, transcriptionDomain) = Self.resolveSTTRouting(for: mode)
        let originalAudioURL = audioURL
        var audioURL = audioURL
        if accuracyTier == .assemblyAI && (selectedModelId == "dictation" || mode?.cloudTranscriptionModel == "dictation-medical") {
            try AssemblyAIDictationAudio.validateSelection(model: mode?.cloudTranscriptionModel ?? selectedModelId, language: language, domain: transcriptionDomain)
            audioURL = try await AssemblyAIDictationAudio.prepare(originalAudioURL)
        }
        defer { if audioURL != originalAudioURL { try? FileManager.default.removeItem(at: audioURL) } }
        let initialPrompt = resolveInitialPrompt(vocabulary: vocabulary, accuracyTier: accuracyTier, modelId: selectedModelId)

        AppLogger.network.debug("HyperWhisper Cloud post-processing config · enabled=\(postProcessing.enabled, privacy: .public) · provider=\(postProcessing.provider.displayName, privacy: .public) · hasPrompt=\(postProcessing.prompt != nil, privacy: .public)")
        AppLogger.network.debug("HyperWhisper Cloud initial prompt · hasCustomVocabulary=\(initialPrompt != nil, privacy: .public)")

        // =====================================================================
        // STEP 1: Resolve audio file size without loading the full payload into memory.
        // =====================================================================
        let (fileSizeBytes, contentType) = try await prepareUploadPayload(for: audioURL)

        // =====================================================================
        // STEP 2: Build the transcription request via the Rust shared core.
        // =====================================================================
        // Vocabulary gating is decided here in native code: when the catalog
        // drops `initial_prompt` the core gets an empty term list.
        let requestContext = TranscribeRequestContext(
            language: language,
            vocabularyTerms: (initialPrompt != nil)
                ? RustCoreMapping.boostVocabularyTerms(from: vocabulary)
                : [],
            accuracyTier: accuracyTier,
            modelId: selectedModelId.isEmpty ? nil : selectedModelId,
            domain: transcriptionDomain,
            mode: mode,
            userAgent: "HyperWhisper/\(Bundle.main.infoDictionary?["CFBundleShortVersionString"] as? String ?? "1.0")",
            fileSizeBytes: fileSizeBytes
        )

        // =====================================================================
        // STEP 3: Perform request via the shared executor + core retry loop.
        // =====================================================================
        //
        // Two recoveries nest here, and the ORDER matters:
        //
        //   format recovery (OUTER)  ->  licence recovery (INNER)  ->  send
        //
        // A 415 is orthogonal to auth, so re-encoding and then re-entering
        // licence recovery gives the WAV attempt the same stale-licence repair the
        // original upload had. Worst case is 2 format attempts x 2 licence
        // attempts = 4 uploads, and neither status is retried inside RustRetry
        // (the core classifies BadRequest and Unauthorized as terminal), so there
        // is no multiplicative blow-up. The reverse nesting would leave a
        // re-encoded upload unable to repair a licence that went stale mid-flight.
        //
        // CREDENTIAL CARRY-OVER: the two format attempts are separate licence
        // recoveries, so the WAV retry must start from the freshest identity the
        // first one proved — not the identity `transcribe` resolved minutes ago.
        // The 401 -> revalidate -> refresh -> 415 sequence throws out of the first
        // licence recovery, so its repaired identity never comes back as a
        // `TranscribeRequestResult`; `onLicenseRepaired` is how it escapes. Without
        // this the whole WAV upload goes out under the known-bad identifier, earns a
        // second 401, and burns another `/license/validate` round trip that can now
        // fail (rate limit) and sink the transcription outright.
        //
        // Safe to hold in a `var`: both closures are non-escaping and the two
        // attempts are strictly sequential, so there is no concurrent access. And it
        // is not an entitlement bypass — these values only ever come from
        // `licenseManager.getTranscriptionIdentifier()` after a live server
        // validation, and every request sent with them is still checked server-side.
        var attemptIdentifier = identifier
        var attemptIsLicensed = isLicensed

        // ONE trace across BOTH format attempts. The 415 path re-enters the
        // licence recovery, and a trace built inside it would let the WAV
        // attempt's defaults overwrite the original attempt's 401 and licence
        // repair on the same Sentry scope keys — losing exactly the evidence
        // HYPERWHISPER-T2 needs.
        let authRecoveryTrace = CloudAuthRecoveryTrace()

        let responseClock = ContinuousClock()
        let responseStart = responseClock.now
        let requestResult = try await CloudAudioFormatRecovery.withUnsupportedFormatRecovery(
            sourceURL: audioURL,
            maximumReencodedBytes: accuracyTier == .metaMuse
                ? CloudAudioFormatRecovery.metaMuseMaxReencodedUploadBytes
                : CloudAudioFormatRecovery.maxReencodedUploadBytes,
            reencode: { source, destination in
                try await CloudAudioFormatRecovery.reencodeToWAV(source: source, destination: destination)
            },
            send: { (uploadURL: URL, uploadContentTypeOverride: String?) async throws -> TranscribeRequestResult in
                try await Self.performTranscribeRequestWithLicenseRecovery(
                    identifier: attemptIdentifier,
                    isLicensed: attemptIsLicensed,
                    send: { sendIdentifier, sendIsLicensed in
                        try await self.sendTranscribeRequest(
                            requestContext,
                            identifier: sendIdentifier,
                            isLicensed: sendIsLicensed,
                            uploadURL: uploadURL,
                            // nil on the first attempt: keep the Content-Type the
                            // resolver already inferred for the original file.
                            uploadContentType: uploadContentTypeOverride ?? contentType
                        )
                    },
                    revalidate: { licenseKey in
                        await licenseManager.validateLicense(licenseKey)
                    },
                    currentIdentifier: {
                        await licenseManager.getTranscriptionIdentifier()
                    },
                    refreshServerAuthCache: { refreshedIdentifier in
                        try await creditManager.refreshServerLicenseCache(for: refreshedIdentifier)
                    },
                    onLicenseRepaired: { repairedIdentifier, repairedIsLicensed in
                        attemptIdentifier = repairedIdentifier
                        attemptIsLicensed = repairedIsLicensed
                    },
                    trace: authRecoveryTrace
                )
            }
        )
        let responseLatencyMs = Self.elapsedMilliseconds(from: responseStart, to: responseClock.now)
        let response = requestResult.response
        let successfulIdentifier = requestResult.identifier
        let successfulIsLicensed = requestResult.isLicensed
        let attemptDiagnostics = Self.responseDiagnostics(
            response: response,
            elapsedMs: responseLatencyMs,
            providerDisplayName: name
        )
        try throwIfCancelled()

        // Parse the success response via the core.
        let transcript = try await parseTranscribeResponse(response, attemptDiagnostics: attemptDiagnostics)

        // Capture the server-detected language so the pipeline can gate
        // language-sensitive post steps. The core's Transcript does not carry
        // the detected language; read it from the response body natively.
        let detectedLanguage = Self.detectedLanguage(from: response)

        // =====================================================================
        // STEP 4: Optionally call /post-process for AI correction
        // =====================================================================
        var serverCorrectedText: String?
        if postProcessing.enabled, let prompt = postProcessing.prompt, !transcript.text.isEmpty {
            serverCorrectedText = try await applyOptionalPostProcess(
                to: transcript.text,
                prompt: prompt,
                identifier: successfulIdentifier,
                isLicensed: successfulIsLicensed,
                mode: mode
            )
        }

        try throwIfCancelled()

        // Return the raw transcription text — may not be wrapped, so use the
        // lenient passthrough (strict extraction would wipe an unwrapped result).
        let cleanedText = TranscriptionTextProcessing.stripWrapperMarkers(transcript.text)
        let hasCorrection = serverCorrectedText != nil
        AppLogger.network.info("HyperWhisper Cloud transcription completed · chars=\(cleanedText.count, privacy: .public) · hasServerCorrection=\(hasCorrection, privacy: .public)")

        return TranscriptionOutcome(
            text: cleanedText,
            detectedLanguage: detectedLanguage,
            timestamps: nil,
            diagnostics: attemptDiagnostics,
            serverCorrectedText: serverCorrectedText,
            sentAccuracyTier: accuracyTier.rawValue,
            sentModelId: selectedModelId
        )
    }

    // MARK: - Transcription Preflight

    /// Fails fast before any upload: the file must exist, the Mac must be
    /// online, and the identity must be licensed. Returns that identity.
    private func preflightLicensedIdentifier(for audioURL: URL) async throws -> (identifier: String, isLicensed: Bool) {
        // Verify audio file exists
        guard FileManager.default.fileExists(atPath: audioURL.path) else {
            AppLogger.network.error("HyperWhisper Cloud transcription aborted · reason=Audio file missing")
            throw TranscriptionError.audioFileNotFound
        }

        // Check network connectivity
        guard NetworkStatus.shared.isOnline else {
            AppLogger.network.error("HyperWhisper Cloud transcription aborted · reason=Offline")
            throw TranscriptionError.transientNetwork(details: "No internet connection")
        }

        // Get identifier (license key or device ID)
        let (identifier, isLicensed) = await licenseManager.getTranscriptionIdentifier()

        AppLogger.network.debug("HyperWhisper Cloud identifier · licensed=\(isLicensed, privacy: .public) · hash=\(identifier.prefix(8), privacy: .private)")

        // Fail fast: the guest/device-credit path is dead server-side
        // (entitlement is enforced there), so an unlicensed request is doomed —
        // surface guidance instead of burning the upload and the network
        // round-trip on a 401. This does NOT skip audio preprocessing: the
        // recording flow already VAD-trimmed (and the import path already
        // re-encoded) before this provider was called. Fail-closed only; the
        // backend still validates the key. See HyperWhisperCloudEntitlement.
        try HyperWhisperCloudEntitlement.requireLicense(isLicensed: isLicensed, provider: name)

        return (identifier, isLicensed)
    }

    /// Whether this call runs Cloud /post-process, and with which prompt.
    private struct PostProcessingPlan {
        let provider: PostProcessingProvider
        let enabled: Bool
        let prompt: String?
    }

    /// Determine post-processing configuration based on mode settings.
    private func resolvePostProcessing(mode: Mode?, vocabulary: [Vocabulary]) async -> PostProcessingPlan {
        let postProcessingMode = mode.flatMap { PostProcessingMode(rawValue: $0.postProcessingMode) } ?? .cloud
        let selectedPostProcessingProvider = mode?.postProcessingProvider.flatMap { PostProcessingProvider(rawValue: $0) }
            ?? postProcessingMode.defaultProvider ?? .hyperwhisper
        let postProcessingEnabled = postProcessingMode != .off && selectedPostProcessingProvider == .hyperwhisper
        var postProcessingPrompt: String? = nil
        if postProcessingEnabled, let mode {
            postProcessingPrompt = await buildPostProcessingPrompt(for: mode, vocabulary: vocabulary)
        }

        return PostProcessingPlan(
            provider: selectedPostProcessingProvider,
            enabled: postProcessingEnabled,
            prompt: postProcessingPrompt
        )
    }

    /// The accuracy tier, the X-STT-Model and the X-STT-Domain a mode routes to.
    private static func resolveSTTRouting(
        for mode: Mode?
    ) -> (accuracyTier: CloudAccuracyTier, modelId: String, domain: String?) {
        // Resolve the accuracy tier early so we can gate the send path on the
        // catalog's `customVocabulary.supported` flag (a tier whose backend
        // drops `initial_prompt` must not be sent one).
        let accuracyTier = CloudAccuracyTier.fromStorageValue(mode?.cloudAccuracyTier)
        // X-STT-Model: the selected model within the provider/tier. Empty →
        // omit so the backend applies the provider default. Trim defensively.
        // cloudTranscriptionModel is shared with the BYOK path (Core Data
        // default "whisper-1"), so a HyperWhisper Cloud mode can carry a model
        // that doesn't belong to its tier. Resolve it against the tier's catalog
        // models (mirrors ModeEditorView.onAppear) so we never send a mismatched
        // X-STT-Model the backend 400s on; an unknown model falls back to the
        // tier default ("" → header omitted).
        let selectedModelId = resolvedSTTModelId(
            tier: accuracyTier,
            storedModelId: mode?.cloudTranscriptionModel
        )
        // X-STT-Domain: "medical" (assemblyAI) or nil.
        let trimmedDomain = mode?.cloudTranscriptionDomain?
            .trimmingCharacters(in: .whitespacesAndNewlines)
        let transcriptionDomain: String? = (trimmedDomain?.isEmpty == false) ? trimmedDomain : nil

        return (accuracyTier, selectedModelId, transcriptionDomain)
    }

    /// The vocabulary prompt, or nil when the selected model's catalog entry
    /// says it drops `initial_prompt`.
    private func resolveInitialPrompt(
        vocabulary: [Vocabulary],
        accuracyTier: CloudAccuracyTier,
        modelId: String
    ) -> String? {
        let candidatePrompt = buildInitialTranscriptionPrompt(vocabulary: vocabulary)
        let initialPrompt: String?
        // Vocabulary support is now model-specific (e.g. Deepgram nova-3 supports
        // keyterm but the catalog flags per-model). Gate on the selected model.
        if candidatePrompt != nil && !accuracyTier.supportsCustomVocabulary(forModelId: modelId) {
            AppLogger.network.info("HyperWhisper Cloud dropping initial_prompt · tier=\(accuracyTier.rawValue, privacy: .public) · model=\(modelId, privacy: .public) reason=catalog_unsupported")
            initialPrompt = nil
        } else {
            initialPrompt = candidatePrompt
        }
        return initialPrompt
    }

    /// STEP 1 of `transcribeDetailed`: the upload's size and Content-Type.
    private func prepareUploadPayload(for audioURL: URL) async throws -> (sizeBytes: Int64, contentType: String) {
        // File-existence/size preflight stays native (the core never touches
        // disk). resolveUploadFileSize also guards against a 0-byte race.
        let fileSizeBytes = try await resolveUploadFileSize(for: audioURL)
        try CloudAudioFormatRecovery.validateUploadSize(fileSizeBytes)
        let contentType = AudioMimeTypeResolver.infer(for: audioURL)

        AppLogger.transcription.debug(
            "HyperWhisper Cloud audio payload prepared · sizeKB=\(fileSizeBytes / 1024, privacy: .public) · contentType=\(contentType, privacy: .public) · strategy=file_upload"
        )

        return (fileSizeBytes, contentType)
    }

    // MARK: - Transcribe Request

    /// The inputs `sendTranscribeRequest` bakes into every attempt of one
    /// `transcribeDetailed` call. Only the identity and the upload file change
    /// between attempts, so those stay parameters.
    private struct TranscribeRequestContext {
        let language: String?
        let vocabularyTerms: [String]
        let accuracyTier: CloudAccuracyTier
        let modelId: String?
        let domain: String?
        let mode: Mode?
        let userAgent: String
        let fileSizeBytes: Int64
    }

    /// The core (`hyperwhisperCloudBuildTranscribeRequest`) builds the URL +
    /// query (device_id without a key, language, initial_prompt), the
    /// Authorization header (account key), the Content-Type, the routed
    /// X-STT-* headers, and the @raw raw-stream body.
    ///
    /// The native X-STT-Provider/-Model/-Domain (derived from the accuracy
    /// tier) are passed as the core's routed_* fields so the builder bakes
    /// the same headers. Vocabulary gating (catalog `supportsCustomVocabulary`)
    /// is decided by the caller: when dropped it passes an empty term list.
    ///
    /// Builds the request for a given identifier and sends it through the
    /// shared executor + core retry loop. Factored out so HYPERWHISPER-T2's
    /// retry-after-revalidation (in `transcribeDetailed`) can reuse it instead of duplicating
    /// the request-building/parseError/onTransportError wiring.
    ///
    /// `uploadURL` / `uploadContentType` are parameters rather than captures so
    /// the 415 format recovery in `transcribeDetailed` can re-send a WAV re-encode of the clip
    /// through this exact same wiring instead of duplicating it.
    private func sendTranscribeRequest(
        _ context: TranscribeRequestContext,
        identifier: String,
        isLicensed: Bool,
        uploadURL: URL,
        uploadContentType: String
    ) async throws -> HttpResponse {
        let params = RustCoreMapping.transcribeParams(
            audioPath: uploadURL.path,
            audioMime: uploadContentType,
            language: context.language,
            vocabulary: context.vocabularyTerms,
            baseURL: NetworkConfig.hyperwhisperCloudURL,
            // The `deviceID` branch is now unreachable from `transcribeDetailed` —
            // the HyperWhisperCloudEntitlement pre-check in
            // `preflightLicensedIdentifier` rejects
            // `isLicensed == false` before we get here. Kept because the
            // core's param shape is shared with other callers, and so the
            // guard stays the single place that encodes the policy.
            licenseKey: isLicensed ? identifier : nil,
            deviceID: isLicensed ? nil : identifier,
            routedProvider: context.accuracyTier.sttProvider,
            routedModel: context.modelId,
            routedDomain: context.domain,
            // Opt-out only: the core sends `X-Latency-Opt-Out: 1` when this
            // is false and nothing at all when it is true. `isEnabled` is
            // the opt-out, so it inverts.
            shareAnonymousSpeedData: !LatencyOptOut.isEnabled
        )

        let baseRequest: HttpRequest
        do {
            baseRequest = try hyperwhisperCloudBuildTranscribeRequest(params: params)
        } catch let err as HwTranscriptionError {
            throw RustCoreMapping.mapTranscriptionError(err, providerName: "HyperWhisper Cloud")
        }

        // The core does not add the platform `mode` query param or `User-Agent`
        // header (both are HW-Cloud-specific, not part of the shared contract).
        // Inject them natively while preserving everything the core built.
        var request = baseRequest
        if let mode = context.mode, let modeId = mode.id {
            request.url = Self.appendingModeQuery(to: request.url, modeId: modeId.uuidString)
        }
        request.headers.append(Header(name: "User-Agent", value: context.userAgent))
        HyperWhisperClientInfo.apply(to: &request)

        // fileSizeKB describes the ORIGINAL preflighted file — the 415 retry
        // uploads a WAV re-encode whose size differs; read `contentType=` to
        // tell the two attempts apart.
        AppLogger.network.info("HyperWhisper Cloud streaming request · sttProvider=\(context.accuracyTier.sttProvider, privacy: .public) · fileSizeKB=\(context.fileSizeBytes / 1024, privacy: .public) · contentType=\(uploadContentType, privacy: .public) · licensed=\(isLicensed, privacy: .public)")

        // Cancellation, file streaming, and DNS recovery stay native (in the
        // executor / session). The core decides retries via nextRetry(...).
        return try await RustRetry.perform(
            session: session,
            buildRequest: { request },
            parseError: { resp in
                // Map the core's classified error, enriching the HW-Cloud 402
                // credit context from the response body (remaining/required).
                do {
                    _ = try hyperwhisperCloudParseTranscribeResponse(resp: resp)
                    // 2xx never reaches parseError; a non-error parse is unexpected.
                    return TranscriptionError.invalidResponse(details: "unexpected non-error response")
                } catch let err as HwTranscriptionError {
                    return HyperWhisperRoutedTranscription.mapBackendError(err, resp: resp, providerName: "HyperWhisper Cloud")
                } catch {
                    return TranscriptionError.invalidResponse(details: error.localizedDescription)
                }
            },
            onTransportError: { urlError in
                // One-shot DNS-cache flush on a network flip — restores the
                // recovery the deleted native `performRequestWithRetry` did.
                // `resetSharedSessionAfterDnsFailure` is @MainActor and applies
                // the 60 s cross-call window shared with the warmup and the
                // routed providers, on top of RustRetry's one-shot gate.
                if HyperWhisperRoutedTranscription.isDnsError(urlError) {
                    await HyperWhisperRoutedTranscription.resetSharedSessionAfterDnsFailure()
                }
            }
        )
    }

    /// Parses a 2xx transcribe response through the core, logs the credit
    /// headers and invalidates the cached balance the request just charged.
    /// A 200 with no speech throws `TranscriptionAttemptFailure` carrying this
    /// attempt's diagnostics.
    private func parseTranscribeResponse(
        _ response: HttpResponse,
        attemptDiagnostics: TranscriptionAttemptDiagnostics
    ) async throws -> HwTranscript {
        let transcript: HwTranscript
        do {
            transcript = try hyperwhisperCloudParseTranscribeResponse(resp: response)
        } catch let err as HwTranscriptionError {
            // 200-but-no-speech surfaces here as a NoSpeech error. The server still
            // received and processed (and may have charged for) the request, so the
            // cached credit balance is now stale — invalidate it on this path too,
            // mirroring the success path below (which is otherwise skipped by this
            // re-throw). `defer` can't be used here because invalidateCache() awaits.
            await creditManager.invalidateCache()
            AppLogger.network.warning(
                "HyperWhisper Cloud response parse failed · outcome=response_parse_failed · source=\(attemptDiagnostics.attemptSource, privacy: .public) · backendProvider=\(attemptDiagnostics.backendSTTProvider ?? "unknown", privacy: .public) · backendModel=\(attemptDiagnostics.backendSTTModel ?? "unknown", privacy: .public) · status=\(attemptDiagnostics.httpStatusCode ?? -1, privacy: .public) · responseLatencyMs=\(attemptDiagnostics.responseLatencyMs ?? -1, privacy: .public) · requestId=\(attemptDiagnostics.backendRequestId ?? "unknown", privacy: .public)"
            )
            // The diagnostics of THIS attempt ride on the thrown wrapper; both
            // callers unwrap it at the call site and rethrow the mapped error.
            throw TranscriptionAttemptFailure(
                underlying: RustCoreMapping.mapTranscriptionError(err, providerName: "HyperWhisper Cloud"),
                diagnostics: attemptDiagnostics
            )
        }

        // Surface the credit balance for the cache/UI from the response headers.
        if let remaining = hyperwhisperCloudParseCreditsRemaining(resp: response) {
            AppLogger.network.info("HyperWhisper Cloud credits remaining · remaining=\(remaining, privacy: .public)")
        }
        if let used = hyperwhisperCloudParseCreditsUsed(resp: response) {
            AppLogger.network.info("HyperWhisper Cloud credits used · used=\(used, privacy: .public)")
        }

        // Invalidate the credit cache so the next balance fetch is fresh after
        // this transcription charged the account (HyperWhisperCloudManager
        // exposes only invalidateCache(), no value-setter).
        await creditManager.invalidateCache()

        return transcript
    }

    // MARK: - Optional Post-Processing

    /// STEP 4 of `transcribeDetailed`: runs /post-process over the raw transcript
    /// and returns the trimmed correction, or nil when there is none. A failure
    /// other than cancellation is logged and swallowed: the raw transcript still
    /// stands.
    private func applyOptionalPostProcess(
        to text: String,
        prompt: String,
        identifier: String,
        isLicensed: Bool,
        mode: Mode?
    ) async throws -> String? {
        AppLogger.network.info("HyperWhisper Cloud calling /post-process endpoint")

        do {
            try throwIfCancelled()

            // Dictated break commands must never reach the LLM — it merges
            // mid-body breaks whatever the prompt says (issue #1). Mirror
            // AIPostProcessor.performAIPostProcessingPreservingBreaks: split
            // on the dictated commands, post-process each segment separately,
            // and restore the breaks afterwards. A transcript with no dictated
            // break is a single segment and takes the old single-call path.
            let segments = TranscriptionTextProcessing.splitOnDictatedBreaks(text)
            let corrected: String
            if segments.count > 1 {
                AppLogger.network.info("HyperWhisper Cloud post-processing \(segments.count, privacy: .public) dictated segments separately")
                var processed: [String] = []
                for segment in segments {
                    try throwIfCancelled()
                    let output = try await performPostProcess(
                        session: session,
                        text: segment,
                        prompt: prompt,
                        identifier: identifier,
                        isLicensed: isLicensed,
                        mode: mode
                    )
                    processed.append(output.trimmingCharacters(in: .whitespacesAndNewlines))
                }
                corrected = processed.filter { !$0.isEmpty }.joined(separator: "\n\n")
            } else {
                corrected = try await performPostProcess(
                    session: session,
                    text: text,
                    prompt: prompt,
                    identifier: identifier,
                    isLicensed: isLicensed,
                    mode: mode
                )
            }

            try throwIfCancelled()

            if !corrected.isEmpty {
                // The backend already enforces the completion policy server-side
                // (rejects incomplete/truncated output there) — use the returned
                // text as-is rather than re-extracting wrapper markers here.
                let trimmedCorrected = corrected.trimmingCharacters(in: .whitespacesAndNewlines)
                if !trimmedCorrected.isEmpty {
                    AppLogger.network.debug("HyperWhisper Cloud stored corrected text · chars=\(trimmedCorrected.count, privacy: .public)")
                    return trimmedCorrected
                }
            }
            return nil
        } catch is CancellationError {
            AppLogger.network.info("HyperWhisper Cloud post-processing cancelled")
            throw CancellationError()
        } catch {
            // Post-processing failed, but we still have the raw transcription
            // A Cloud error is thrown as `serverError(message:)` holding the
            // Cloud's `message`, which can carry an upstream provider's error
            // body that echoes the transcript (#1679). The error's identity and
            // status are public; its description is private.
            let nsError = error as NSError
            let serverStatus = TranscriptionError.serverStatus(of: error)
            AppLogger.network.warning("HyperWhisper Cloud post-processing failed · errorDomain=\(nsError.domain, privacy: .public) · errorCode=\(nsError.code, privacy: .public) · serverStatus=\(serverStatus, privacy: .public) · description=\(error.localizedDescription, privacy: .private)")

            // Log to Sentry so we get alerted about real post-processing failures.
            // Same rule as the log line above: send identifiers only. The
            // error is rebuilt without its description or userInfo, and the
            // fingerprint is domain + code + server status, so a Cloud
            // message that echoes the transcript never reaches Sentry and
            // each distinct message does not open a new issue (#1679).
            SentryService.capture(
                error: SentryService.identifierOnlyError(error),
                message: "HyperWhisper Cloud post-processing failed",
                tags: [
                    "component": "post_process",
                    "provider": "hyperwhisper_cloud",
                    "server_status": serverStatus
                ],
                fingerprint: ["post-process-failure", nsError.domain, String(nsError.code), serverStatus]
            )

            // Continue without AI enhancement
            return nil
        }
    }

    /// Sends a licensed transcription request, repairing a stale cached license
    /// exactly once when the HTTP retry layer surfaces a 401/403 as
    /// `TranscriptionError.unauthorized`.
    ///
    /// The retry is deliberately gated on both the live validation verdict and
    /// the freshly resolved identifier still being licensed. A revoked/expired
    /// license must keep the original unauthorized failure instead of silently
    /// re-sending the audio against the guest/device wallet.
    struct TranscribeRequestResult {
        let response: HttpResponse
        let identifier: String
        let isLicensed: Bool
    }

    /// - Parameter onLicenseRepaired: Reports the freshly validated identity the
    ///   moment it is proven usable — after the live `/license/validate` verdict,
    ///   after the resolved identity is confirmed still licensed, and after the
    ///   server-side auth cache was refreshed for it. It fires BEFORE the retry
    ///   send, so a caller still learns the repaired identity when that send then
    ///   fails for an unrelated reason (a 415, say) and no `TranscribeRequestResult`
    ///   is ever returned. Nothing here is fabricated or cached client-side: this
    ///   is the same identity `currentIdentifier` resolved, and every request made
    ///   with it is still validated server-side.
    static func performTranscribeRequestWithLicenseRecovery(
        identifier: String,
        isLicensed: Bool,
        send: (String, Bool) async throws -> HttpResponse,
        revalidate: (String) async -> LicenseValidationResult,
        currentIdentifier: () async -> (identifier: String, isLicensed: Bool),
        refreshServerAuthCache: (String) async throws -> Void,
        onLicenseRepaired: (String, Bool) -> Void = { _, _ in },
        trace: CloudAuthRecoveryTrace = CloudAuthRecoveryTrace()
    ) async throws -> TranscribeRequestResult {
        trace.beginAttempt(licensedAtSend: isLicensed)
        do {
            let response = try await send(identifier, isLicensed)
            trace.finish(.succeededFirstSend)
            return TranscribeRequestResult(
                response: response,
                identifier: identifier,
                isLicensed: isLicensed
            )
        } catch let requestError as TranscriptionError {
            // Record the status the first send was refused with BEFORE the guard,
            // so a report still carries it when the guard sends us straight out.
            if case .unauthorized(_, let status) = requestError {
                trace.recordFirstStatus(status)
            }
            guard case .unauthorized = requestError, isLicensed else {
                // Two distinct give-up reasons shared one silent `throw`: the
                // error was not an auth refusal at all, or it was but the client
                // never believed it held a licence, so no repair was attempted.
                if case .unauthorized = requestError {
                    trace.finish(.notLicensedNoRetry)
                    AppLogger.network.warning("HyperWhisper Cloud transcribe refused · unlicensed identity, no licence repair attempted")
                } else {
                    trace.finish(.otherErrorFirstSend)
                }
                throw requestError
            }

            AppLogger.network.warning("HyperWhisper Cloud transcribe refused · status=\(trace.firstStatusForLog, privacy: .public) · forcing license revalidation and retrying once")
            let revalidation = await revalidate(identifier)
            do {
                // Logging only — the same `CancellationError` leaves by the same
                // path. Without it a cancellation here is the one exit that
                // stamps no outcome, and the scope keeps `state=running` with a
                // real status on it until some later transcription overwrites it.
                try Task.checkCancellation()
            } catch {
                trace.finish(.cancelled)
                throw error
            }
            trace.recordRevalidation(isValid: revalidation.isValid)
            guard revalidation.isValid else {
                trace.finish(.revalidationInvalid)
                AppLogger.network.warning("HyperWhisper Cloud licence revalidation rejected the identity · preserving unauthorized response")
                throw requestError
            }

            let refreshed = await currentIdentifier()
            // The identifier itself is a licence key — only ever record whether
            // it CHANGED, never the value.
            trace.recordReresolvedIdentity(
                isLicensed: refreshed.isLicensed,
                changed: refreshed.identifier != identifier
            )
            guard refreshed.isLicensed else {
                trace.finish(.reresolvedIdentityUnlicensed)
                AppLogger.network.warning("HyperWhisper Cloud re-resolved identity is no longer licensed · preserving unauthorized response")
                throw requestError
            }

            do {
                try await refreshServerAuthCache(refreshed.identifier)
            } catch is CancellationError {
                trace.finish(.cancelled)
                throw CancellationError()
            } catch {
                if HyperWhisperCloudManager.isCancellationError(error) {
                    trace.finish(.cancelled)
                    throw CancellationError()
                }
                trace.finish(.serverCacheRefreshFailed)
                AppLogger.network.warning("HyperWhisper Cloud server license-cache refresh failed · preserving unauthorized response")
                throw requestError
            }

            // Publish the repaired identity BEFORE the retry send: if that send
            // fails (e.g. the format 415), this function throws and the caller
            // would otherwise never see the identity that the licence repair
            // just produced.
            onLicenseRepaired(refreshed.identifier, refreshed.isLicensed)

            let response: HttpResponse
            do {
                response = try await send(refreshed.identifier, refreshed.isLicensed)
            } catch {
                // Logging only — the same error leaves by the same path. Without
                // this, a licence repair that worked and a retry that was refused
                // again are indistinguishable in the report.
                if error is CancellationError || HyperWhisperCloudManager.isCancellationError(error) {
                    // Must be tested FIRST. `RustRetry.perform` normalises a
                    // cancelled upload into `CancellationError`, and letting one
                    // fall through would file a user pressing stop as a retry
                    // failure — poisoning the bucket that decides whether the
                    // server or the client is at fault.
                    trace.finish(.cancelled)
                } else if let retryError = error as? TranscriptionError,
                          case .unauthorized(_, let status) = retryError {
                    trace.recordRetryStatus(status)
                    trace.finish(.retrySendRefusedAgain)
                    AppLogger.network.error("HyperWhisper Cloud retry after licence repair was refused again · status=\(trace.retryStatusForLog, privacy: .public)")
                } else {
                    trace.finish(.retrySendFailedOther)
                }
                throw error
            }
            trace.finish(.succeededAfterRepair)
            return TranscribeRequestResult(
                response: response,
                identifier: refreshed.identifier,
                isLicensed: refreshed.isLicensed
            )
        } catch {
            // The typed `catch` above only sees `TranscriptionError`, so a
            // cancelled first send used to leave without stamping any outcome at
            // all. Logging only — the same error leaves by the same path.
            if error is CancellationError || HyperWhisperCloudManager.isCancellationError(error) {
                trace.finish(.cancelled)
            } else {
                trace.finish(.otherErrorFirstSend)
            }
            throw error
        }
    }

    // MARK: - Rust Core Helpers (mode query, response diagnostics)

    private struct NoSpeechFlagResponse: Decodable {
        let noSpeechDetected: Bool?

        enum CodingKeys: String, CodingKey {
            case noSpeechDetected = "no_speech_detected"
        }
    }

    /// Build a metadata-only snapshot. Decode only the response flag needed by
    /// the diagnostic and never retain the body or transcript result.
    static func responseDiagnostics(
        response: HttpResponse,
        elapsedMs: Int,
        providerDisplayName: String = "HyperWhisper Cloud"
    ) -> TranscriptionAttemptDiagnostics {
        func header(_ name: String) -> String? {
            response.headers.first { $0.name.caseInsensitiveCompare(name) == .orderedSame }?.value
        }

        let decoded = try? JSONDecoder().decode(NoSpeechFlagResponse.self, from: response.body)
        let noSpeechDetected = decoded?.noSpeechDetected

        return TranscriptionAttemptDiagnostics(
            attemptSource: "cloud_instrumented",
            providerDisplayName: providerDisplayName,
            backendRequestId: header("X-Request-ID"),
            backendSTTProvider: header("X-STT-Provider"),
            backendSTTModel: header("X-STT-Model"),
            backendNoSpeechDetected: noSpeechDetected,
            httpStatusCode: Int(response.status),
            responseLatencyMs: elapsedMs,
            providerAttemptMs: nil
        )
    }

    static func elapsedMilliseconds(
        from start: ContinuousClock.Instant,
        to end: ContinuousClock.Instant
    ) -> Int {
        let components = start.duration(to: end).components
        return Int(components.seconds) * 1_000 + Int(components.attoseconds / 1_000_000_000_000_000)
    }

    /// Append the HW-Cloud-specific `mode` query param to a core-built URL. The
    /// shared contract has no `mode` field, so this stays native. Appends with
    /// the correct `?`/`&` separator and percent-encodes the value.
    private static func appendingModeQuery(to urlString: String, modeId: String) -> String {
        let separator = urlString.contains("?") ? "&" : "?"
        let encoded = modeId.addingPercentEncoding(withAllowedCharacters: .urlQueryAllowed) ?? modeId
        return "\(urlString)\(separator)mode=\(encoded)"
    }

    /// Read the server-detected language from a success response body. The
    /// core's `HwTranscript` doesn't carry it, so parse it natively. Empty → nil.
    private static func detectedLanguage(from response: HttpResponse) -> String? {
        guard let json = try? JSONSerialization.jsonObject(with: response.body) as? [String: Any],
              let lang = (json["language"] as? String)?.trimmingCharacters(in: .whitespacesAndNewlines),
              !lang.isEmpty else {
            return nil
        }
        return lang
    }

    // MARK: - Post-Process Failure Diagnostics

    /// Emits a detailed diagnostics line for a failed request. Meant for the -1200 / TLS-handshake
    /// black-box — walks the NSError chain, pulls CFStream SSL subcode + SecCopyErrorMessageString,
    /// derives which phase of the transaction failed from partial URLSessionTaskMetrics, and logs
    /// path metadata (proxy/Private Relay, local/remote addr, negotiated TLS version/cipher).
    private func logFailureDiagnostics(error: Error, metricsDelegate: TaskMetricsDelegate, attempt: Int, attemptElapsedMs: Int) {
        // 1. Full NSError chain
        var chain: [String] = []
        var current: NSError? = error as NSError
        var depth = 0
        while let e = current, depth < 8 {
            chain.append("\(e.domain):\(e.code)")
            current = e.userInfo[NSUnderlyingErrorKey] as? NSError
            depth += 1
        }
        let errorChain = chain.joined(separator: "->")

        // 2. CFStream SSL subcode
        let nsError = error as NSError
        let cfStreamDomain = (nsError.userInfo["_kCFStreamErrorDomainKey"] as? Int) ?? -1
        let cfStreamCode = (nsError.userInfo["_kCFStreamErrorCodeKey"] as? Int) ?? 0
        var sslMessage = "n/a"
        if cfStreamDomain == 3 && cfStreamCode != 0 {
            if let msg = SecCopyErrorMessageString(OSStatus(cfStreamCode), nil) as String? {
                sslMessage = msg
            }
        }

        // 3. Failure phase from partial URLSessionTaskMetrics
        var phase = "unknown"
        var isProxy = false
        var localAddr = "n/a"
        var remoteAddr = "n/a"
        var dnsProto = "n/a"
        var tlsProto = "n/a"
        var tlsCipher: UInt16 = 0
        var netProto = "n/a"

        if let metrics = metricsDelegate.metrics, let tx = metrics.transactionMetrics.last {
            if tx.domainLookupStartDate != nil && tx.domainLookupEndDate == nil {
                phase = "dns"
            } else if tx.connectStartDate != nil && tx.connectEndDate == nil {
                phase = "tcp-connect"
            } else if tx.secureConnectionStartDate != nil && tx.secureConnectionEndDate == nil {
                phase = "tls-handshake"
            } else if tx.requestStartDate != nil && tx.requestEndDate == nil {
                phase = "upload"
            } else if tx.requestEndDate != nil && tx.responseStartDate == nil {
                phase = "server-wait"
            } else if tx.responseStartDate != nil && tx.responseEndDate == nil {
                phase = "post-response"
            } else if tx.fetchStartDate != nil && tx.domainLookupStartDate == nil && tx.connectStartDate == nil {
                phase = "pre-dns"
            }

            isProxy = tx.isProxyConnection
            localAddr = tx.localAddress ?? "n/a"
            remoteAddr = tx.remoteAddress ?? "n/a"
            dnsProto = String(describing: tx.domainResolutionProtocol)
            if let v = tx.negotiatedTLSProtocolVersion {
                tlsProto = String(format: "0x%04x", v.rawValue)
            }
            if let c = tx.negotiatedTLSCipherSuite {
                tlsCipher = c.rawValue
            }
            netProto = tx.networkProtocolName ?? "n/a"
        }

        AppLogger.network.error(
            "HyperWhisper Cloud failure diagnostics · attempt=\(attempt, privacy: .public) · attemptElapsedMs=\(attemptElapsedMs, privacy: .public) · phase=\(phase, privacy: .public) · errorChain=\(errorChain, privacy: .public) · cfStreamDomain=\(cfStreamDomain, privacy: .public) · cfStreamCode=\(cfStreamCode, privacy: .public) · sslMessage=\(sslMessage, privacy: .public) · isProxy=\(isProxy, privacy: .public) · localAddr=\(localAddr, privacy: .public) · remoteAddr=\(remoteAddr, privacy: .public) · dnsProto=\(dnsProto, privacy: .public) · tlsProto=\(tlsProto, privacy: .public) · tlsCipher=\(tlsCipher, privacy: .public) · netProto=\(netProto, privacy: .public)"
        )
    }

    // MARK: - Post-Processing Request

    /// Calls the /post-process endpoint for AI text correction
    private func performPostProcess(
        session: URLSession,
        text: String,
        prompt: String,
        identifier: String,
        isLicensed: Bool,
        mode: Mode? = nil
    ) async throws -> String {
        guard let url = URL(string: NetworkConfig.hyperwhisperCloudURL + NetworkConfig.hyperwhisperCloudPostProcessEndpoint) else {
            throw TranscriptionError.serverError(statusCode: 0, message: "Invalid post-process URL")
        }

        var request = URLRequest(url: url)
        request.httpMethod = "POST"
        request.setValue("application/json", forHTTPHeaderField: "Content-Type")
        request.setValue("HyperWhisper/\(Bundle.main.infoDictionary?["CFBundleShortVersionString"] as? String ?? "1.0")",
                       forHTTPHeaderField: "User-Agent")
        HyperWhisperClientInfo.apply(to: &request)

        let cloudPPModel = CloudPostProcessingModel.fromStorageValue(mode?.cloudPostProcessingModel)
        if let llmHeader = cloudPPModel.llmProviderHeader {
            request.setValue(llmHeader, forHTTPHeaderField: "X-LLM-Provider")
        }
        if let llmModelHeader = cloudPPModel.llmModelHeader {
            request.setValue(llmModelHeader, forHTTPHeaderField: "X-LLM-Model")
        }
        if let recordingID = RecordingID.current {
            request.setValue(recordingID, forHTTPHeaderField: RecordingID.header)
        }

        // Build JSON body
        var body: [String: Any] = [
            "text": text,
            "prompt": prompt
        ]

        if isLicensed {
            body["license_key"] = identifier
        } else {
            body["device_id"] = identifier
        }

        request.httpBody = try JSONSerialization.data(withJSONObject: body)

        // Perform request with retry
        var lastError: Error?
        for attempt in 1...Self.maxRetryAttempts {
            try throwIfCancelled()

            AppLogger.network.info(
                "HyperWhisper Cloud post-process attempt started · attempt=\(attempt, privacy: .public)/\(Self.maxRetryAttempts, privacy: .public)"
            )
            let attemptStart = Date()
            let metricsDelegate = TaskMetricsDelegate()
            do {
                let (data, response) = try await session.data(for: request, delegate: metricsDelegate)
                try throwIfCancelled()

                guard let httpResponse = response as? HTTPURLResponse else {
                    throw TranscriptionError.invalidResponse(details: "Invalid server response")
                }

                if httpResponse.statusCode != 200 {
                    try handleHTTPError(statusCode: httpResponse.statusCode, data: data, httpResponse: httpResponse)
                }

                guard let json = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
                      let corrected = json["corrected"] as? String else {
                    throw TranscriptionError.serverError(statusCode: httpResponse.statusCode, message: "Failed to parse post-process response")
                }

                return corrected
            } catch is CancellationError {
                AppLogger.network.info("HyperWhisper Cloud post-process cancelled · attempt=\(attempt, privacy: .public)")
                throw CancellationError()
            } catch let error as TranscriptionError {
                switch error {
                case .insufficientCredits, .unauthorized, .rateLimited:
                    throw error
                default:
                    lastError = error
                }
            } catch {
                if isCancellationError(error) {
                    AppLogger.network.info("HyperWhisper Cloud post-process cancelled · attempt=\(attempt, privacy: .public)")
                    throw CancellationError()
                }

                let attemptElapsedMs = Int(Date().timeIntervalSince(attemptStart) * 1000)
                logFailureDiagnostics(error: error, metricsDelegate: metricsDelegate, attempt: attempt, attemptElapsedMs: attemptElapsedMs)
                lastError = error
            }

            if attempt < Self.maxRetryAttempts {
                let delay = Self.initialRetryDelaySeconds * pow(2.0, Double(attempt - 1))
                AppLogger.network.warning("HyperWhisper Cloud post-process retry · attempt=\(attempt)/\(Self.maxRetryAttempts) · delaySeconds=\(delay, privacy: .public)")
                try throwIfCancelled()
                try await Task.sleep(nanoseconds: UInt64(delay * 1_000_000_000))
            }
        }

        throw lastError ?? TranscriptionError.transientNetwork(details: "Post-process request failed")
    }

    private func isCancellationError(_ error: Error) -> Bool {
        if error is CancellationError {
            return true
        }

        let nsError = error as NSError
        if nsError.domain == NSURLErrorDomain && nsError.code == NSURLErrorCancelled {
            return true
        }

        return Task.isCancelled
    }

    private func throwIfCancelled(_ error: Error? = nil) throws {
        if let error, isCancellationError(error) {
            throw CancellationError()
        }

        if Task.isCancelled {
            throw CancellationError()
        }
    }

    // MARK: - Error Handling

    /// Handles HTTP error responses and throws appropriate TranscriptionError
    private func handleHTTPError(statusCode: Int, data: Data, httpResponse: HTTPURLResponse) throws {
        let responseString = String(data: data, encoding: .utf8) ?? "No response body"
        // A full header dump is not safe to print: `allHeaderFields` carries
        // whatever the server sent, `Set-Cookie` and credential echoes included.
        // Take a fixed allowlist of the diagnostic ones instead.
        //
        // NOTE ON REACH: this is the POST-PROCESS path only. Its one caller is
        // `performPostProcess` below. The /transcribe refusals that make up
        // HYPERWHISPER-T2 do NOT come through here — they are classified by the
        // Rust core and mapped in the `parseError` closure above, which is where
        // the status is now read off the response. Do not instrument this frame
        // expecting to see a transcribe failure.
        let diagnosticHeaderNames = [
            "x-request-id", "fly-request-id", "retry-after", "content-type", "x-stt-provider"
        ]
        let headerDump = diagnosticHeaderNames
            .compactMap { name in
                httpResponse.value(forHTTPHeaderField: name).map { "\(name): \($0)" }
            }
            .joined(separator: ", ")
        AppLogger.network.error("HyperWhisper Cloud error · status=\(statusCode, privacy: .public) · headers=\(headerDump, privacy: .public)")

        // Try to parse structured error from JSON response
        if let errorJson = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
           let errorMessage = errorJson["message"] as? String ?? errorJson["error"] as? String {

            let serverContext = errorJson["context"] as? [String: Any]
            let contextDump = serverContext?.map { "\($0.key): \($0.value)" }.joined(separator: ", ") ?? "none"
            let contextKeys = serverContext?.keys.sorted().joined(separator: ",") ?? "none"
            // A failed upstream call's `message` can carry that provider's error
            // body, which can echo the transcript or the vocabulary prompt (#1679).
            // `context` values are free-form server JSON, so they are private too;
            // the status, the message length and the context key names stay public.
            AppLogger.network.error("HyperWhisper Cloud API error · status=\(statusCode, privacy: .public) · messageLen=\(errorMessage.count, privacy: .public) · message=\(errorMessage, privacy: .private) · contextKeys=\(contextKeys, privacy: .public) · context=\(contextDump, privacy: .private)")

            switch statusCode {
            case 402:
                let denial = HyperWhisperCloudCreditDenial(errorJson: errorJson, message: errorMessage)
                if let invalidMessage = denial.invalidExhaustedBalanceMessage {
                    throw TranscriptionError.invalidResponse(details: invalidMessage)
                }
                throw TranscriptionError.insufficientCredits(
                    remaining: denial.remainingForTranscriptionError,
                    required: denial.requiredForTranscriptionError
                )
            case 429:
                let retryAfter = httpResponse.value(forHTTPHeaderField: "Retry-After").flatMap { Int($0) }
                throw TranscriptionError.rateLimited(retryAfter: retryAfter)
            case 401, 403:
                throw TranscriptionError.unauthorized(provider: "HyperWhisper Cloud", statusCode: statusCode)
            case 400:
                throw TranscriptionError.serverError(statusCode: statusCode, message: errorMessage)
            case 500...599:
                throw TranscriptionError.serverError(statusCode: statusCode, message: errorMessage)
            default:
                throw TranscriptionError.serverError(statusCode: statusCode, message: errorMessage)
            }
        }

        // Generic error handling
        let preview = responseString.prefix(200)
        AppLogger.network.error("HyperWhisper Cloud HTTP error (no JSON) · status=\(statusCode, privacy: .public) · bodyPreview=\(preview, privacy: .private)")

        switch statusCode {
        case 429:
            let retryAfter = httpResponse.value(forHTTPHeaderField: "Retry-After").flatMap { Int($0) }
            throw TranscriptionError.rateLimited(retryAfter: retryAfter)
        case 402:
            throw TranscriptionError.insufficientCredits(remaining: 0, required: 0)
        case 401, 403:
            throw TranscriptionError.unauthorized(provider: "HyperWhisper Cloud", statusCode: statusCode)
        case 408, 504:
            throw TranscriptionError.timeout(operation: "transcription")
        case 500...599:
            throw TranscriptionError.serverError(statusCode: statusCode, message: "HyperWhisper Cloud server error")
        case 400:
            throw TranscriptionError.serverError(statusCode: statusCode, message: "Invalid request")
        default:
            throw TranscriptionError.invalidResponse(details: "HTTP \(statusCode)")
        }
    }

    // MARK: - Prompt Building

    /// Build the system prompt for server-side post-processing using existing PromptBuilder logic.
    /// Uses pre-captured applicationContext from the pipeline when available, falling back to
    /// fresh gathering if nil (which will see HyperWhisper's own window).
    private func buildPostProcessingPrompt(for mode: Mode, vocabulary: [Vocabulary]) async -> String {
        return await MainActor.run {
            let appContext = self.applicationContext ?? ApplicationContextGatherer.shared.gatherContext()
            appContext.logSummary(label: "HyperWhisper Cloud", preCaptured: self.applicationContext != nil)

            // Concatenate static prompt + dynamic info for HW Cloud backend
            let systemPrompt = PromptBuilder.systemPrompt(
                for: mode,
                applicationContext: appContext
            )
            let systemInfo = PromptBuilder.systemInfo(
                for: mode,
                vocabulary: vocabulary,
                applicationContext: appContext
            )
            return systemPrompt + "\n\n" + systemInfo
        }
    }

    /// DEEPGRAM VOCABULARY LIMIT:
    /// Deepgram supports a maximum of 100 terms per request for vocabulary boosting.
    /// Terms beyond this limit are silently dropped by the API.
    private static let maxKeywords = 100

    /// Builds the vocabulary terms for Deepgram keyterm prompting
    /// Returns a comma-separated list of terms (max 100)
    ///
    /// KEYTERM PROMPTING (Nova-3):
    /// This function extracts vocabulary terms from Core Data entities.
    /// Terms are sent as comma-separated string via initial_prompt query parameter.
    ///
    /// The backend uses Deepgram's 'keyterm' parameter:
    ///   - Works with BOTH monolingual and multilingual transcription
    ///   - Up to 90% improvement in Keyword Recall Rate (KRR)
    ///   - Plain strings without intensifiers (not term:1.5 format)
    ///   - Max 500 tokens, recommended 20-50 terms for best results
    ///
    /// Reference: https://developers.deepgram.com/docs/keyterm
    ///
    /// NOTE: Only the first 100 unique terms are included due to Deepgram's limit.
    /// The VocabularyView should also enforce this limit to provide better UX.
    private func buildInitialTranscriptionPrompt(vocabulary: [Vocabulary]) -> String? {
        // Route through the shared sanitizer so every vocabulary egress path
        // applies identical filtering, sanitization, and dedup (#769).
        let sanitizedEntries = RustCoreMapping.boostVocabularyTerms(from: vocabulary)
        let entries = Array(sanitizedEntries.prefix(Self.maxKeywords))
        if sanitizedEntries.count > Self.maxKeywords {
            AppLogger.transcription.warning("Custom vocabulary truncated to \(Self.maxKeywords) items (Deepgram limit)")
        }

        guard !entries.isEmpty else {
            return nil
        }

        // Return comma-separated list for Deepgram keywords
        // The backend will convert to "term:intensifier" format
        return entries.joined(separator: ",")
    }

    private func resolveUploadFileSize(for audioURL: URL) async throws -> Int64 {
        var lastError: Error?

        for attempt in 1...5 {
            do {
                let attributes = try FileManager.default.attributesOfItem(atPath: audioURL.path)
                if let size = attributes[.size] as? Int64, size > 0 {
                    if attempt > 1 {
                        AppLogger.network.debug("HyperWhisper Cloud file size resolved after retry · attempt=\(attempt, privacy: .public) · sizeKB=\(size / 1024, privacy: .public)")
                    }
                    return size
                }
                lastError = TranscriptionError.audioFileNotFound
            } catch {
                lastError = error
            }

            let delayMs = min(80, 12 * (1 << (attempt - 1)))
            AppLogger.network.debug("HyperWhisper Cloud retrying file size lookup · attempt=\(attempt, privacy: .public) · delayMs=\(delayMs, privacy: .public)")
            try? await Task.sleep(nanoseconds: UInt64(delayMs) * 1_000_000)
        }

        throw lastError ?? TranscriptionError.audioFileNotFound
    }
}

// MARK: - URLSession Task Metrics Delegate

/// Lightweight delegate that captures URLSessionTaskMetrics for network timing diagnostics.
/// Passed as the per-request delegate to `session.upload(for:fromFile:delegate:)`.
private final class TaskMetricsDelegate: NSObject, URLSessionTaskDelegate, @unchecked Sendable {
    /// Collected after the task finishes; read by the caller to log timing breakdown.
    private(set) var metrics: URLSessionTaskMetrics?

    func urlSession(_ session: URLSession, task: URLSessionTask, didFinishCollecting metrics: URLSessionTaskMetrics) {
        self.metrics = metrics
    }
}
