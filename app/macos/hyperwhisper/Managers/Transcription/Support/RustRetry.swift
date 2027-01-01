//
//  RustRetry.swift
//  hyperwhisper
//
//  Retry wrapper + boundary mappers for the Rust shared core (Wave 3 / M3-B).
//
//  Every decision of a cloud attempt sequence is owned by the core
//  (`hw_net::attempt`, Rust-unification piece 11): retry or give up, the
//  backoff (1s, 2s, 4s, … honouring `Retry-After` clamped to 10s), the
//  8-attempt ceiling, the 30s backoff budget (issue #379), the 0–30% jitter
//  capped at the remaining budget, the transport caps (4 connection-level
//  failures, 2 per-attempt timeouts) and when to run the one-shot recovery
//  hook. This wrapper sends each attempt through `RustHTTPExecutor`, reports
//  the outcome with `cloudAttemptNext`, and does what it says, keeping ALL
//  I/O, cancellation, `Retry-After` header parsing and the sleep on the
//  platform side. Windows `RustRetry.cs` and shared-dotnet's
//  `CloudTranscriptionService` drive the same state machine, and
//  `shared-conformance/cloud-attempt-vectors.json` pins it.
//
//  `sleptMs` is BACKOFF ONLY — the time a failed request itself took is
//  deliberately NOT charged to it. Otherwise a long-running attempt would get
//  zero retries: `GeminiTranscriptionProvider` sets
//  `timeoutIntervalForResource = 900` precisely because a large file can upload
//  for minutes, and that upload would blow a 30s budget before the first error
//  even arrived. Request duration is bounded by the session timeouts, not here.
//

import Foundation

enum RustRetry {

    typealias Executor = (HttpRequest, URLSession) async throws -> HttpResponse

    /// Drive `buildRequest()`'s output through the executor + core retry loop.
    ///
    /// - On a 2xx response, returns the captured `HttpResponse`.
    /// - On a non-2xx or a transport error, reports it to the core
    ///   (`cloudAttemptNext`) and sleeps and retries, or gives up, as it says.
    ///   An unreadable local audio file gives up at once as
    ///   `audioFileNotFound`; a transport give-up is `transientNetwork`.
    /// - On cancellation, throws `CancellationError`.
    /// - On give-up, throws the core-mapped Swift `TranscriptionError` derived
    ///   from the last status/body (via `parseError`), so callers surface the
    ///   real failure rather than a generic one.
    ///
    /// `buildRequest` is a closure so the same `HttpRequest` is re-issued each
    /// attempt (the body is a file ref, so re-streaming is cheap and correct).
    ///
    /// `onTransportError` is an OPTIONAL one-shot recovery hook invoked in the
    /// transport-error path (a `URLError` with no HTTP response) BEFORE the next
    /// retry sleeps. It runs at most once per `perform(...)` call so a
    /// flapping network can't thrash the pool. HyperWhisper Cloud / routed pass a
    /// DNS-shaped session-reset closure here so a network flip
    /// (VPN/captive-portal/tether swap) re-resolves instead of burning all
    /// attempts against a poisoned connection pool. Default `nil` = no-op, so
    /// other callers are unaffected. It runs on the first retry after a
    /// `URLError` only; a non-`URLError` transport failure does not spend it.
    ///
    /// `budgetMs` bounds the TOTAL BACKOFF this sequence may sleep — not its
    /// wall clock, and explicitly not the time the failed requests themselves
    /// took. The core gives up rather than start a sleep that would push the
    /// running total past it. Default = the core's interactive
    /// `retryDefaultBudgetMs()` (30s); `0` means unbounded (the pre-#379
    /// behaviour), which a future batch caller can opt into.
    ///
    /// NOTE: the budget is per `perform(...)` CALL, not per user action.
    /// `CloudAudioFormatRecovery.withUnsupportedFormatRecovery` wraps the routed
    /// path and can re-run the whole sequence once (415 → WAV re-encode →
    /// re-send), which is two independent budgets. That is accepted: a 415 gives
    /// up on attempt 1, so the realistic worst case is one full budget plus one
    /// short sequence.
    static func perform(
        session: URLSession,
        buildRequest: () throws -> HttpRequest,
        parseError: (HttpResponse) -> TranscriptionError,
        onTransportError: ((URLError) async -> Void)? = nil,
        budgetMs: UInt64 = retryDefaultBudgetMs(),
        execute: @escaping Executor = { request, session in
            try await RustHTTPExecutor.execute(request, session: session)
        },
        sleep: @escaping (UInt64) async throws -> Void = { admittedDelayMs in
            try await Task.sleep(nanoseconds: admittedDelayMs * 1_000_000)
        }
    ) async throws -> HttpResponse {
        // Every decision is the core's (`hw_net::attempt`, piece 11): retry or
        // give up, the backoff, the budget, the jitter cap, the transport caps
        // (4 connection failures, 2 timeouts) and when to run the recovery hook.
        // Windows `RustRetry.cs` and shared-dotnet drive the same state machine;
        // `shared-conformance/cloud-attempt-vectors.json` pins it.
        var policy = cloudAttemptDefaultPolicy()
        policy.budgetMs = budgetMs
        var state = cloudAttemptInitialState()
        // The recovery hook is spent only on a `URLError`, as before piece 11.
        // The core's `runRecoveryHook` fires on the first transport retry of
        // any kind, so a non-URLError first (e.g. `RustHTTPExecutor`'s
        // "Non-HTTP response") would otherwise spend it without running it and
        // a later `URLError` would get no DNS/session reset.
        var didRecover = false

        while true {
            try Task.checkCancellation()

            let request = try buildRequest()

            // Perform one attempt. A thrown error here is either cancellation or
            // a transport error (no HTTP response).
            var response: HttpResponse?
            var transportError: Error?
            var retryAfter: Int?
            let outcome: HwCloudAttemptOutcome
            do {
                let received = try await execute(request, session)
                response = received
                let ok = (200...299).contains(Int(received.status))
                retryAfter = ok ? nil : received.retryAfterSeconds
                outcome = .response(
                    status: received.status,
                    body: ok ? "" : (String(data: received.body, encoding: .utf8) ?? ""),
                    retryAfterSecs: retryAfter.map { Int64($0) }
                )
            } catch is CancellationError {
                throw CancellationError()
            } catch {
                let nsError = error as NSError
                if nsError.domain == NSURLErrorDomain && nsError.code == NSURLErrorCancelled {
                    throw CancellationError()
                }
                transportError = error
                outcome = .transport(failure: Self.transportFailure(for: nsError))
            }

            let step = cloudAttemptNext(
                policy: policy,
                state: state,
                outcome: outcome,
                jitterUnit: Double.random(in: 0...1)
            )
            state = step.state

            switch step.action {
            case .accept:
                guard let response else {
                    throw TranscriptionError.invalidResponse(details: "accepted attempt had no response")
                }
                return response
            case let .retry(delayMs, _):
                // One-shot transport-error recovery (e.g. DNS-cache flush on a
                // network flip) BEFORE the retry sleeps, on the first retry
                // after a `URLError`. Once per sequence so a flapping network
                // can't thrash the pool. Deliberately not gated on the core's
                // `runRecoveryHook` (see `didRecover`).
                if !didRecover, let hook = onTransportError, let urlError = transportError as? URLError {
                    didRecover = true
                    await hook(urlError)
                }
                try await sleep(delayMs)
                continue
            case let .giveUp(reason, failure):
                let reasonText = "\(reason)"
                AppLogger.network.warning(
                    "RustRetry: giving up after attempt \(state.attempt, privacy: .public) (\(reasonText, privacy: .public)) — \(state.sleptMs, privacy: .public)ms of backoff slept of \(policy.budgetMs, privacy: .public)ms"
                )
                switch failure {
                case .audioFileUnreadable:
                    // Retrying can't make a missing or unreadable file appear.
                    throw TranscriptionError.audioFileNotFound
                case .network:
                    throw TranscriptionError.transientNetwork(
                        details: transportError?.localizedDescription ?? "Network request failed"
                    )
                case .http:
                    guard let response else {
                        throw TranscriptionError.invalidResponse(details: "HTTP give-up without a response")
                    }
                    // The core's RateLimited carries no Retry-After (it doesn't
                    // read the header); enrich the give-up error with the value we
                    // parsed here so the "try again in N seconds" UI is preserved.
                    throw enrichRateLimited(parseError(response), retryAfter: retryAfter)
                }
            }
        }
    }

    /// Classify an error with no HTTP response for the core: an unreadable
    /// local audio file, a per-attempt timeout, or a connection-level failure.
    private static func transportFailure(for error: NSError) -> HwCloudTransportFailure {
        if isLocalFileError(error) { return .localFile }
        if error.domain == NSURLErrorDomain && error.code == NSURLErrorTimedOut { return .timeout }
        return .connection
    }

    /// True when `error` is a local file-read failure rather than a network
    /// transport error:
    /// - Cocoa file-read errors (`NSFileReadUnknownError`(256) through
    ///   `NSFileReadCorruptFileError`(259), incl. `NSFileReadNoSuchFileError`
    ///   (260)),
    /// - POSIX errors (e.g. ENOENT surfaced by the body stream),
    /// - `NSURLErrorFileDoesNotExist` in the URL domain.
    private static func isLocalFileError(_ error: NSError) -> Bool {
        switch error.domain {
        case NSCocoaErrorDomain:
            return (256...260).contains(error.code)
        case NSPOSIXErrorDomain:
            return true
        case NSURLErrorDomain:
            return error.code == NSURLErrorFileDoesNotExist
        default:
            return false
        }
    }

    /// When `error` is a `.rateLimited` with a nil `retryAfter`, fill in the
    /// `Retry-After` value parsed from the response header. Otherwise pass the
    /// error through unchanged.
    private static func enrichRateLimited(_ error: TranscriptionError, retryAfter: Int?) -> TranscriptionError {
        guard let retryAfter, case .rateLimited(let existing) = error, existing == nil else {
            return error
        }
        return .rateLimited(retryAfter: retryAfter)
    }

    /// Add 0–30% jitter, then admit no more than the declared remaining budget —
    /// the core's rule (`cloud_attempt_admitted_sleep_ms`). `jitterUnit` is
    /// injectable only as a pure seam for boundary tests.
    static func admittedSleepMs(
        coreDelayMs: UInt64,
        sleptMs: UInt64,
        budgetMs: UInt64,
        jitterUnit: Double = Double.random(in: 0...1)
    ) -> UInt64 {
        cloudAttemptAdmittedSleepMs(
            coreDelayMs: coreDelayMs,
            sleptMs: sleptMs,
            budgetMs: budgetMs,
            jitterUnit: jitterUnit
        )
    }
}

// MARK: - Boundary mappers

enum RustCoreMapping {

    /// The standard `parseError` give-up closure for `RustRetry.perform`.
    ///
    /// On a non-2xx response, runs the provider's core parser (which classifies
    /// the body into an `HwTranscriptionError`) and maps the result to a Swift
    /// `TranscriptionError` tagged with `providerName`. A non-throwing parse
    /// (unexpected on a non-2xx) and any non-core error both fall back to
    /// `.invalidResponse`. This is the dedup of the identical inline closures
    /// every provider used to carry; providers that need extra context on the
    /// give-up error (HW Cloud / routed 402-credit + file-size enrichment) keep
    /// their own bespoke closure.
    static func parseErrorClosure(
        providerName: String,
        _ parse: @escaping (HttpResponse) throws -> Void
    ) -> (HttpResponse) -> TranscriptionError {
        { resp in
            do {
                try parse(resp)
                return TranscriptionError.invalidResponse(details: "unexpected non-error response")
            } catch let err as HwTranscriptionError {
                return RustCoreMapping.mapTranscriptionError(
                    err,
                    providerName: providerName,
                    httpStatus: Int(resp.status)
                )
            } catch {
                return TranscriptionError.invalidResponse(details: error.localizedDescription)
            }
        }
    }

    /// Map a core `HwTranscriptionError` to the app's `TranscriptionError`.
    ///
    /// `providerName` is the display name for messaging; `creditsRemaining` /
    /// `creditsRequired` carry the credit context for `.insufficientCredits`
    /// (HW Cloud quota path), when the platform read them from the response body.
    /// `fileTooLargeBytes` / `fileTooLargeLimit` carry the real audio/limit sizes
    /// for `.audioFileTooLarge` (HW Cloud / routed 413), when the platform parsed
    /// `actual_size_mb` / `max_size_mb` from the response body. Default 0 = absent.
    /// `httpStatus` carries the response status for `.Unauthorized`, which the
    /// core classifies without keeping the code. Diagnostic only, and the reason
    /// HYPERWHISPER-T2 can finally separate a 401 from a 403; `nil` = the caller
    /// had no response to read it from.
    static func mapTranscriptionError(
        _ error: HwTranscriptionError,
        providerName: String,
        insufficientCredits: Bool = false,
        creditsRemaining: Int = 0,
        creditsRequired: Int = 0,
        fileTooLargeBytes: Int64 = 0,
        fileTooLargeLimit: Int64 = 0,
        httpStatus: Int? = nil
    ) -> TranscriptionError {
        // The core picks the kind and the status (`hw_net::preflight::map_error`,
        // pinned by shared-conformance/cloud-preflight-vectors.json); the
        // wording and the error case stay here.
        let mapping = cloudErrorMap(
            error: error,
            httpStatus: httpStatus.flatMap { UInt16(exactly: $0) },
            insufficientCredits: insufficientCredits
        )
        let status = mapping.status.map { Int($0) }
        switch mapping.kind {
        case .unauthorized:
            return .unauthorized(provider: providerName, statusCode: status)
        case .insufficientCredits:
            // HW Cloud / routed: a 402 with the credit context is "out of credits".
            return .insufficientCredits(remaining: creditsRemaining, required: creditsRequired)
        case .quotaExceeded:
            return .quotaExceeded(provider: providerName, message: nil)
        case .fileTooLarge:
            return .audioFileTooLarge(fileSize: fileTooLargeBytes, limit: fileTooLargeLimit, providerName: providerName)
        case .rateLimited:
            // Saturated at Int32.max by the core.
            return .rateLimited(retryAfter: mapping.retryAfterSecs.map { Int($0) })
        case .providerUnavailable:
            // macOS keeps its server error here (the .NET heads say
            // ProviderUnavailable): a `per-platform` row in the vectors.
            return .serverError(statusCode: status ?? 0, message: "Provider unavailable")
        case .noSpeech:
            if case .ChargedNoSpeech(let credits) = error {
                return .noSpeechDetected(credits: credits)
            }
            return .noSpeechDetected()
        case .invalidRequest:
            // 400-class. Surface as a server error carrying the upstream message
            // and the HTTP status (the status is diagnostic). The .NET heads say
            // InvalidRequest: a `per-platform` row in the vectors.
            return .serverError(statusCode: status ?? 0, message: mapping.detail ?? "Invalid request")
        case .invalidResponse:
            return .invalidResponse(details: mapping.detail ?? "")
        }
    }

    /// The `TranscriptionError` a cloud preflight block becomes
    /// (`TranscriptionProviderRouter.preflightCloudProvider`). The wording is
    /// the one `selectProvider` and its health map always used.
    /// `providerName` is the provider instance's own name, used for a provider
    /// that is not ready, as before.
    static func preflightError(
        _ reason: HwCloudBlockReason,
        providerDisplayName: String,
        providerName: String
    ) -> TranscriptionError {
        switch reason {
        case .apiKeyMissing:
            return .apiKeyMissing(provider: providerDisplayName)
        case .unauthorized:
            return .unauthorized(provider: providerDisplayName)
        case .unreachable:
            return .transientNetwork(details: "Provider unreachable")
        case .notInstalled:
            return .modelNotDownloaded()
        case .healthUnknown:
            return .providerNotAvailable(provider: providerDisplayName, reason: "Provider health check failed")
        case .providerNotReady:
            return .providerNotAvailable(provider: providerName, reason: "Provider is not configured or ready")
        case .offline:
            return .transientNetwork(details: "No internet connection")
        case .unknownProvider, .accountRequired:
            // Unreachable on macOS: `CloudProvider.forMode` always resolves a
            // provider, and the account is checked inside the provider.
            return .providerNotAvailable(provider: providerDisplayName, reason: "Provider is not configured or ready")
        }
    }

    /// The preflight's view of a `ProviderHealth`.
    static func preflightHealth(_ status: ProviderHealth) -> HwCloudPreflightHealth {
        switch status {
        case .unknown: return .unknown
        case .checking: return .checking
        case .configured: return .configured
        case .healthy: return .healthy
        case .unauthorized: return .unauthorized
        case .unreachable: return .unreachable
        case .notInstalled: return .notInstalled
        }
    }

    /// Map the app's `CloudProvider`-style routed header to an `HwProvider`.
    /// Used by routed + (later) health probes.
    static func hwProvider(for sttProviderHeader: String) -> HwProvider {
        switch sttProviderHeader {
        case "azure-mai": return .azureMai
        case "google-chirp": return .googleChirp
        default: return .hyperWhisperCloud
        }
    }

    /// Map the app's full `CloudProvider` enum to an `HwProvider`. Used by the
    /// health probes (`buildHealthRequest`/`parseHealthResponse`).
    ///
    /// The three HW-Cloud-routed providers map onto the core's routed cases
    /// (`hyperwhisper`→`hyperWhisperCloud`, `microsoftAzureSpeech`→`azureMai`,
    /// `googleSpeech`→`googleChirp`); every direct vendor maps 1:1.
    static func hwProvider(for provider: CloudProvider) -> HwProvider {
        switch provider {
        case .hyperwhisper: return .hyperWhisperCloud
        case .openai: return .openai
        case .groq: return .groq
        case .deepgram: return .deepgram
        case .assemblyAI: return .assemblyai
        case .elevenLabs: return .elevenlabs
        case .mistral: return .mistral
        case .soniox: return .soniox
        case .gemini: return .gemini
        case .grok: return .grok
        case .microsoftAzureSpeech: return .azureMai
        case .googleSpeech: return .googleChirp
        // Distinct core provider from `.gemini` — different endpoint, different
        // auth. `.geminiTranscribeLive` is the Phase-5 streaming model and has
        // no `CloudProvider` case, so it is unreachable from here.
        case .geminiTranscribe: return .geminiTranscribe
        case .meta: return .meta
        }
    }

    /// Build a core `TranscribeParams` from the platform's transcription inputs.
    ///
    /// The core builds the vocabulary CSV itself from `vocabulary` (trim +
    /// drop-empty, no lowercase/dedup) — pass the RAW term list, do NOT
    /// pre-encode. `audioMime` is passed explicitly from
    /// `AudioMimeTypeResolver` rather than letting the core re-resolve.
    ///
    /// `shareAnonymousSpeedData` deliberately has NO default, mirroring the
    /// core's required `TranscribeParams.share_anonymous_speed_data`: a new call
    /// site that forgets the user's privacy choice must fail to compile rather
    /// than silently default to sharing. Pass `!LatencyOptOut.isEnabled`. The
    /// core sends `X-Latency-Opt-Out` only when it is `false`, and only on the
    /// HyperWhisper Cloud / routed builders, so a direct-vendor request cannot
    /// carry it regardless of this value.
    static func transcribeParams(
        audioPath: String,
        audioMime: String,
        language: String?,
        vocabulary: [String],
        apiKey: String = "",
        model: String = "",
        prompt: String? = nil,
        baseURL: String? = nil,
        licenseKey: String? = nil,
        deviceID: String? = nil,
        routedProvider: String? = nil,
        routedModel: String? = nil,
        routedDomain: String? = nil,
        shareAnonymousSpeedData: Bool
    ) -> TranscribeParams {
        TranscribeParams(
            apiKey: apiKey,
            model: model,
            language: language,
            vocabulary: vocabulary,
            prompt: prompt,
            temperature: nil,
            audioPath: audioPath,
            audioMime: audioMime,
            baseUrl: baseURL,
            licenseKey: licenseKey,
            deviceId: deviceID,
            routedProvider: routedProvider,
            routedModel: routedModel,
            routedDomain: routedDomain,
            shareAnonymousSpeedData: shareAnonymousSpeedData,
            // The core drops it for every direct vendor.
            recordingId: RecordingID.current
        )
    }

    /// Extract vocabulary boost terms for provider egress.
    ///
    /// Replacement-pair entries are post-transcription substitutions, not
    /// recognition hints. The Rust core applies the same sanitizer/dedup/caps
    /// again while building provider requests, but pre-sanitizing here keeps the
    /// FFI boundary free of replacement-pair and oversized prompt-injection data.
    ///
    /// The replacement-pair filter and the `[Vocabulary]` -> `[String]`
    /// projection stay here — they are Core Data shape, not the shared rule.
    /// Sanitize + drop-empty + case-insensitive dedupe is the core's, uncapped:
    /// each provider applies its own cap afterwards.
    static func boostVocabularyTerms(from vocabulary: [Vocabulary]) -> [String] {
        let words = vocabulary.compactMap { item -> String? in
            guard item.replacement?.isEmpty != false else { return nil }
            return item.word
        }
        return normalizeVocabularyTerms(words: words, limit: nil)
    }

    /// Parse the HW-Cloud / routed 413 size context (`actual_size_mb` /
    /// `max_size_mb`) from an error response body into bytes, matching the old
    /// native routed `handleHTTPError`. Returns `(0, 0)` when absent.
    static func fileTooLargeContext(from response: HttpResponse) -> (bytes: Int64, limit: Int64) {
        guard let json = try? JSONSerialization.jsonObject(with: response.body) as? [String: Any] else {
            return (0, 0)
        }
        let limit = (json["max_size_mb"] as? Int).map { Int64($0) * 1_048_576 } ?? 0
        let bytes = (json["actual_size_mb"] as? Double).map { Int64($0 * 1_048_576) } ?? 0
        return (bytes, limit)
    }
}
