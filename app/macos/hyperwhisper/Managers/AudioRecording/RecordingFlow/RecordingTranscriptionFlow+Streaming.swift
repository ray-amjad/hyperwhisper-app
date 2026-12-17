//
//  RecordingTranscriptionFlow+Streaming.swift
//  hyperwhisper
//
//  Created by modularization refactoring
//

import Foundation
import FluidAudio
import KeyboardShortcuts

extension RecordingTranscriptionFlow {

    // MARK: - Streaming Transcription Helpers

    private func normalizedStreamingLanguage(
        _ language: String,
        provider: String,
        model: String?
    ) -> String {
        switch StreamingTranscriptionProvider.fromStorageValue(provider) {
        case .parakeetLocal:
            return Self.parakeetAllowedLanguage(language, model: model)
        default:
            // Nemotron flows through here — its language was already snapped
            // client-side via `normalizeStreamingLanguageForCurrentProvider`.
            // Callers always pass either a real code or "auto" (empty strings
            // are normalized to "auto" at the SettingsManager boundary via
            // `streamingLanguageEffective`), so just pass through.
            return language
        }
    }

    /// Parakeet has a hard allow-list: V2 only speaks English, V3 only speaks
    /// the 25 codes baked into the multilingual ship. Everything else snaps
    /// back to "en" — passing an unsupported code to the WordAgreementEngine
    /// regresses output silently.
    private static func parakeetAllowedLanguage(_ language: String, model: String?) -> String {
        let versionId = model ?? ParakeetModelManager.Constants.v3ModelId
        if versionId == ParakeetModelManager.Constants.v2ModelId { return "en" }
        return ParakeetModelManager.Constants.v3Languages.keys.contains(language) ? language : "en"
    }

    func resetStreamingSessionState(
        cancelService: Bool,
        resetRecordingUI: Bool = false,
        resetLastTranscription: Bool = false
    ) async {
        let serviceToCancel = streamingService

        recordingMaxDurationTimer?.invalidate()
        recordingMaxDurationTimer = nil
        streamingMaxDurationTimer?.invalidate()
        streamingMaxDurationTimer = nil
        streamingStartTime = nil
        isStreamingActive = false
        streamingService = nil
        streamingAccumulatedText = ""
        streamingPreviewTextSnapshot = ""
        streamingDeliveryMode = .directInsert
        streamingTargetBundleId = nil
        sessionStartedWithTextDeliverySuppressed = false
        recordingLifecycle.audioLevel = 0
        recordingLifecycle.endSilentMicrophoneWatch()

        if cancelService {
            await serviceToCancel?.cancel()
        }

        await MainActor.run {
            if resetRecordingUI {
                appState?.recordingState = .idle
                appState?.showRecordingDialog = false
            }
            appState?.streamingConnectionState = .idle
            appState?.streamingText = ""
            appState?.showStreamingPreview = false
            if resetLastTranscription {
                appState?.lastTranscription = ""
            }
            appState?.isStreamingShortcutTriggered = false
            KeyboardShortcuts.disable(.cancelRecording)
            StreamingPreviewWindowManager.shared.close()
        }
    }

    /// Start streaming transcription session.
    ///
    /// **STREAMING TRANSCRIPTION FLOW:**
    /// 1. Determine the streaming provider strategy based on settings
    /// 2. Create StreamingTranscriptionClient with the chosen strategy
    /// 3. Get authentication credentials (license key, device ID, or API key)
    /// 4. Build vocabulary terms from global vocabulary (if provider supports it)
    /// 5. Set up callbacks for transcript updates, completion, and errors
    /// 6. Start the streaming session (connects WebSocket and starts audio capture)
    ///
    /// **Provider Routing:**
    /// Every REMOTE provider speaks through one strategy —
    /// `RustLiveStreamingStrategy`, over `hw_net::live` (issue #326). The six
    /// hand-rolled `*StreamingStrategy` files this replaced were a per-provider
    /// re-implementation of protocols the shared core already owned, and the
    /// divergences that came out of that are what the issue lists. The provider
    /// parameter now selects a credential and a `HwLiveProvider`, not a class:
    /// - "hyperwhisperCloud" (default) → license/device auth, plus the live tier
    /// - "deepgram" / "elevenLabs" / "openAI" / "xai" / "gemini" → the user's own API key
    ///
    /// The two on-device providers are NOT websocket protocols and keep their
    /// own clients: "parakeetLocal" → `LocalParakeetStreamingClient`,
    /// "nemotronLocal" → `LocalNemotronStreamingClient`.
    ///
    /// **Real-time Typing:**
    /// When `is_final` transcript updates arrive, they are typed directly into
    /// the focused application using AccessibilityHelper.typeTextAsync().
    ///
    /// **Parameters:**
    /// - `language`: The language code for transcription (e.g., "en", "auto")
    /// - `provider`: The streaming provider raw value (e.g., "hyperwhisperCloud", "deepgram", "elevenLabs", "xai")
    /// - `model`: The Deepgram model ID (e.g., "nova-3-general"), only used for Deepgram provider
    /// - `fastFormatting`: Whether to enable Deepgram's no_delay fast formatting
    func startStreamingTranscription(
        language streamingLanguageParam: String,
        provider: String = "hyperwhisperCloud",
        model: String? = nil,
        fastFormatting: Bool = true
    ) async {
        let normalizedLanguage = normalizedStreamingLanguage(streamingLanguageParam, provider: provider, model: model)
        // Resolve once for both service routing and health feedback. The raw
        // setting ids do not map mechanically to CloudProvider (`xai` is
        // `.grok`, and Gemini Live is `.geminiTranscribe`).
        let selectedStreamingProvider = StreamingTranscriptionProvider.fromStorageValue(provider)
            ?? .hyperwhisperCloud
        let streamingHealthProvider = selectedStreamingProvider.cloudHealthProvider
        let streamingCredentialGeneration = providerHealthManager?
            .captureTranscriptionCredentialGeneration()
        // Capture once for this concrete service callback. Reading the reusable
        // flow property inside a late callback could observe a newer session.
        let suppressTextDeliveryForSession = sessionStartedWithTextDeliverySuppressed

        AppLogger.audio.info("📡 Starting streaming transcription with language: \(normalizedLanguage, privacy: .public), provider: \(provider, privacy: .public)")
        SentryService.addBreadcrumb(
            message: "Streaming start requested",
            category: "audio.streaming",
            data: [
                "language": normalizedLanguage,
                "provider": provider,
                "model": model ?? "default",
                "attemptId": currentRecordingAttemptId ?? "none",
                "trigger": currentRecordingTriggerSource.rawValue
            ]
        )

        // RACE CONDITION FIX:
        // Clean up any existing streaming session before starting a new one.
        // This prevents orphaned WebSockets, audio taps, and receive loops when
        // the user rapidly toggles recording (e.g., pressing shortcut twice quickly).
        if let existingService = streamingService, isStreamingActive {
            AppLogger.audio.warning("⚠️ Cleaning up existing streaming session before starting new one")
            streamingMaxDurationTimer?.invalidate()
            streamingMaxDurationTimer = nil
            streamingStartTime = nil
            await existingService.cancel()
            streamingService = nil
        }

        // Reset streaming state
        isStreamingActive = true
        streamingAccumulatedText = ""
        streamingPreviewTextSnapshot = ""
        recordingLifecycle.audioLevel = 0
        recordingLifecycle.endSilentMicrophoneWatch()

        await classifyStreamingDeliveryMode(provider: provider)

        streamingModelLabel = nil
        guard let client = await makeStreamingClient(
            for: selectedStreamingProvider,
            model: model,
            normalizedLanguage: normalizedLanguage
        ) else { return }
        let service = client.service
        let apiKey = client.apiKey

        // Log provider selection for analytics
        SentryService.addBreadcrumb(
            message: "Streaming provider selected",
            category: "audio.streaming",
            data: [
                "provider": provider,
                "model": model ?? "default"
            ]
        )

        streamingService = service

        // Get authentication credentials
        // HyperWhisper Cloud uses license key or device ID
        // Direct providers use API key (already retrieved above)
        var licenseKey: String?
        var deviceId: String?

        if selectedStreamingProvider == .hyperwhisperCloud {
            guard let licenseManager = licenseManager else {
                AppLogger.audio.error("❌ Streaming failed: LicenseManager not available")
                await cancelRecordingWithError("Streaming transcription unavailable")
                return
            }

            let (identifier, isLicensed) = licenseManager.getTranscriptionIdentifier()

            // Fail fast: the streaming WebSocket authenticates an account /
            // licence key only — the guest `device_id` path is gone server-side
            // — so an unlicensed session is a guaranteed 401, surfaced by the
            // provider as a misleading "invalid API key" for a provider that has
            // no user-supplied API key (HYPERWHISPER-T2). Refuse locally instead.
            // Fail-closed only; the backend stays the sole authority.
            // See HyperWhisperCloudEntitlement.
            do {
                try HyperWhisperCloudEntitlement.requireLicense(
                    isLicensed: isLicensed,
                    provider: StreamingTranscriptionProvider.hyperwhisperCloud.displayName
                )
            } catch {
                // Not a Sentry error: this is an expected, user-recoverable
                // state, and `cancelRecordingWithError` only logs + shows the
                // inline toast (which carries a Settings button because the
                // message names an "account key").
                AppLogger.audio.warning("⚠️ Streaming refused: HyperWhisper Cloud selected without an account key")
                await cancelRecordingWithError(error.localizedDescription)
                return
            }

            licenseKey = isLicensed ? identifier : nil
            deviceId = isLicensed ? nil : identifier
        }

        // Get language for streaming (nil for auto-detect)
        let language: String? = (normalizedLanguage == "auto" || normalizedLanguage.isEmpty) ? nil : normalizedLanguage

        // Build vocabulary string from global vocabulary.
        // Remote strategies decide whether to consume it based on their
        // `supportsVocabulary` flag; the local Parakeet path ignores it
        // (vocab is applied to confirmed deltas at typing time instead).
        // Fetched on a background context — this runs on the recording-start
        // hot path and must not block the main thread on Core Data.
        let vocabulary = await PersistenceController.shared.fetchVocabularyEntriesInBackground()
        let vocabularyString: String? = Self.buildVocabularyString(from: vocabulary)
        if language == nil && !vocabulary.isEmpty && vocabularyString != nil {
            AppLogger.audio.info("📝 Vocabulary provided but auto-detect language selected - vocabulary boosting may be inactive for Deepgram")
            SentryService.addBreadcrumb(
                message: "Vocabulary skipped (auto-detect language)",
                category: "audio.streaming",
                data: [
                    "reason": "autoDetectLanguage",
                    "vocabCount": vocabulary.count
                ]
            )
        }

        // STREAMING CALLBACKS:
        // Set up handlers for transcript updates, session completion, and errors

        wireStreamingStatusCallbacks(on: service, provider: provider)
        wireStreamingTranscriptCallback(
            on: service,
            language: language,
            selectedStreamingProvider: selectedStreamingProvider,
            vocabulary: vocabulary,
            suppressTextDeliveryForSession: suppressTextDeliveryForSession
        )
        wireStreamingOutcomeCallbacks(
            on: service,
            provider: provider,
            streamingHealthProvider: streamingHealthProvider,
            streamingCredentialGeneration: streamingCredentialGeneration
        )

        // BUILD SESSION CONFIG:
        // Superset of all fields needed by any provider. Each strategy uses only its relevant fields.
        let config = StreamingSessionConfig(
            licenseKey: licenseKey,
            deviceId: deviceId,
            language: language,
            vocabulary: vocabularyString,
            apiKey: apiKey,
            model: model,
            fastFormatting: fastFormatting
        )

        // Start the streaming session
        await startStreamingSession(
            service,
            config: config,
            provider: provider,
            model: model,
            normalizedLanguage: normalizedLanguage
        )
    }

    /// Picks this session's delivery mode and opens the preview bubble for a
    /// preview-only target.
    private func classifyStreamingDeliveryMode(provider: String) async {
        // DELIVERY MODE CLASSIFICATION:
        // Decide up-front whether this session will type each chunk into the focused
        // app (reliable targets) or accumulate in a preview bubble and paste once at
        // the end (preview-only targets like terminals). Locked for the session — a
        // mid-session focus switch does not split text between two delivery paths.
        //
        // Use the bundle ID captured by the recording flow before the recording
        // panel was opened. A fresh frontmostApplication lookup here can race with
        // the panel's appearance and silently misclassify the target as nil/self,
        // which would route terminals into the live-insertion path and skip the
        // preview bubble.
        let targetBundleId = previousFrontmostBundleID
        let requiresPreview = await AccessibilityHelper.shared.requiresStreamingPreviewFallback(bundleId: targetBundleId)
        streamingTargetBundleId = targetBundleId
        streamingDeliveryMode = requiresPreview ? .previewOnly : .directInsert

        AppLogger.audio.info(
            "🎯 Streaming delivery mode=\(self.streamingDeliveryMode.rawValue, privacy: .public) target=\(targetBundleId ?? "unknown", privacy: .public) provider=\(provider, privacy: .public)"
        )
        SentryService.addBreadcrumb(
            message: "Streaming delivery mode selected",
            category: "audio.streaming",
            data: [
                "deliveryMode": streamingDeliveryMode.rawValue,
                "target": targetBundleId ?? "unknown",
                "provider": provider,
                "attemptId": currentRecordingAttemptId ?? "none"
            ]
        )

        if streamingDeliveryMode == .previewOnly {
            await MainActor.run {
                appState?.showStreamingPreview = true
                if let appState = appState {
                    StreamingPreviewWindowManager.shared.open(appState: appState)
                }
            }
        }
    }

    /// Builds the client for the selected provider and fetches its BYOK key.
    /// Returns nil after `cancelRecordingWithError` when the session must not
    /// start (missing key, model not installed, unsupported macOS).
    private func makeStreamingClient(
        for selectedStreamingProvider: StreamingTranscriptionProvider,
        model: String?,
        normalizedLanguage: String
    ) async -> (service: any StreamingClientProtocol, apiKey: String?)? {
        // PROVIDER ROUTING:
        // Create the appropriate client based on the selected provider.
        //
        // Every REMOTE arm now builds the SAME strategy —
        // `RustLiveStreamingStrategy`, over `hw_net::live` — inside
        // `StreamingTranscriptionClient`. The arms still differ, and that is the
        // point: each one fetches and validates its OWN credential from the
        // Keychain before a socket exists, with its own refusal message. The
        // wire protocol is what collapsed, not the credential checks.
        //
        // The two on-device arms have no websocket protocol at all and keep
        // their own dedicated clients.
        let service: any StreamingClientProtocol
        var apiKey: String?
        // The live tier the HyperWhisper Cloud strategy is built with, for the
        // History label below. Nil for every other provider.
        var cloudTierSent: String?

        switch selectedStreamingProvider {
        case .deepgram:
            // Deepgram direct streaming - requires user's Deepgram API key
            let deepgramKey = KeychainManager.shared.getAPIKey(for: .deepgram)
            guard !deepgramKey.isEmpty else {
                AppLogger.audio.error("❌ Streaming failed: Deepgram API key not configured")
                await cancelRecordingWithError("Deepgram API key not configured")
                return nil
            }
            apiKey = deepgramKey
            service = StreamingTranscriptionClient(
                strategy: RustLiveStreamingStrategy(provider: selectedStreamingProvider),
                streamingProvider: selectedStreamingProvider
            )

        case .elevenLabs:
            // ElevenLabs direct streaming - requires user's ElevenLabs API key
            let elevenLabsKey = KeychainManager.shared.getAPIKey(for: .elevenLabs)
            guard !elevenLabsKey.isEmpty else {
                AppLogger.audio.error("❌ Streaming failed: ElevenLabs API key not configured")
                await cancelRecordingWithError("ElevenLabs API key not configured")
                return nil
            }
            apiKey = elevenLabsKey
            service = StreamingTranscriptionClient(
                strategy: RustLiveStreamingStrategy(provider: selectedStreamingProvider),
                streamingProvider: selectedStreamingProvider
            )

        case .openAI:
            // OpenAI Realtime direct streaming - requires user's OpenAI API key
            let openAIKey = KeychainManager.shared.getAPIKey(for: .openAI)
            guard !openAIKey.isEmpty else {
                AppLogger.audio.error("❌ Streaming failed: OpenAI API key not configured")
                await cancelRecordingWithError("OpenAI API key not configured")
                return nil
            }
            apiKey = openAIKey
            service = StreamingTranscriptionClient(
                strategy: RustLiveStreamingStrategy(provider: selectedStreamingProvider),
                streamingProvider: selectedStreamingProvider
            )

        case .xai:
            // xAI direct streaming - requires user's Grok/xAI API key
            let xaiKey = KeychainManager.shared.getAPIKey(for: .grok)
            guard !xaiKey.isEmpty else {
                AppLogger.audio.error("❌ Streaming failed: xAI API key not configured")
                await cancelRecordingWithError("SpaceXAI API key not configured")
                return nil
            }
            apiKey = xaiKey
            service = StreamingTranscriptionClient(
                strategy: RustLiveStreamingStrategy(provider: selectedStreamingProvider),
                streamingProvider: selectedStreamingProvider
            )

        case .gemini:
            // Gemini 3.5 Transcribe Live direct streaming - requires the user's
            // own Google Gemini API key.
            let geminiKey = KeychainManager.shared.getAPIKey(for: .geminiTranscribe)
            guard !geminiKey.isEmpty else {
                AppLogger.audio.error("❌ Streaming failed: Gemini API key not configured")
                await cancelRecordingWithError("Gemini API key not configured")
                return nil
            }
            apiKey = geminiKey
            service = StreamingTranscriptionClient(
                strategy: RustLiveStreamingStrategy(provider: selectedStreamingProvider),
                streamingProvider: selectedStreamingProvider
            )

        case .parakeetLocal:
            // On-device Parakeet streaming. The model id in `model` is the
            // Parakeet version identifier from settings (v2/v3).
            if #available(macOS 13.0, *) {
                let versionId = model ?? ParakeetModelManager.Constants.v3ModelId
                let asrVersion: AsrModelVersion = versionId.lowercased().contains("v2") ? .v2 : .v3

                // Model must already be downloaded — the UI layer surfaces
                // the download flow. Bail with a clear error otherwise.
                let directory = AsrModels.defaultCacheDirectory(for: asrVersion)
                guard AsrModels.modelsExist(at: directory) else {
                    AppLogger.audio.error("❌ Streaming failed: Parakeet model not downloaded")
                    await cancelRecordingWithError("Parakeet model not downloaded. Open Settings → Models to install it.")
                    return nil
                }

                service = LocalParakeetStreamingClient(version: asrVersion)
            } else {
                AppLogger.audio.error("❌ Streaming failed: Parakeet requires macOS 13+")
                await cancelRecordingWithError("Parakeet streaming requires macOS 13 or later.")
                return nil
            }

        case .nemotronLocal:
            // On-device Nemotron 3.5 streaming. The model id (`nemotron-asr-3.5-latin` or
            // `nemotron-asr-3.5-multilingual`) picks the on-disk variant. The current
            // mode language flows in as the per-session prompt_id via setLanguage(_:).
            guard let nemotronService = await makeNemotronStreamingClient(
                model: model,
                normalizedLanguage: normalizedLanguage
            ) else { return nil }
            service = nemotronService

        default:
            // HyperWhisper Cloud (default) - uses license key or device ID.
            //
            // NOTE this arm is a `default:`, not `case .hyperwhisperCloud:`, so a
            // provider added to the enum and forgotten here does NOT fail the
            // build - it silently starts a billed Cloud session. Adding a case
            // above is the whole checklist; THIS switch will not remind you.
            //
            // Since issue #326 there are two backstops, and neither is here:
            // `RustLiveStreamingStrategy.coreProvider` switches exhaustively, so
            // a new remote provider fails to compile THERE — failing in the
            // mapping is what stops a BYOK key being carried into a Cloud
            // socket. And a provider with no `HwLiveProvider` at all (the two
            // on-device engines) maps to nil there, so reaching this arm with
            // one opens no socket rather than a billed Cloud one. Both live in
            // a different file, and neither turns this `default:` into a
            // checklist.
            //
            // The cloud tier is a path selector passed into the ONE cloud
            // strategy, deliberately not its own StreamingTranscriptionProvider
            // case: the credit and entitlement gate below keys off
            // `provider == "hyperwhisperCloud"` and must keep matching.
            //
            // BASE URL IS NOT OPTIONAL HERE. `NetworkConfig.hyperwhisperCloudURL`
            // points at staging under `#if DEBUG`; leaving it nil takes the
            // core's production default and bills a developer's key against
            // production. The core does the https→wss / http→ws substitution.
            let cloudTier = settingsManager?.streamingCloudTier
                ?? StreamingCloudTier.defaultCloudTier
            cloudTierSent = cloudTier
            service = StreamingTranscriptionClient(
                strategy: RustLiveStreamingStrategy(
                    provider: selectedStreamingProvider,
                    baseURL: NetworkConfig.hyperwhisperCloudURL,
                    cloudTier: cloudTier),
                streamingProvider: selectedStreamingProvider
            )
        }

        // The History label, from the values the client was just built with
        // (Nemotron: the variant the fallback actually loaded).
        let labelModel = selectedStreamingProvider == .nemotronLocal
            ? (pendingNemotronVariantPreferenceUpdate ?? model)
            : model
        streamingModelLabel = TranscriptionLabel.forStreaming(
            provider: selectedStreamingProvider,
            model: labelModel,
            cloudTier: cloudTierSent,
            localDisplayName: labelModel.flatMap { transcriptionPipeline?.localModelDisplayName(for: $0) }
        )

        return (service, apiKey)
    }

    /// The `.nemotronLocal` arm of `makeStreamingClient`, including the
    /// variant fallback. Returns nil after `cancelRecordingWithError`.
    private func makeNemotronStreamingClient(
        model: String?,
        normalizedLanguage: String
    ) async -> (any StreamingClientProtocol)? {
        if #available(macOS 14.0, *) {
            let requestedId = model ?? NemotronModelManager.Constants.multilingualModelId
            guard NemotronModelManager.variant(forModelId: requestedId) != nil else {
                AppLogger.audio.error("❌ Streaming failed: unknown Nemotron model id \(requestedId)")
                await cancelRecordingWithError("Unknown Nemotron model. Open Settings → Models to reconfigure.")
                return nil
            }

            // Variant fallback: if the requested variant isn't installed but
            // the OTHER variant is, transparently use it so the user isn't
            // hard-blocked by a stale AppStorage value. AppStorage is updated
            // only AFTER the session starts successfully (see below) so a
            // mid-startup failure doesn't silently rewrite the user's pinned
            // preference.
            let resolvedId: String
            var pendingVariantPreferenceUpdate: String? = nil
            if NemotronModelManager.isVariantInstalled(requestedId) {
                resolvedId = requestedId
            } else {
                let other = requestedId == NemotronModelManager.Constants.multilingualModelId
                    ? NemotronModelManager.Constants.latinModelId
                    : NemotronModelManager.Constants.multilingualModelId
                guard NemotronModelManager.isVariantInstalled(other) else {
                    AppLogger.audio.error("❌ Streaming failed: no Nemotron variant downloaded")
                    await cancelRecordingWithError("Nemotron model not downloaded. Open Settings → Models to install it.")
                    return nil
                }
                AppLogger.audio.warning("⚠️ Nemotron variant \(requestedId) not installed; falling back to \(other)")
                resolvedId = other
                pendingVariantPreferenceUpdate = other
            }
            guard let variant = NemotronModelManager.variant(forModelId: resolvedId) else {
                await cancelRecordingWithError("Unknown Nemotron variant after fallback.")
                return nil
            }

            // `normalizedLanguage` already carries the mode language (or "auto").
            // Re-snap the language against the RESOLVED variant's allow-list:
            // if we fell back from multilingual→latin and the user had "zh"
            // pinned, feeding "zh" to the Latin model would produce garbage,
            // so drop to auto-detect instead.
            var langHint: String? = (normalizedLanguage == "auto" || normalizedLanguage.isEmpty) ? nil : normalizedLanguage
            if let candidate = langHint,
               let supported = NemotronModelManager.supportedLanguages(forModelId: resolvedId),
               supported[candidate] == nil {
                AppLogger.audio.warning("⚠️ Nemotron language \(candidate) not supported by \(resolvedId); falling back to auto-detect")
                langHint = nil
            }

            self.pendingNemotronVariantPreferenceUpdate = pendingVariantPreferenceUpdate
            let provider = transcriptionPipeline?.nemotronProviderForStreaming
            return LocalNemotronStreamingClient(variant: variant, language: langHint, provider: provider)
        } else {
            AppLogger.audio.error("❌ Streaming failed: Nemotron requires macOS 14+")
            await cancelRecordingWithError("Nemotron streaming requires macOS 14 or later.")
            return nil
        }
    }

    /// Connection-state and audio-level callbacks.
    private func wireStreamingStatusCallbacks(on service: any StreamingClientProtocol, provider: String) {
        // ON CONNECTION STATE CHANGE:
        // Update AppState with real-time connection status for UI feedback
        service.onConnectionStateChange = { [weak self] state in
            Task { @MainActor in
                self?.appState?.streamingConnectionState = state
                if AppLogger.isErrorLoggingEnabled {
                    SentryService.addBreadcrumb(
                        message: "Streaming connection state changed",
                        category: "audio.streaming",
                        data: [
                            "state": state.mainActorUIState.rawValue,
                            "provider": provider,
                            "attemptId": self?.currentRecordingAttemptId ?? "none"
                        ]
                    )
                }
            }
        }

        // ON AUDIO LEVEL:
        // Streaming uses AVAudioEngine instead of SimpleRecorder, so feed its
        // metered levels into the same lifecycle metric the waveform already uses.
        service.onAudioLevel = { [weak self] level in
            self?.recordingLifecycle.audioLevel = level
        }

        // ON INPUT PEAK (#2411): block peaks in dBFS for the live
        // "mic hears nothing" warning, same rule as the batch recorder.
        service.onInputPeakDbfs = { [weak self] peakDbfs in
            self?.recordingLifecycle.observeInputPeak(dbfs: peakDbfs)
        }
    }

    /// The transcript callback: filler words, voice commands and vocabulary on
    /// each confirmed delta, then delivery by `streamingDeliveryMode`.
    private func wireStreamingTranscriptCallback(
        on service: any StreamingClientProtocol,
        language: String?,
        selectedStreamingProvider: StreamingTranscriptionProvider,
        vocabulary: [VocabularyEntrySnapshot],
        suppressTextDeliveryForSession: Bool
    ) {
        // ON TRANSCRIPT UPDATE:
        // Route final deltas by delivery mode:
        //   - directInsert: type each chunk into the focused app as it arrives
        //   - previewOnly:  append to accumulated text; the preview bubble shows
        //                   everything so far, and a single paste happens at stop
        //
        // CJK OPTIMIZATION:
        // Capture language for the callback so we can use paste for CJK languages
        // instead of slow character-by-character typing. See TextInputService.typeSegment().
        let streamingLanguage = language
        // FILLER-REMOVAL LANGUAGE HINT:
        // `streamingLanguage` is nil for Auto-detect — the app's default — and no
        // streaming provider (remote or local) surfaces a post-hoc detected
        // language the way the batch path's HyperWhisperCloudProvider does
        // (TranscriptionPipeline+Transcription.swift reads provider.detectedLanguage
        // after transcribe() returns; streaming has no equivalent signal for any
        // provider). Rather than silently never removing fillers for the default
        // configuration, fall back to the system locale as an English-confidence
        // proxy — mirroring the existing Locale.current fallback in
        // AppleSpeechAnalyzerProvider.resolveLocale(language:). Gated so a
        // non-English system locale never risks stripping real words; this hint
        // is used ONLY for filler removal, never for typing/CJK/vocabulary, which
        // continue to treat the language as genuinely unknown.
        let fillerRemovalLanguage = Self.fillerRemovalLanguageHint(streamingLanguage: streamingLanguage)
        let isLocalProvider = selectedStreamingProvider.isLocal
        // Exact-vocab substitutions on the local path. Cloud providers
        // already receive vocabulary hints server-side; re-applying
        // substitutions there would fight the server's own normalization.
        let localVocabulary = isLocalProvider ? vocabulary : []
        service.onTranscriptUpdate = { [weak self] text, isFinal in
            guard let self = self else { return }

            if isFinal {
                AppLogger.audio.info(
                    "🧩 Streaming final delta received: chars=\(text.count, privacy: .public) spaces=\(Self.whitespaceCount(text), privacy: .public)"
                )

                // FILLER WORDS → VOICE COMMANDS → VOCABULARY:
                // Mirrors the batch path's order (TranscriptionPipeline+Transcription.swift).
                // Filler removal must run first so it sees the raw delta, and is
                // gated on the same setting used by batch transcription. It's a
                // no-op for non-English languages (see removeFillerWords doc).
                // Phonetic matching and AI post-processing are deliberately
                // skipped here (too slow / stream-incompatible).
                //
                // isFirstConfirmedDelta: only the session's very first confirmed
                // delta should have a leading filler's next word force-capitalized
                // (that recapitalization assumes it's processing a sentence start).
                // Later deltas are mid-transcript continuations — check BEFORE this
                // delta is appended below.
                let isFirstConfirmedDelta = self.streamingAccumulatedText.isEmpty
                let processedText = Self.processConfirmedStreamingDelta(
                    text,
                    language: fillerRemovalLanguage,
                    removeFillerWords: self.settingsManager?.removeFillerWords ?? true,
                    vocabulary: localVocabulary,
                    isFirstConfirmedDelta: isFirstConfirmedDelta
                )

                // Accumulate for history + final paste
                if !self.streamingAccumulatedText.isEmpty && !processedText.isEmpty {
                    if !processedText.hasPrefix("\n") {
                        self.streamingAccumulatedText += " "
                    }
                }
                self.streamingAccumulatedText += processedText

                switch self.streamingDeliveryMode {
                case .directInsert:
                    // Clear volatile preview — this chunk just got committed into the app.
                    self.streamingPreviewTextSnapshot = ""
                    Task { @MainActor in
                        self.appState?.streamingText = ""
                    }

                    // Apply smart spacing - CJK languages don't use word-separating spaces
                    let textToType = SmartSpacing.appendTrailingSpace(
                        processedText,
                        modeLanguage: streamingLanguage ?? LanguageData.automaticCode
                    )
                    AppLogger.audio.info(
                        "⌨️ Streaming final delta after processing: chars=\(textToType.count, privacy: .public) spaces=\(Self.whitespaceCount(textToType), privacy: .public)"
                    )
                    let suppressTextDelivery = RecordingTextDeliveryPolicy.shouldSuppress(
                        sessionStartedSuppressed: suppressTextDeliveryForSession,
                        currentlySuppressed: TextDeliveryGate.isSuppressed,
                        trigger: self.currentRecordingTriggerSource
                    )
                    Task {
                        guard !suppressTextDelivery else {
                            AppLogger.audio.info("🚫 Streaming segment delivery suppressed for this recording session")
                            return
                        }
                        let success = await TextInputService.shared.typeSegment(textToType, language: streamingLanguage)
                        if success {
                            AppLogger.audio.debug("⌨️ Typed streaming segment: \(textToType.count, privacy: .public) chars")
                        } else {
                            AppLogger.audio.warning("⚠️ Failed to type streaming segment")
                        }
                    }

                case .previewOnly:
                    // No live typing — the full accumulated transcript stays visible
                    // in the preview bubble until we paste it at session end.
                    let snapshot = self.streamingAccumulatedText
                    self.streamingPreviewTextSnapshot = snapshot
                    Task { @MainActor in
                        self.appState?.streamingText = snapshot
                    }
                }
            } else {
                // Interim results drive the preview surface.
                // - directInsert: shown transiently in the notch until the next final chunk
                // - previewOnly: shown appended to accumulated text in the floating bubble
                switch self.streamingDeliveryMode {
                case .directInsert:
                    self.streamingPreviewTextSnapshot = text
                    Task { @MainActor in
                        self.appState?.streamingText = text
                    }
                case .previewOnly:
                    let base = self.streamingAccumulatedText
                    let joined = Self.composeStreamingPreviewText(committed: base, interim: text)
                    self.streamingPreviewTextSnapshot = joined
                    Task { @MainActor in
                        self.appState?.streamingText = joined
                    }
                }
                AppLogger.audio.debug("📝 Interim transcript received: chars=\(text.count, privacy: .public)")
            }
        }
    }

    /// Session-complete, provider-health and error callbacks.
    private func wireStreamingOutcomeCallbacks(
        on service: any StreamingClientProtocol,
        provider: String,
        streamingHealthProvider: CloudProvider?,
        streamingCredentialGeneration: [CloudProvider: UInt64]?
    ) {
        // ON SESSION COMPLETE:
        // Session ended normally, update credits and save transcript
        service.onSessionComplete = { [weak self] durationSeconds, creditsUsed in
            guard let self = self else { return }
            AppLogger.audio.info("✅ Streaming session complete: \(durationSeconds, privacy: .public)s, \(creditsUsed, privacy: .public) credits")

            // Credits are already deducted on server side
            // TODO: Update local credit display if needed
        }

        // HEALTH FEEDBACK:
        // The remote client fires this only for a 5xx WebSocket upgrade or a
        // 1011 Internal Error close. It fires independently of retry/teardown,
        // so reporting health cannot suppress the stream's normal recovery.
        service.onDefinitiveProviderFailure = { [weak self] error in
            guard let self,
                  let streamingHealthProvider,
                  let streamingCredentialGeneration else { return }
            self.providerHealthManager?.recordTranscriptionOutcome(
                for: streamingHealthProvider,
                credentialGeneration: streamingCredentialGeneration,
                error: error
            )
        }

        // Clear a previous outage only after the provider produces a transcript
        // or completes the session. A socket open/start acknowledgement is not
        // enough evidence because the first audio request can still fail.
        service.onProviderSuccess = { [weak self] in
            guard let self,
                  let streamingHealthProvider,
                  let streamingCredentialGeneration else { return }
            self.providerHealthManager?.recordTranscriptionOutcome(
                for: streamingHealthProvider,
                credentialGeneration: streamingCredentialGeneration,
                error: nil
            )
        }

        // ON ERROR:
        // Handle streaming errors - show alert and cleanup
        service.onError = { [weak self] error in
            guard let self = self else { return }
            AppLogger.audio.error("❌ Streaming error: \(error.localizedDescription, privacy: .public)")

            // AN ACCOUNT WITH NO CREDITS IS NOT A DEFECT.
            //
            // The client already captured this fault once, tagged `terminal`,
            // carrying the provider label and the server's own wording. A second
            // capture here says less about the same event and is the one that
            // reads as an outage — "Streaming WebSocket error" on a user whose
            // only problem is an empty balance. Everything the app cannot fix
            // itself still comes through untouched.
            //
            // This decides what is *reported*, never what is *shown*: the toast
            // below is unchanged.
            if StreamingErrorReportingPolicy.shouldCaptureInSentry(error), AppLogger.isErrorLoggingEnabled {
                let nsError = error as NSError
                SentryService.capture(
                    error: StreamingErrorReportingPolicy.sentrySafeError(error),
                    message: "Streaming WebSocket error",
                    extras: [
                        "attemptId": self.currentRecordingAttemptId ?? "none",
                        "error_domain": nsError.domain,
                        "error_code": nsError.code
                    ],
                    tags: [
                        "component": "StreamingTranscription",
                        "provider": provider,
                        "operation": "onError"
                    ]
                )
            }

            // Full cleanup to prevent zombie sessions:
            // Without this, isStreamingActive stays true, recordingState stays .recording,
            // and the next toggle tries stopSession() on a dead WebSocket → app hangs.
            self.streamingMaxDurationTimer?.invalidate()
            self.streamingMaxDurationTimer = nil
            self.streamingStartTime = nil
            self.isStreamingActive = false
            self.streamingService = nil
            self.streamingAccumulatedText = ""
            self.streamingPreviewTextSnapshot = ""
            self.streamingDeliveryMode = .directInsert
            self.streamingTargetBundleId = nil
            self.recordingLifecycle.audioLevel = 0
            self.recordingLifecycle.endSilentMicrophoneWatch()

            self.powerActivityManager.endPowerActivity()
            AccessibilityHelper.shared.endRecordingSession()

            Task { @MainActor in
                self.appState?.recordingState = .idle
                self.appState?.streamingConnectionState = .idle
                self.appState?.streamingText = ""
                self.appState?.showRecordingDialog = false
                self.appState?.showStreamingPreview = false
                self.appState?.isStreamingShortcutTriggered = false
                KeyboardShortcuts.disable(.cancelRecording)
                StreamingPreviewWindowManager.shared.close()
                self.appState?.showError(
                    StreamingErrorReportingPolicy.userMessage(for: error, context: "Streaming error: ")
                )
            }
        }
    }

    /// Starts the session, then the max-duration timer; unwinds on failure.
    private func startStreamingSession(
        _ service: any StreamingClientProtocol,
        config: StreamingSessionConfig,
        provider: String,
        model: String?,
        normalizedLanguage: String
    ) async {
        do {
            try await service.startSession(config: config)

            // Now that startup succeeded, commit any pending Nemotron variant
            // preference rewrite. Doing this after startSession means a failure
            // during warmup leaves the user's stored preference untouched.
            if let pendingVariant = pendingNemotronVariantPreferenceUpdate,
               let settings = settingsManager {
                await MainActor.run {
                    settings.streamingLocalNemotronVariant = pendingVariant
                }
            }
            pendingNemotronVariantPreferenceUpdate = nil

            AppLogger.audio.info("📡 Streaming session started successfully with provider: \(provider, privacy: .public)")
            SentryService.addBreadcrumb(
                message: "Streaming session started",
                category: "audio.streaming",
                data: [
                    "attemptId": currentRecordingAttemptId ?? "none",
                    "language": normalizedLanguage,
                    "provider": provider,
                    "model": model ?? "default"
                ]
            )

            // `startSession` returns only once the capture engine is running, so
            // the silent-mic clock starts at real capture, never while connecting.
            // A stop that landed during the awaits above already ended the watch;
            // only a session that is still live re-arms it.
            if isStreamingActive {
                recordingLifecycle.beginSilentMicrophoneWatch()
            }

            // Start max duration safety timer (user setting: 0 = no limit).
            streamingStartTime = Date()
            streamingMaxDurationTimer?.invalidate()
            streamingMaxDurationTimer = nil
            if let maxDuration = settingsManager?.maxRecordingDurationInterval {
                let limitMinutes = Int(maxDuration) / 60
                streamingMaxDurationTimer = Timer.scheduledTimer(withTimeInterval: maxDuration, repeats: false) { [weak self] _ in
                    Task { @MainActor in
                        guard let self = self, self.isStreamingActive, !self.isStopInProgress else { return }
                        self.isStopInProgress = true
                        defer { self.isStopInProgress = false }

                        let modeName = self.appState?.selectedModeName ?? "Unknown"
                        AppLogger.audio.warning("⏱️ Streaming max duration (\(limitMinutes) minutes) reached — auto-stopping")
                        self.appState?.showWarning(String(format: "streaming.maxDuration.reachedToast".localized, limitMinutes))
                        self.currentRecordingTriggerSource = .autoStop
                        await self.stopStreamingTranscription(mode: modeName)
                    }
                }
                AppLogger.audio.info("⏱️ Streaming max duration timer set (\(limitMinutes) minutes)")
            } else {
                AppLogger.audio.info("⏱️ Streaming max duration timer off (no limit set)")
            }

            // Update state to show streaming is active
            await MainActor.run {
                appState?.recordingState = .recording
            }
        } catch is CancellationError {
            // Rapid re-press during connect: the client already collapsed
            // connection state to .idle. Unwind local flow state without
            // surfacing an error toast — this matches the PR's test plan
            // ("rapid double-press while connecting: UI settles to idle,
            // no error state flash").
            AppLogger.audio.info("📡 Streaming session start cancelled (user re-press)")
            isStreamingActive = false
            streamingService = nil
            streamingMaxDurationTimer?.invalidate()
            streamingMaxDurationTimer = nil
            streamingStartTime = nil
            streamingPreviewTextSnapshot = ""
            streamingDeliveryMode = .directInsert
            streamingTargetBundleId = nil
            recordingLifecycle.audioLevel = 0
            recordingLifecycle.endSilentMicrophoneWatch()
            pendingNemotronVariantPreferenceUpdate = nil
            await MainActor.run {
                appState?.recordingState = .idle
                appState?.showStreamingPreview = false
                appState?.streamingText = ""
                appState?.isStreamingShortcutTriggered = false
                KeyboardShortcuts.disable(.cancelRecording)
                StreamingPreviewWindowManager.shared.close()
            }
        } catch {
            AppLogger.audio.error("❌ Failed to start streaming session: \(error.localizedDescription, privacy: .public)")

            // A START THAT NEVER HAPPENED REPORTED NOTHING.
            //
            // `onError` above captures a session that broke, and the client
            // captures the faults it can classify, but a `startSession()` that
            // threw left one os.log line and no event at all: the user presses
            // the shortcut, reads "Failed to start streaming", and the only
            // record is on their machine. That is every refused upgrade and
            // every 10-second `connectionTimeout` on the streaming path.
            //
            // Same policy filter as `onError`, so an exhausted balance still
            // does not raise an outage-shaped issue, and the same shape of
            // payload. The streaming client's scope extras ride along and say
            // which stage the start got to.
            if StreamingErrorReportingPolicy.shouldCaptureInSentry(error), AppLogger.isErrorLoggingEnabled {
                let nsError = error as NSError
                SentryService.capture(
                    error: StreamingErrorReportingPolicy.sentrySafeError(error),
                    message: "Streaming session failed to start",
                    extras: [
                        "attemptId": currentRecordingAttemptId ?? "none",
                        "error_domain": nsError.domain,
                        "error_code": nsError.code
                    ],
                    tags: [
                        "component": "StreamingTranscription",
                        "provider": provider,
                        "operation": "startSession",
                        "errorCode": "\(nsError.code)"
                    ],
                    // The user is waiting on a toast. `getRecentLogs` shells out
                    // to `log show` and blocks the main thread until it returns
                    // (HYPERWHISPER-F7), and this catch is on the main actor.
                    // The fields above are what this report needs.
                    includeRecentLogs: false
                )
            }

            isStreamingActive = false
            streamingService = nil
            streamingPreviewTextSnapshot = ""
            streamingDeliveryMode = .directInsert
            streamingTargetBundleId = nil
            recordingLifecycle.audioLevel = 0
            recordingLifecycle.endSilentMicrophoneWatch()
            pendingNemotronVariantPreferenceUpdate = nil
            await MainActor.run {
                appState?.showStreamingPreview = false
                StreamingPreviewWindowManager.shared.close()
            }
            await cancelRecordingWithError(
                StreamingErrorReportingPolicy.userMessage(for: error, context: "Failed to start streaming: ")
            )
        }
    }

    /// Stop streaming transcription and save results.
    ///
    /// **STREAMING STOP FLOW:**
    /// 1. Stop the streaming service (closes WebSocket, stops audio capture)
    /// 2. For previewOnly delivery mode, paste the accumulated text into the target
    /// 3. Create transcript in history with accumulated text
    /// 4. Clean up streaming state
    /// 5. Update UI state
    func stopStreamingTranscription(mode: String) async {
        AppLogger.audio.info("🛑 Stopping streaming transcription")
        let reportedModeId = activeSessionModeId.isEmpty ? "none" : activeSessionModeId
        SentryService.addBreadcrumb(
            message: "Streaming stop requested",
            category: "audio.streaming",
            data: [
                // PRIVACY (issue #795): the Mode's NAME is user-typed free text and
                // is never reported. The Mode's UUID is generated by the app, so it
                // is reported in its place.
                //
                // Do NOT rewrite this as "the transcription-failure event carries
                // `modePreset`". It does not, on this path: the streaming stop flow
                // never calls `TranscriptionPipeline.transcribeWithDetails` (its five
                // callers are `+StopRecording`, `+ErrorHandling`,
                // `FileTranscriptionFlow`, `TranscriptActionHandler` and
                // `TranscriptionRetryController`), so a streaming session produces no
                // transcription-failure event, no `modePreset` extra and no
                // `slow_transcription_completed` breadcrumb. `modeId` is therefore the
                // ONLY mode identity streaming diagnostics have; reading the preset
                // here would mean a new Core Data fetch this path does not otherwise
                // make.
                "modeId": reportedModeId,
                "attemptId": currentRecordingAttemptId ?? "none"
            ]
        )

        guard let service = streamingService, isStreamingActive else {
            AppLogger.audio.warning("⚠️ stopStreamingTranscription called but no active streaming session")
            if streamingService != nil || isStreamingActive {
                await resetStreamingSessionState(cancelService: true, resetRecordingUI: true)
                powerActivityManager.endPowerActivity()
                AccessibilityHelper.shared.endRecordingSession()
            }
            return
        }

        // Taken before the first await: a new session could replace it.
        let modelLabel = streamingModelLabel

        // Stop the streaming session
        await service.stopSession()
        await Task.yield()
        SentryService.addBreadcrumb(
            message: "Streaming session stopped",
            category: "audio.streaming",
            data: ["attemptId": currentRecordingAttemptId ?? "none"]
        )

        let commitText = bestStreamingCommitText(for: streamingDeliveryMode)

        // PREVIEW-ONLY COMMIT:
        // Targets that can't take live HID typing (terminals) accumulated into the
        // preview bubble instead. Now that the session is over, paste the full
        // transcript into the target in a single shot.
        let deliveryMode = streamingDeliveryMode
        let sessionTarget = streamingTargetBundleId
        let suppressTextDelivery = RecordingTextDeliveryPolicy.shouldSuppress(
            sessionStartedSuppressed: sessionStartedWithTextDeliverySuppressed,
            currentlySuppressed: TextDeliveryGate.isSuppressed,
            trigger: currentRecordingTriggerSource
        )
        if deliveryMode == .previewOnly, !commitText.isEmpty, !suppressTextDelivery {
            let pasteSucceeded = await TextInputService.shared.pasteTextForStreaming(
                commitText,
                targetPID: previousFrontmostPID
            )
            AppLogger.audio.info(
                "🎯 Streaming preview commit: pasted=\(pasteSucceeded, privacy: .public) chars=\(commitText.count, privacy: .public) target=\(sessionTarget ?? "unknown", privacy: .public)"
            )
            if !pasteSucceeded {
                SentryService.addBreadcrumb(
                    message: "Streaming preview paste failed",
                    category: "audio.streaming",
                    data: [
                        "target": sessionTarget ?? "unknown",
                        "chars": commitText.count,
                        "attemptId": currentRecordingAttemptId ?? "none"
                    ]
                )
            }
        } else if deliveryMode == .previewOnly, !commitText.isEmpty {
            AppLogger.audio.info("🚫 Streaming preview commit suppressed for this recording session")
        }

        // Save accumulated transcript to history on the serial background
        // writer (same ID-based pattern as the batch stop path) so a large
        // history can't stall the main thread here.
        if !commitText.isEmpty {
            let processingTranscriptID = await PersistenceController.shared.createProcessingTranscriptInBackground(
                duration: 0, // Duration is tracked on server side
                mode: mode,
                audioFilePath: nil, // No audio file for streaming
                trimmedAudioPath: nil
            )

            if let processingTranscriptID {
                // Update transcript with streamed text
                // Use the strategy's provider label for history entries (e.g., "Deepgram (Streaming)")
                let providerLabel = service.transcriptionProviderLabel
                await PersistenceController.shared.updateTranscriptWithTranscriptionInBackground(
                    transcriptID: processingTranscriptID,
                    transcribedText: commitText,
                    postProcessedText: nil, // No post-processing for streaming yet
                    transcriptionProvider: providerLabel,
                    postProcessingProvider: nil,
                    // The streaming model the session started with; the mode's
                    // model did not run. No label (catalog miss) stamps nothing.
                    modeLabel: modelLabel,
                    stampsModeLabel: modelLabel != nil
                )
                AppLogger.audio.info("💾 Saved streaming transcript: \(commitText.count, privacy: .public) chars")
            } else {
                AppLogger.audio.warning("⚠️ Failed to create streaming transcript row — history entry skipped")
            }

            // Update lastTranscription for UI
            await MainActor.run {
                appState?.lastTranscription = commitText
            }
        }

        // Cleanup streaming state
        recordingMaxDurationTimer?.invalidate()
        recordingMaxDurationTimer = nil
        streamingMaxDurationTimer?.invalidate()
        streamingMaxDurationTimer = nil
        streamingStartTime = nil
        isStreamingActive = false
        streamingService = nil
        streamingAccumulatedText = ""
        streamingPreviewTextSnapshot = ""
        streamingDeliveryMode = .directInsert
        streamingTargetBundleId = nil
        sessionStartedWithTextDeliverySuppressed = false
        recordingLifecycle.audioLevel = 0
        recordingLifecycle.endSilentMicrophoneWatch()

        // Update UI state
        await MainActor.run {
            appState?.recordingState = .idle
            appState?.streamingConnectionState = .idle
            appState?.streamingText = ""
            appState?.showRecordingDialog = false
            appState?.showStreamingPreview = false
            appState?.isStreamingShortcutTriggered = false  // Reset streaming shortcut flag
            KeyboardShortcuts.disable(.cancelRecording)
            StreamingPreviewWindowManager.shared.close()
        }

        powerActivityManager.endPowerActivity()
        AccessibilityHelper.shared.endRecordingSession()

        AppLogger.audio.info(
            "✅ Streaming transcription stopped and saved. deliveryMode=\(deliveryMode.rawValue, privacy: .public) target=\(sessionTarget ?? "unknown", privacy: .public)"
        )
    }

    /// Case-insensitive, word-boundary-anchored exact-match vocabulary
    /// substitution. Used on the local Parakeet streaming path so that
    /// confirmed deltas benefit from the user's vocabulary before typing.
    ///
    /// Delegates to `VocabularyProcessor.applyHardenedReplacement` — the same
    /// hardened matcher the batch path uses — so streaming no longer mangles
    /// substrings (e.g. "Kat"→"Katherine" no longer rewrites "category"). This
    /// trades the previous `.diacriticInsensitive` matching for word-boundary
    /// safety, deliberately matching the batch matcher's behavior.
    fileprivate nonisolated static func applyStreamingVocabulary(_ text: String, vocabulary: [VocabularyEntrySnapshot]) -> String {
        var updated = text
        for entry in vocabulary {
            guard let replacement = entry.replacement?.trimmingCharacters(in: .whitespacesAndNewlines),
                  !replacement.isEmpty else {
                continue
            }
            updated = VocabularyProcessor.applyHardenedReplacement(to: updated, word: entry.word, replacement: replacement)
        }
        return updated
    }

    /// Confirmed-delta transform for streaming transcription: filler-word
    /// removal → voice-command processing → vocabulary substitution, mirroring
    /// the batch path's order (`TranscriptionPipeline+Transcription.swift`).
    ///
    /// Extracted as a pure static function so it's directly testable without
    /// standing up `RecordingTranscriptionFlow`/`AppState`/`SettingsManager`.
    /// Only ever call this on confirmed/final deltas — applying filler removal
    /// to interim/partial text would cause words to visibly pop in and out as
    /// the partial hypothesis changes.
    ///
    /// - Parameter isFirstConfirmedDelta: Whether this is the session's first
    ///   confirmed delta. `TranscriptionTextProcessing.removeFillerWords`
    ///   recapitalizes the word after a leading filler on the assumption that
    ///   it is processing the START of a whole transcript — true for the batch
    ///   path, and for a session's first delta, but WRONG for a later delta
    ///   (e.g. "um, this works" following an earlier confirmed "I think" is
    ///   mid-transcript, not a new sentence). Defaults to `true` so existing
    ///   call sites/tests that don't pass it keep today's sentence-opener
    ///   behavior.
    nonisolated static func processConfirmedStreamingDelta(
        _ text: String,
        language: String?,
        removeFillerWords: Bool,
        vocabulary: [VocabularyEntrySnapshot],
        isFirstConfirmedDelta: Bool = true
    ) -> String {
        var withoutFillers = removeFillerWords
            ? TranscriptionTextProcessing.removeFillerWords(text, language: language)
            : text

        if removeFillerWords && !isFirstConfirmedDelta {
            withoutFillers = revertMidTranscriptRecapitalization(original: text, afterFillerRemoval: withoutFillers)
        }

        var processedText = TranscriptionTextProcessing.processVoiceCommands(withoutFillers)

        if !vocabulary.isEmpty {
            processedText = applyStreamingVocabulary(processedText, vocabulary: vocabulary)
        }

        return processedText
    }

    /// Undoes the sentence-opener recapitalization `removeFillerWords` applies
    /// when it isn't warranted (a non-first streaming delta). Only reverses it
    /// when the raw delta itself opened lowercase — if the delta already opened
    /// uppercase, leave it as-is, since that's not something filler removal did.
    fileprivate nonisolated static func revertMidTranscriptRecapitalization(
        original: String,
        afterFillerRemoval: String
    ) -> String {
        guard let originalFirst = original.first, originalFirst.isLowercase,
              let resultFirst = afterFillerRemoval.first, resultFirst.isUppercase
        else {
            return afterFillerRemoval
        }
        return resultFirst.lowercased() + afterFillerRemoval.dropFirst()
    }

    /// Best-effort language hint for streaming filler-word removal only.
    /// Auto-detect sessions pass `language: nil` everywhere else in the
    /// streaming flow (typing/CJK handling, vocabulary) — those continue to
    /// treat the language as genuinely unknown. But no streaming provider
    /// (remote or local) surfaces a post-hoc detected language the way the
    /// batch path's `HyperWhisperCloudProvider.detectedLanguage` does, so
    /// `removeFillerWords` would otherwise silently never fire for the app's
    /// default (Auto-detect) configuration. Mirrors the existing
    /// `Locale.current` fallback in `AppleSpeechAnalyzerProvider.resolveLocale`:
    /// only activates when the system locale is confidently English, so a
    /// non-English auto-detect session is never at risk of losing real words.
    fileprivate nonisolated static func fillerRemovalLanguageHint(streamingLanguage: String?) -> String? {
        if let streamingLanguage {
            return streamingLanguage
        }
        guard Locale.current.language.languageCode?.identifier.lowercased() == "en" else {
            return nil
        }
        return "en"
    }

    fileprivate func bestStreamingCommitText(for deliveryMode: StreamingDeliveryMode) -> String {
        let committed = streamingAccumulatedText.trimmingCharacters(in: .whitespacesAndNewlines)
        guard deliveryMode == .previewOnly else {
            return committed
        }

        let preview = streamingPreviewTextSnapshot.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !preview.isEmpty else { return committed }
        guard !committed.isEmpty else {
            AppLogger.audio.info("🎯 Streaming commit using preview-only interim snapshot: committedChars=0 previewChars=\(preview.count, privacy: .public)")
            return preview
        }

        let normalizedCommitted = Self.normalizedStreamingComparisonText(committed)
        let normalizedPreview = Self.normalizedStreamingComparisonText(preview)
        if normalizedPreview.hasPrefix(normalizedCommitted), preview.count > committed.count {
            AppLogger.audio.info(
                "🎯 Streaming commit using preview snapshot tail: committedChars=\(committed.count, privacy: .public) previewChars=\(preview.count, privacy: .public)"
            )
            return preview
        }

        return committed
    }

    fileprivate static func composeStreamingPreviewText(committed: String, interim: String) -> String {
        let trimmedCommitted = committed.trimmingCharacters(in: .whitespacesAndNewlines)
        let trimmedInterim = interim.trimmingCharacters(in: .whitespacesAndNewlines)

        guard !trimmedInterim.isEmpty else { return trimmedCommitted }
        guard !trimmedCommitted.isEmpty else { return trimmedInterim }

        let normalizedCommitted = normalizedStreamingComparisonText(trimmedCommitted)
        let normalizedInterim = normalizedStreamingComparisonText(trimmedInterim)
        if normalizedInterim.hasPrefix(normalizedCommitted) {
            return trimmedInterim
        }

        return trimmedCommitted + " " + trimmedInterim
    }

    fileprivate static func normalizedStreamingComparisonText(_ text: String) -> String {
        text
            .trimmingCharacters(in: .whitespacesAndNewlines)
            .components(separatedBy: .whitespacesAndNewlines)
            .filter { !$0.isEmpty }
            .joined(separator: " ")
            .lowercased()
    }

    fileprivate static func whitespaceCount(_ text: String) -> Int {
        text.reduce(into: 0) { count, character in
            if character.isWhitespace {
                count += 1
            }
        }
    }

    /// Build a comma-separated vocabulary string from vocabulary entries.
    /// Consumed by every streaming strategy that reports `supportsVocabulary`
    /// (Deepgram `keyterm`, xAI `keyterm`, HyperWhisper Cloud `initial_prompt`).
    ///
    /// Applies the SAME two rules as the batch path's
    /// `RustCoreMapping.boostVocabularyTerms`:
    ///
    /// - **replacement pairs are excluded.** An entry with a replacement is a
    ///   find-and-replace correction (`Klawd` → `Claude`), not a recognition
    ///   hint. Sending its `word` boosts the ASR toward the exact misspelling
    ///   the user configured a fix for, and burns one of the provider's term
    ///   slots doing it.
    /// - **each term is sanitized, de-duplicated case-insensitively and capped**
    ///   by the shared core's `normalizeVocabularyTerms`, so an imported backup
    ///   cannot push angle brackets or whitespace runs into a provider request.
    ///
    /// The replacement-pair filter, the 100-term cap (Deepgram's limit) and the
    /// `","` join are this site's own; only the normalize rule is shared.
    ///
    /// `nonisolated static` and internal, not `private func`, for the same
    /// reason as `processConfirmedStreamingDelta` above and Windows'
    /// `StreamingTranscriptionSessionFactory.BuildVocabulary`: it is a pure
    /// function of its input, and `VocabularyEgressNormalizationTests` drives
    /// this exact method rather than re-deriving the rule from the FFI.
    ///
    /// - Parameter vocabulary: Array of vocabulary entry snapshots
    /// - Returns: Comma-separated string of vocabulary terms, or nil if empty
    nonisolated static func buildVocabularyString(from vocabulary: [VocabularyEntrySnapshot]) -> String? {
        let words = vocabulary
            .filter { $0.replacement?.isEmpty != false }
            .map(\.word)
        let terms = normalizeVocabularyTerms(words: words, limit: 100)
        return terms.isEmpty ? nil : terms.joined(separator: ",")
    }

}
