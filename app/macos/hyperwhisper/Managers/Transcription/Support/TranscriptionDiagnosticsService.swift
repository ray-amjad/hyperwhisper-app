//
//  TranscriptionDiagnosticsService.swift
//  hyperwhisper
//
//  Privacy-safe Sentry diagnostics for `TranscriptionError.noSpeechDetected`.
//
//  WHY THIS EXISTS:
//  ================
//  `TranscriptionPipeline+ErrorClassification` deliberately excludes
//  `.noSpeechDetected` from the blanket Sentry capture as "user-recoverable"
//  (a user who says nothing is not a defect). That exclusion also hid the
//  opposite case: a recording with healthy speech energy that a provider
//  returned an empty transcript for. On Windows that cohort is real and large
//  — 57 backend-confirmed events over 90 days, median peak -18.47 dBFS —
//  spread across Deepgram and ElevenLabs, so it is not vendor-specific.
//  macOS had no equivalent signal at all.
//
//  This service is the narrow reporting path: it measures the audio and
//  reports ONLY when the signal contradicts "no speech". Genuine silence is
//  still skipped, so the blanket exclusion stays in place and no duplicate
//  event is produced for the common case.
//
//  THRESHOLD PARITY (issue #291):
//  ==============================
//  The thresholds, the dBFS maths, the five classification arms and the
//  fingerprint shape are no longer mirrored by hand from the Windows
//  `TranscriptionDiagnosticsService` — they live in the shared Rust core
//  (`shared-core-rs/crates/hw-audio`) and both platforms call it. This file is
//  the macOS shim: it owns the decode loop (it already owns `AudioConverter`),
//  the Sentry payload, and the deliberately platform-distinct diagnostic
//  name / message / fingerprint root.
//

import Foundation
import AVFoundation
import CoreData

// MARK: - Mode identity

/// The three mode facts the shared fingerprint groups on.
///
/// A value type, and explicitly `Sendable`, because the capture runs on a
/// detached task: the Core Data `Mode` behind it must never cross off the main
/// actor. Build it with ``TranscriptionDiagnosticsService/modeIdentity(for:)``
/// while still on the main actor, then hand the value over.
///
/// NOTE: macOS has no `providerType` and no `localEngine` column — both are
/// Windows-only mode fields (`shared-backup/AGENTS.md` lists them under
/// `platformExtensions.windows`). The two macOS values below are derived from
/// the field macOS actually dispatches on, `Mode.model`, using the same rule
/// `TranscriptionProviderRouter.selectProvider(for:vocabulary:)` uses.
struct NoSpeechModeIdentity: Sendable, Equatable {
    let providerType: String?
    let cloudProvider: String?
    let localEngine: String?
}

// MARK: - Audio analysis

/// Privacy-safe signal measurements. Holds no transcript text and no audio.
struct AudioAnalysisDiagnostics {
    let analysisSucceeded: Bool
    let durationSeconds: Double
    let fileSizeBytes: Int64
    var sampleRate: Double?
    var channels: Int?
    var peakDbfs: Double = audioMinimumDbfs()
    var rmsDbfs: Double = audioMinimumDbfs()
    var nonSilentRatio: Double = 0
    /// Mono sample frames the DECODER produced, counted BEFORE the conversion to
    /// 16 kHz — so for a 48 kHz file this counts 48,000 a second, exactly as the
    /// Windows `DecodedSampleCount` does. Zero means precisely "the recorder
    /// produced nothing", which is all the empty-recording arm reads it for.
    ///
    /// nil = unknown (the container would not open). Deliberately NOT treated as
    /// empty.
    ///
    /// It is deliberately not the post-conversion count. `AudioConverter` emits
    /// nothing at all for a decodable-but-very-short file, so measuring the arm
    /// on its output reported "the recorder produced nothing" for a file the
    /// recorder plainly did produce — the false report #291 removed on Windows.
    var decodedSampleCount: Int?
    /// 16 kHz mono samples the dBFS figures above were actually measured over,
    /// counted AFTER the conversion. The comparable measurement basis, reported
    /// for context only; nothing classifies on it. Matches the Windows
    /// `MeasuredSampleCount`.
    var measuredSampleCount: Int?
    /// A fixed code that describes which analysis step failed. It contains no path.
    var analysisFailure: String?
    /// Foundation error identity. The localized message is deliberately excluded.
    var analysisErrorDomain: String?
    var analysisErrorCode: Int?
}

// MARK: - Service

enum TranscriptionDiagnosticsService {

    /// The real severity used by the no-speech call site. Keeping it in the
    /// SDK-independent routing type lets the test target pin this exact choice.
    static let sentrySeverity: SentryService.DiagnosticSeverity = .warning

    /// Stable telemetry identity for the only error that enters this service.
    /// Do not use `NSError.code`: Swift synthesizes it from enum case position.
    static let errorKind = "no_speech_detected"

    struct DiagnosticPayload {
        let tags: [String: String]
        let extras: [String: Any]
    }

    /// The decode target. Also the divisor for `decodedDuration` below.
    private static let analysisSampleRate: Double = 16000.0

    // MARK: Presentation

    /// The Sentry message and tag name for an outcome. They
    /// travel together so an outcome can never be reported under another
    /// outcome's identity.
    struct DiagnosticPresentation {
        let name: String
        let message: String
    }

    /// NOTE: these messages are deliberately NOT the Windows strings. Logs are
    /// queried by their message and attributes instead of grouped by an Issue
    /// fingerprint, so the message keeps the platform-specific identity.
    static func presentation(for outcome: HwNoSpeechOutcome) -> DiagnosticPresentation? {
        switch outcome {
        case .skip:
            return nil
        case .noSpeech:
            return DiagnosticPresentation(
                name: "no_speech",
                message: "macOS transcription no-speech diagnostic")
        case .emptyRecording:
            return DiagnosticPresentation(
                name: "empty_recording",
                message: "macOS transcription empty recording diagnostic")
        }
    }

    // MARK: Classification

    /// Decide what to report. The arms, their order and their thresholds are the
    /// core's (`hw_audio::no_speech::classify`) — this used to be a hand-mirrored
    /// copy of the Windows shape that had drifted a whole arm.
    ///
    /// - Parameters:
    ///   - backendNoSpeechDetected: what the provider actually reported. Supplied
    ///     by the caller, never assumed here.
    ///   - emptyTranscriptWithoutFlag: the provider returned an empty transcript
    ///     *without* setting its no-speech flag — a provider anomaly, reported
    ///     whatever the signal looks like. This is arm 3, which macOS never had.
    ///     This remains available to the pure classifier for future callers.
    ///     for why it is not reachable on macOS today.
    static func classify(
        _ audio: AudioAnalysisDiagnostics,
        backendNoSpeechDetected: Bool,
        emptyTranscriptWithoutFlag: Bool = false
    ) -> HwNoSpeechOutcome {
        noSpeechClassify(input: HwNoSpeechInput(
            analysisSucceeded: audio.analysisSucceeded,
            // A negative count cannot come from a decode loop; it takes the
            // "unknown" answer rather than wrapping into an enormous one.
            decodedSampleCount: audio.decodedSampleCount.flatMap { (count: Int) -> UInt64? in
                count >= 0 ? UInt64(count) : nil
            },
            emptyTranscriptWithoutFlag: emptyTranscriptWithoutFlag,
            backendNoSpeechDetected: backendNoSpeechDetected,
            peakDbfs: audio.peakDbfs,
            rmsDbfs: audio.rmsDbfs,
            nonSilentRatio: audio.nonSilentRatio
        ))
    }

    // MARK: Mode identity

    /// Snapshot the mode facts the fingerprint groups on, on the main actor,
    /// before the capture detaches.
    ///
    /// `nil` in, `nil` out: "no mode at all" is a different fact from "a mode
    /// with nothing written on it", and the core fingerprints them differently.
    @MainActor
    static func modeIdentity(for mode: Mode?) -> NoSpeechModeIdentity? {
        guard let mode else { return nil }
        return modeIdentity(rawModel: mode.model, cloudProvider: mode.cloudProvider)
    }

    /// The pure half of ``modeIdentity(for:)``, over the two Core Data fields it
    /// reads. Split out so it can be tested without a managed object context.
    ///
    /// The local/cloud rule is copied from
    /// `TranscriptionProviderRouter.selectProvider(for:vocabulary:)`: an empty
    /// model id means cloud (legacy/imported modes), the literal `"cloud"` means
    /// cloud, and everything else routes to a local engine. `localEngine` is
    /// `Mode.model` itself, because that is the id `selectLocalProvider` picks
    /// the engine from — macOS has no separate engine column the way Windows
    /// does, so this is the closest honest analogue rather than a constant.
    ///
    /// It is lowercased for the same reason the router lowercases it before
    /// `selectLocalProvider`: a non-canonically-cased id from a hand-edited or
    /// cross-platform backup reaches this code, and it selects the same engine
    /// whatever its casing. Reporting the raw casing would split one condition
    /// into two Sentry groups — `"Parakeet"` and `"parakeet"` are one engine.
    static func modeIdentity(rawModel: String?, cloudProvider: String?) -> NoSpeechModeIdentity {
        let trimmed = (rawModel ?? "")
            .trimmingCharacters(in: .whitespacesAndNewlines)
            .lowercased()
        let isCloud = trimmed.isEmpty || trimmed == "cloud"
        return NoSpeechModeIdentity(
            providerType: isCloud ? "cloud" : "local",
            cloudProvider: cloudProvider,
            // A cloud mode has no local engine; leaving the model id here would
            // put "cloud" in the engine tag for every cloud event.
            localEngine: isCloud ? nil : trimmed
        )
    }

    private static func coreIdentity(_ identity: NoSpeechModeIdentity?) -> HwModeIdentity? {
        guard let identity else { return nil }
        return HwModeIdentity(
            providerType: identity.providerType,
            cloudProvider: identity.cloudProvider,
            localEngine: identity.localEngine
        )
    }

    // MARK: Capture

    /// Measure the audio behind a `.noSpeechDetected` failure and report it if
    /// the signal contradicts the result. Safe to call unconditionally — it
    /// no-ops when error logging is off or the outcome is `.skip`.
    ///
    /// - Parameters:
    ///   - modeIdentity: snapshot from ``modeIdentity(for:)``, taken on the main
    ///     actor by the caller. `nil` when the mode could not be resolved.
    ///   - backendNoSpeechDetected: whether the provider itself reported
    ///     no-speech. Every current caller passes `true`, and that is honest:
    ///     the only entry point is `TranscriptionError.noSpeechDetected`, which
    ///     is exactly the provider's own no-speech signal. It is a parameter
    ///     rather than a literal here so the value comes from the call site that
    ///     knows it, not from the classifier.
    ///   - micBoostFailed: `RecordingLifecycle.lastMicBoostFailed`. A quiet
    ///     recording caused by a failed auto-boost is a capture-quality defect,
    ///     not the user staying silent, so it rides along as a tag.
    static func captureNoSpeechDiagnostic(
        audioURL: URL,
        fallbackDurationSeconds: Double,
        modeIdentity: NoSpeechModeIdentity?,
        attemptDiagnostics: TranscriptionAttemptDiagnostics?,
        diagnosticStage: String,
        diagnosticSource: String,
        error: Error,
        backendNoSpeechDetected: Bool,
        inputDeviceName: String? = nil,
        micBoostFailed: Bool = false
    ) async {
        guard AppLogger.isErrorLoggingEnabled else { return }

        let audio = await analyzeAudioFile(
            at: audioURL,
            fallbackDurationSeconds: fallbackDurationSeconds
        )

        // A response snapshot with a missing flag is an explicit "unknown".
        // The call-site value is only the fallback for providers with no snapshot.
        let responseNoSpeechDetected = attemptDiagnostics == nil
            ? backendNoSpeechDetected
            : attemptDiagnostics?.backendNoSpeechDetected
        // Arm 3 has no macOS producer yet, so this is false; one value feeds both
        // the classifier and the payload so the two cannot disagree.
        let emptyTranscriptWithoutFlag = false
        let outcome = classify(
            audio,
            backendNoSpeechDetected: responseNoSpeechDetected ?? backendNoSpeechDetected,
            emptyTranscriptWithoutFlag: emptyTranscriptWithoutFlag
        )

        guard let presentation = presentation(for: outcome) else {
            AppLogger.audio.debug(
                "Skipping expected no-speech diagnostic (stage=\(diagnosticStage, privacy: .public), rms=\(audio.rmsDbfs), ratio=\(audio.nonSilentRatio))"
            )
            return
        }

        let payload = buildPayload(
            audio: audio,
            audioFileExists: FileManager.default.fileExists(atPath: audioURL.path),
            audioFileExtension: audioURL.pathExtension,
            modeIdentity: modeIdentity,
            attemptDiagnostics: attemptDiagnostics,
            responseNoSpeechDetected: responseNoSpeechDetected,
            diagnosticStage: diagnosticStage,
            diagnosticSource: diagnosticSource,
            presentation: presentation,
            inputDeviceName: inputDeviceName,
            micBoostFailed: micBoostFailed,
            emptyTranscriptWithoutFlag: emptyTranscriptWithoutFlag
        )

        var logAttributes = payload.extras
        for (key, value) in errorIdentityAttributes(for: error) {
            logAttributes[key] = value
        }

        SentryService.captureDiagnosticMessage(
            presentation.message,
            severity: sentrySeverity,
            extras: logAttributes,
            tags: payload.tags,
            includeRecentLogs: false
        )
    }

    /// Fixed error identity for a diagnostic Log. The localized description and
    /// userInfo are deliberately excluded because they can contain user data.
    static func errorIdentityAttributes(for error: Error) -> [String: Any] {
        let nsError = error as NSError
        return [
            "error_type": String(describing: type(of: error)),
            "error_domain": nsError.domain,
            "error_kind": errorKind
        ]
    }

    /// Build the exact metadata payload used by the capture path.
    static func buildPayload(
        audio: AudioAnalysisDiagnostics,
        audioFileExists: Bool,
        audioFileExtension: String,
        modeIdentity: NoSpeechModeIdentity?,
        attemptDiagnostics: TranscriptionAttemptDiagnostics?,
        responseNoSpeechDetected: Bool?,
        diagnosticStage: String,
        diagnosticSource: String,
        presentation: DiagnosticPresentation,
        inputDeviceName: String? = nil,
        micBoostFailed: Bool = false,
        emptyTranscriptWithoutFlag: Bool = false
    ) -> DiagnosticPayload {
        let coreMode = coreIdentity(modeIdentity)
        let noSpeechTag = responseNoSpeechDetected.map { $0 ? "true" : "false" } ?? "unknown"
        var tags: [String: String] = [
            "component": "transcription",
            "diagnostic_name": presentation.name,
            "diagnostic_stage": diagnosticStage,
            "diagnostic_source": diagnosticSource,
            // The provider axis, matching the Windows tag set so the two
            // platforms stay comparable in Sentry. The cloud/engine tags are the
            // core's, which masks a local mode's stale cloud vendor off.
            "provider_type": modeIdentity?.providerType ?? "unknown",
            "cloud_provider": noSpeechCloudProviderTag(mode: coreMode),
            "local_engine": noSpeechLocalEngineTag(mode: coreMode),
            "provider_attempt_source": attemptDiagnostics?.attemptSource ?? "unknown",
            "backend_no_speech_detected": noSpeechTag,
            "audio_analysis_succeeded": audio.analysisSucceeded ? "true" : "false",
            // Bucketed to 5 dB steps on purpose: a raw float as a tag has
            // near-100% cardinality, which defeats faceting entirely.
            "audio_rms_dbfs_bucket": audioBucketDbfs(dbfs: audio.rmsDbfs),
            "mic_boost_failed": micBoostFailed ? "true" : "false"
        ]
        if let inputDeviceName {
            tags["selected_input_device_name"] = inputDeviceName
        }

        var extras: [String: Any] = [
            "audio_file_exists": audioFileExists,
            "audio_file_extension": AudioConstants.diagnosticAudioFormat(audioFileExtension),
            "audio_file_size_bytes": audio.fileSizeBytes,
            "audio_duration_seconds": audio.durationSeconds,
            "audio_peak_dbfs": audio.peakDbfs,
            "audio_rms_dbfs": audio.rmsDbfs,
            "audio_non_silent_ratio": audio.nonSilentRatio,
            // The honest "was anything captured" signal — audio_duration_seconds
            // above falls back to the caller's wall-clock value.
            //
            // The two counts mean different things and are both reported, with the
            // same meanings Windows gives them (#291):
            //   audio_decoded_sample_count  — mono frames the DECODER produced,
            //     counted at the SOURCE rate, before the conversion to 16 kHz.
            //     Zero means exactly "the recorder produced nothing", which is all
            //     the empty-recording arm reads it for.
            //   audio_measured_sample_count — 16 kHz mono samples the dBFS figures
            //     above were measured over. This one CAN be zero for a decodable
            //     but very short file, which is why it is not the count the arm
            //     reads.
            // Neither is comparable with macOS values emitted before #291: this
            // field used to carry the post-conversion count.
            "audio_decoded_sample_count": audio.decodedSampleCount.map { String($0) } ?? "unknown",
            "audio_measured_sample_count": audio.measuredSampleCount.map { String($0) } ?? "unknown",
            "provider_display_name": attemptDiagnostics?.providerDisplayName ?? "unknown",
            "backend_request_id": attemptDiagnostics?.backendRequestId ?? "unknown",
            "backend_stt_provider": attemptDiagnostics?.backendSTTProvider ?? "unknown",
            "backend_stt_model": attemptDiagnostics?.backendSTTModel ?? "unknown",
            "backend_http_status": (attemptDiagnostics?.httpStatusCode).map { $0 as Any } ?? "unknown",
            "backend_response_latency_ms": (attemptDiagnostics?.responseLatencyMs).map { $0 as Any } ?? "unknown",
            "provider_attempt_ms": (attemptDiagnostics?.providerAttemptMs).map { $0 as Any } ?? "unknown",
            "mic_boost_failed": micBoostFailed,
            // A Bool, so the Sentry redaction keeps it despite `transcript` (#684).
            "backend_empty_transcript_without_flag": emptyTranscriptWithoutFlag
        ]
        // The SOURCE container's format, not the measurement basis (16 kHz mono).
        if let sampleRate = audio.sampleRate { extras["audio_sample_rate_hz"] = sampleRate }
        if let channels = audio.channels { extras["audio_channels"] = channels }
        if let failure = audio.analysisFailure { extras["audio_analysis_failure"] = failure }
        if let domain = audio.analysisErrorDomain { extras["audio_analysis_error_domain"] = domain }
        if let code = audio.analysisErrorCode { extras["audio_analysis_error_code"] = code }

        return DiagnosticPayload(tags: tags, extras: extras)
    }

    // MARK: Measurement

    /// Decode to 16 kHz mono Float32 and measure peak, RMS and non-silent ratio.
    /// PRIVACY: reads sample amplitudes only. No audio and no text leaves here.
    static func analyzeAudioFile(
        at audioURL: URL,
        fallbackDurationSeconds: Double
    ) async -> AudioAnalysisDiagnostics {
        let fileSize = (try? FileManager.default.attributesOfItem(atPath: audioURL.path)[.size] as? Int64) ?? 0

        guard FileManager.default.fileExists(atPath: audioURL.path) else {
            return AudioAnalysisDiagnostics(
                analysisSucceeded: false,
                durationSeconds: fallbackDurationSeconds,
                fileSizeBytes: 0,
                analysisFailure: "audio_file_not_found"
            )
        }

        // Container metadata first — cheap, and it survives a decode failure.
        var sourceSampleRate: Double?
        var sourceChannels: Int?
        var containerDuration: Double = 0
        // The PRE-conversion frame count, at the source rate — the same thing
        // Windows counts before its resampler, and the only count the
        // empty-recording arm may read. `file.length` is frames, not interleaved
        // samples, so like the Windows fold it does not scale with the channel
        // count. Stays nil when the container will not open: "unknown", not
        // "empty".
        var decodedFrameCount: Int?
        if let file = try? AVAudioFile(forReading: audioURL) {
            sourceSampleRate = file.fileFormat.sampleRate
            sourceChannels = Int(file.fileFormat.channelCount)
            if file.length >= 0 {
                decodedFrameCount = Int(file.length)
            }
            if file.fileFormat.sampleRate > 0 {
                containerDuration = Double(file.length) / file.fileFormat.sampleRate
            }
        }

        let samples: [Float]
        do {
            // `failOnPartialRead: false` on purpose: a truncated decode still
            // measures real signal, and a hard throw here would report the
            // less specific `analysisSucceeded: false` instead.
            let converter = AudioConverter()
            let options = AudioConverter.ConversionOptions(
                chunkSize: 32768,
                targetSampleRate: analysisSampleRate,
                normalize: false,
                progressHandler: nil
            )
            samples = try await converter.convert(from: audioURL, options: options)
        } catch {
            let nsError = error as NSError
            return AudioAnalysisDiagnostics(
                analysisSucceeded: false,
                durationSeconds: containerDuration > 0 ? containerDuration : fallbackDurationSeconds,
                fileSizeBytes: fileSize,
                sampleRate: sourceSampleRate,
                channels: sourceChannels,
                decodedSampleCount: decodedFrameCount,
                analysisFailure: "audio_decode_failed",
                analysisErrorDomain: nsError.domain,
                analysisErrorCode: nsError.code
            )
        }

        // Read the threshold once, outside the loop: every core call crosses the
        // FFI boundary, so reading it per sample would be one call per sample.
        let threshold = audioSilenceThreshold()
        var peak: Float = 0
        var sumSquares: Double = 0
        var nonSilentCount: UInt64 = 0
        for sample in samples where sample.isFinite {
            let amplitude = abs(sample)
            if amplitude > peak { peak = amplitude }
            sumSquares += Double(amplitude) * Double(amplitude)
            if amplitude >= threshold { nonSilentCount += 1 }
        }

        let count = samples.count
        // dBFS conversion, RMS and the ratio rounding are the core's — see
        // `hw_audio::no_speech::summarize`.
        let summary = audioSummarizeSignal(accumulation: HwSignalAccumulation(
            sampleCount: UInt64(count),
            nonSilentCount: nonSilentCount,
            sumSquares: sumSquares,
            peak: Double(peak)
        ))

        let decodedDuration = Double(count) / analysisSampleRate
        let duration = containerDuration > 0
            ? containerDuration
            : (decodedDuration > 0 ? decodedDuration : fallbackDurationSeconds)

        return AudioAnalysisDiagnostics(
            analysisSucceeded: true,
            durationSeconds: (duration * 1000).rounded() / 1000,
            fileSizeBytes: fileSize,
            sampleRate: sourceSampleRate,
            channels: sourceChannels,
            peakDbfs: summary.peakDbfs,
            rmsDbfs: summary.rmsDbfs,
            nonSilentRatio: summary.nonSilentRatio,
            // Two counts, two meanings, both matching Windows (#291): what the
            // decoder produced at the SOURCE rate, and what the dBFS figures were
            // measured over at 16 kHz. `count` used to be reported as the decoded
            // one, which made the same Sentry field mean different things on the
            // two platforms — off by the source-rate ratio — and fed a
            // post-conversion count to the `== 0` empty-recording arm.
            decodedSampleCount: decodedFrameCount,
            measuredSampleCount: count
        )
    }
}
