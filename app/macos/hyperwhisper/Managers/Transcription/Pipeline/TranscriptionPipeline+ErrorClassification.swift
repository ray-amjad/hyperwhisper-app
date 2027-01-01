//
//  TranscriptionPipeline+ErrorClassification.swift
//  hyperwhisper
//
//  Error classification for diagnostics and retry hints.
//

import Foundation

extension TranscriptionPipeline {

    /// Error classification used for Sentry extras and retry decisions.
    struct TranscriptionErrorClassification {
        let category: String
        let kind: String
        let retryable: Bool
        let httpStatus: Int?
    }

    func classifyTranscriptionError(_ error: Error) -> TranscriptionErrorClassification {
        if let transcriptionError = error as? TranscriptionError {
            return classify(transcriptionError)
        }
        if let cloudError = error as? HyperWhisperCloudError {
            return classify(cloudError)
        }
        if let urlError = error as? URLError {
            // Reuses the same canonical `transientURLErrorCodes` set as
            // `shouldCaptureTranscriptionErrorInSentry` below (and
            // `LicenseNetworkService.isNetworkFailure`) instead of maintaining a
            // second, narrower connectivity-code list here — both call sites are
            // answering the same underlying question ("is this a transient
            // connectivity problem, not a code defect"), just for different
            // consumers (retry-hint vs Sentry-capture vs offline-diagnostic).
            // Previously this list only had 6 of the canonical set's 8 codes
            // (missing `.dataNotAllowed` / `.internationalRoamingOff`), which was
            // an unintentional divergence, not a deliberate policy difference —
            // unified here. HYPERWHISPER-F4 (review round 2).
            let kind = "url_\(String(describing: urlError.code))"
            return TranscriptionErrorClassification(
                category: "network",
                kind: kind,
                retryable: Self.transientURLErrorCodes.contains(urlError.code),
                httpStatus: nil
            )
        }

        let nsError = error as NSError
        if nsError.domain == NSURLErrorDomain {
            let kind = "url_\(nsError.code)"
            return TranscriptionErrorClassification(
                category: "network",
                kind: kind,
                retryable: true,
                httpStatus: nil
            )
        }

        return TranscriptionErrorClassification(
            category: "unknown",
            kind: "unknown",
            retryable: false,
            httpStatus: nil
        )
    }

    func classify(_ error: TranscriptionError) -> TranscriptionErrorClassification {
        let retryable = error.isRetryable
        switch error {
        case .providerNotAvailable:
            return TranscriptionErrorClassification(category: "provider", kind: "provider_not_available", retryable: retryable, httpStatus: nil)
        case .modelNotDownloaded:
            return TranscriptionErrorClassification(category: "model", kind: "model_not_downloaded", retryable: retryable, httpStatus: nil)
        case .modelProtected:
            return TranscriptionErrorClassification(category: "model", kind: "model_protected", retryable: retryable, httpStatus: nil)
        case .audioFileNotFound:
            return TranscriptionErrorClassification(category: "audio", kind: "audio_file_not_found", retryable: retryable, httpStatus: nil)
        case .transientNetwork:
            return TranscriptionErrorClassification(category: "network", kind: "transient_network", retryable: retryable, httpStatus: nil)
        case .invalidResponse:
            return TranscriptionErrorClassification(category: "network", kind: "invalid_response", retryable: retryable, httpStatus: nil)
        case .apiKeyMissing:
            return TranscriptionErrorClassification(category: "auth", kind: "api_key_missing", retryable: retryable, httpStatus: nil)
        case .maxRetriesExceeded:
            return TranscriptionErrorClassification(category: "retry", kind: "max_retries_exceeded", retryable: retryable, httpStatus: nil)
        case .unauthorized(_, let statusCode):
            // The status is what separates a 401 (credential missing or expired)
            // from a 403 (credential known, request refused) inside the single
            // HYPERWHISPER-T2 group. It stays out of `kind`, so the fingerprint
            // below is unchanged and the issue does not split in two.
            return TranscriptionErrorClassification(category: "auth", kind: "unauthorized", retryable: retryable, httpStatus: statusCode)
        case .invalidRequest:
            return TranscriptionErrorClassification(category: "request", kind: "invalid_request", retryable: retryable, httpStatus: nil)
        case .streamingInterrupted:
            return TranscriptionErrorClassification(category: "streaming", kind: "streaming_interrupted", retryable: retryable, httpStatus: nil)
        case .busy:
            return TranscriptionErrorClassification(category: "busy", kind: "busy", retryable: retryable, httpStatus: nil)
        case .invalidAudioFormat:
            return TranscriptionErrorClassification(category: "audio", kind: "invalid_audio_format", retryable: retryable, httpStatus: nil)
        case .audioConversionFailed:
            return TranscriptionErrorClassification(category: "audio", kind: "audio_conversion_failed", retryable: retryable, httpStatus: nil)
        case .audioFileTooLarge, .audioTooLong:
            return TranscriptionErrorClassification(category: "audio", kind: "audio_file_too_large", retryable: retryable, httpStatus: nil)
        case .serverError(let statusCode, _):
            return TranscriptionErrorClassification(category: "server", kind: "server_error", retryable: retryable, httpStatus: statusCode)
        case .rateLimited:
            return TranscriptionErrorClassification(category: "rate_limit", kind: "rate_limited", retryable: retryable, httpStatus: nil)
        case .insufficientCredits:
            return TranscriptionErrorClassification(category: "billing", kind: "insufficient_credits", retryable: retryable, httpStatus: nil)
        case .quotaExceeded:
            return TranscriptionErrorClassification(category: "billing", kind: "quota_exceeded", retryable: retryable, httpStatus: nil)
        case .timeout:
            return TranscriptionErrorClassification(category: "timeout", kind: "timeout", retryable: retryable, httpStatus: nil)
        case .noSpeechDetected:
            return TranscriptionErrorClassification(category: "audio", kind: "no_speech_detected", retryable: retryable, httpStatus: nil)
        case .localRuntimeUnavailable:
            return TranscriptionErrorClassification(category: "local_runtime", kind: "local_runtime_unavailable", retryable: retryable, httpStatus: nil)
        case .cloudAccountRequired:
            // Deliberately its own category rather than reusing "auth": this is a
            // client-side entitlement refusal that never reached the server, so it
            // must not share a Sentry fingerprint with the real `unauthorized`
            // 401s (HYPERWHISPER-T2).
            return TranscriptionErrorClassification(category: "license", kind: "cloud_account_required", retryable: retryable, httpStatus: nil)
        case .localSpeechModelEvicted:
            // Its own category/kind, which is the entire point of the case
            // existing. The fingerprint is [category, kind, stage], so reusing
            // "provider"/"provider_not_available" would drop this straight back
            // into the HYPERWHISPER-SQ group it was added to distinguish.
            return TranscriptionErrorClassification(category: "memory", kind: "local_speech_model_evicted", retryable: retryable, httpStatus: nil)
        case .audioTooShort:
            return TranscriptionErrorClassification(category: "audio", kind: "audio_too_short", retryable: retryable, httpStatus: nil)
        }
    }

    func classify(_ error: HyperWhisperCloudError) -> TranscriptionErrorClassification {
        switch error {
        case .insufficientCredits:
            return TranscriptionErrorClassification(category: "billing", kind: "insufficient_credits", retryable: false, httpStatus: nil)
        case .transientNetwork:
            return TranscriptionErrorClassification(category: "network", kind: "transient_network", retryable: true, httpStatus: nil)
        case .invalidResponse:
            return TranscriptionErrorClassification(category: "network", kind: "invalid_response", retryable: true, httpStatus: nil)
        case .serverError:
            return TranscriptionErrorClassification(category: "server", kind: "server_error", retryable: true, httpStatus: nil)
        }
    }

    /// Connectivity-error codes treated as transient (not code defects). This IS
    /// the canonical set for that question across the codebase — every other
    /// call site reuses it instead of keeping an independent copy:
    /// - `classifyTranscriptionError` above (bare `URLError` branch — the
    ///   "retryable" hint), and `shouldCaptureTranscriptionErrorInSentry` below
    ///   (the Sentry-capture suppression), both in this file.
    /// - `LicenseNetworkService.isNetworkFailure` (the offline-fallback
    ///   diagnostic signal) — see that call site.
    /// Not `private` so those call sites can reference it. HYPERWHISPER-F4
    /// (review round 2: `classifyTranscriptionError` previously kept its own
    /// narrower, unintentionally-diverged 6-code list here instead of reusing
    /// this set — unified).
    static let transientURLErrorCodes: Set<URLError.Code> = [
        .notConnectedToInternet, .networkConnectionLost, .timedOut,
        .dnsLookupFailed, .cannotFindHost, .cannotConnectToHost,
        .dataNotAllowed, .internationalRoamingOff
    ]

    func shouldCaptureTranscriptionErrorInSentry(
        _ error: Error, parakeetFailure: ParakeetProvider.FailureDiagnostics? = nil
    ) -> Bool {
        if let urlError = error as? URLError,
           Self.transientURLErrorCodes.contains(urlError.code) {
            return false
        }

        let nsError = error as NSError
        if nsError.domain == NSURLErrorDomain,
           Self.transientURLErrorCodes.contains(URLError.Code(rawValue: nsError.code)) {
            return false
        }

        if let cloudError = error as? HyperWhisperCloudError {
            switch cloudError {
            case .insufficientCredits, .transientNetwork:
                return false
            case .invalidResponse, .serverError:
                return true
            }
        }

        // A retry whose mode the user deleted mid-run (#1620): a user action,
        // not a defect.
        if error is TranscriptionRetryError {
            return false
        }

        guard let transcriptionError = error as? TranscriptionError else {
            return true
        }

        switch transcriptionError {
        case .cloudAccountRequired:
            // Expected, user-recoverable state, not a code defect: HyperWhisper
            // Cloud was selected without an account key, and the client refused
            // the request up front. The user gets an actionable inline error.
            // NOTE: `.unauthorized` deliberately stays reported below — a 401 on
            // a request we believed *was* licensed is a genuine signal (e.g. a
            // stale server-side licence cache), and is the original
            // HYPERWHISPER-T2 fingerprint we still want to watch.
            return false
        case .transientNetwork, .timeout, .rateLimited,
             .noSpeechDetected, .audioTooShort, .insufficientCredits, .quotaExceeded,
             .localRuntimeUnavailable, .modelNotDownloaded:
            // User-recoverable state, not a code defect: the selected local model
            // simply isn't on disk. The app already surfaces a user-facing error
            // ("download a model first"), so capturing it inflates a non-actionable
            // Sentry issue. Mirrors .localRuntimeUnavailable (local LLM not downloaded).
            return false
        case .serverError(let statusCode, _):
            return !(500...599).contains(statusCode)
        case .providerNotAvailable(let provider, let reason):
            if transcriptionError.isSpeechAssetFailure { return false }
            // Parakeet or Nemotron on an Intel Mac (#3140): nothing to fix.
            if AppleSiliconSpeechEngine.isUnsupported(transcriptionError) {
                return false
            }
            // Keep the runtime's detailed report. Only emit the pipeline
            // event for a mapped load failure when it carries attempt tags.
            if provider == "Parakeet", parakeetFailure == nil,
               Self.isParakeetFailureReportedAtSource(reason) {
                return false
            }
            // Qwen3 ASR does the same: its runtime sends each compute-unit
            // attempt's CoreML domain and code before the provider throws this.
            if Qwen3AsrRuntimeLoad.isReportedAtSource(transcriptionError) {
                return false
            }
            // So does Cohere Transcribe (`CohereTranscribeRuntimeLoad`).
            if CohereTranscribeRuntimeLoad.isReportedAtSource(transcriptionError) {
                return false
            }
            return !Self.isTransientProviderAvailabilityReason(reason)
        case .invalidResponse, .modelProtected, .audioFileNotFound,
             .apiKeyMissing, .maxRetriesExceeded, .unauthorized, .invalidRequest,
             .streamingInterrupted, .busy, .invalidAudioFormat, .audioConversionFailed,
             .audioFileTooLarge, .audioTooLong,
             // CAPTURED on purpose. This is the failure the whole
             // memory-residency fix exists to make visible: the local speech
             // model was evicted mid-pass and a reload could not get it back.
             // It looks user-recoverable, but it is the signal that tells us
             // whether the eviction policy is too aggressive, so it must NOT be
             // suppressed the way `.localRuntimeUnavailable` is.
             .localSpeechModelEvicted:
            return true
        }
    }

    private static func isParakeetFailureReportedAtSource(_ reason: String?) -> Bool {
        guard let reason else { return false }
        return reason == ParakeetProvider.ReportedFailureReason.initializeRuntime
            || reason == ParakeetProvider.ReportedFailureReason.loadRuntime
            || reason.hasPrefix(ParakeetProvider.ReportedFailureReason.unknownModelPrefix)
    }

    /// Remove error descriptions and NSError userInfo before Sentry capture.
    /// Both can contain an audio path, a provider body, or a credential URL.
    nonisolated static func sentrySafeTranscriptionError(_ error: Error) -> Error {
        SentryService.identifierOnlyError(error)
    }

    nonisolated static func sentryFingerprintForTranscriptionFailure(
        classification: TranscriptionErrorClassification,
        stage: String
    ) -> [String] {
        [
            "transcription-pipeline",
            "transcribe-with-details",
            classification.category,
            classification.kind,
            stage
        ]
    }

    private static func isTransientProviderAvailabilityReason(_ reason: String?) -> Bool {
        guard let reason = reason?.lowercased() else { return false }
        return reason.contains("unreachable")
            || reason.contains("offline")
            || reason.contains("network")
            || reason.contains("connection")
            || reason.contains("provider health check failed")
            || reason.contains("unexpected health status")
    }
}
