// RUST CORE BOUNDARY MAPPERS (Wave 3 / Win-2)
//
// Boundary adapters between the Rust shared core's FFI types and the app's native
// transcription types. Mirrors the macOS `RustCoreMapping` enum in `RustRetry.swift`.
//
//  - HwTranscriptionException -> TranscriptionException (the app's error type)
//  - TranscribeParams builder  (raw vocabulary, explicit audio mime, apiKey, etc.)
//  - CloudTranscriptionProvider -> HwProvider  (health + routed)
//  - routed X-STT-Provider header string -> HwProvider
//  - HW-Cloud / routed 402 credit + 413 upload limit context parsing from a response body
//
// TODO-verify (Windows/CI): Rust shared-core swap — compile-only; verify in CI.

using System.Globalization;
using System.Text.Json;
using HyperWhisper.Localization;
using HyperWhisper.Models;

// Binding types. Qualify aggressively at call sites where collisions exist
// (`TranscribeParams`, `HwProvider`, `HwTranscript`, `Header` all live here).
using uniffi.hyperwhisper_core;

namespace HyperWhisper.Services.Transcription;

internal static class RustCoreMapping
{
    /// <summary>
    /// Map a core <see cref="HwTranscriptionException"/> (thrown by every
    /// build/parse FFI fn) to the app's <see cref="TranscriptionException"/>.
    ///
    /// <paramref name="providerName"/> is the display name for messaging.
    /// <paramref name="insufficientCredits"/> + credit numbers carry the HW-Cloud
    /// 402 context for QuotaExceeded; the file-too-large bytes/limit carry the
    /// HW-Cloud / routed 413 context — both pulled natively from the response body.
    /// </summary>
    internal static TranscriptionException MapTranscriptionError(
        HwTranscriptionException error,
        string providerName,
        int? httpStatusCode = null,
        bool insufficientCredits = false,
        double creditsRemaining = 0,
        double creditsRequired = 0,
        long fileTooLargeBytes = 0,
        long fileTooLargeLimit = 0,
        TranscriptionProviderDiagnostics? providerDiagnostics = null)
    {
        // The core picks the kind and the status (hw_net::preflight::map_error,
        // pinned by shared-conformance/cloud-preflight-vectors.json); the
        // wording stays here.
        var mapping = global::HyperWhisper.SharedCore.SharedCoreBridge.CloudErrorMap(
            error, httpStatusCode, insufficientCredits);
        int? status = mapping.@status;
        var (code, message) = mapping.@kind switch
        {
            HwCloudErrorKind.Unauthorized => (TranscriptionErrorCode.Unauthorized, $"Invalid {providerName} API key"),
            // HW Cloud / routed: a 402 with the credit context is "out of
            // credits". The app has no distinct code; QuotaExceeded carries it.
            HwCloudErrorKind.InsufficientCredits => (TranscriptionErrorCode.QuotaExceeded, InsufficientCreditsMessage(creditsRemaining, creditsRequired)),
            HwCloudErrorKind.QuotaExceeded => (TranscriptionErrorCode.QuotaExceeded, $"{providerName} quota exceeded"),
            HwCloudErrorKind.FileTooLarge => (TranscriptionErrorCode.FileTooLarge, fileTooLargeLimit > 0
                ? $"Audio file ({fileTooLargeBytes / 1_048_576.0:F1} MB) exceeds {providerName}'s {fileTooLargeLimit / 1_048_576} MB limit"
                : $"Audio file too large for {providerName}"),
            HwCloudErrorKind.RateLimited => (TranscriptionErrorCode.RateLimited, "Rate limited"),
            HwCloudErrorKind.ProviderUnavailable => (TranscriptionErrorCode.ProviderUnavailable, $"{providerName} unavailable"),
            HwCloudErrorKind.NoSpeech => (TranscriptionErrorCode.NoSpeechDetected, "No speech detected in audio"),
            // 400-class: surface the upstream message, else a generic one.
            HwCloudErrorKind.InvalidRequest => (TranscriptionErrorCode.InvalidRequest, mapping.@detail ?? "Invalid request"),
            // Windows has no invalid-response code (macOS does): InvalidRequest.
            HwCloudErrorKind.InvalidResponse => (TranscriptionErrorCode.InvalidRequest, mapping.@detail ?? $"Invalid response from {providerName}"),
            _ => (TranscriptionErrorCode.Unknown, error.Message),
        };
        return new TranscriptionException(
            code,
            message,
            providerName,
            status,
            // Saturated at int.MaxValue by the core.
            (int?)mapping.@retryAfterSecs,
            innerException: null,
            providerDiagnostics: providerDiagnostics)
        {
            IsInsufficientCredits = mapping.@kind == HwCloudErrorKind.InsufficientCredits,
            CreditsCharged = error is HwTranscriptionException.ChargedNoSpeech charged ? charged.@credits : null,
        };
    }

    /// <summary>
    /// The exception <see cref="TranscriptionProviderFactory.GetConfiguredCloudProvider"/>
    /// throws for a preflight block. Windows passes only the provider and the
    /// key fact, so only <c>UnknownProvider</c> (the ArgumentException it always
    /// threw for <see cref="CloudTranscriptionProvider.None"/>) and
    /// <c>ApiKeyMissing</c> come back.
    /// </summary>
    internal static Exception PreflightException(HwCloudBlockReason reason, CloudTranscriptionProvider provider) => reason switch
    {
        HwCloudBlockReason.UnknownProvider => new ArgumentException($"Unknown cloud provider: {provider}"),
        HwCloudBlockReason.ApiKeyMissing => new TranscriptionException(
            TranscriptionErrorCode.ApiKeyMissing,
            $"API key not configured for {provider.GetDisplayName()}",
            provider.GetDisplayName()),
        _ => new TranscriptionException(
            TranscriptionErrorCode.ProviderUnavailable,
            $"{provider.GetDisplayName()} is not available ({reason})",
            provider.GetDisplayName()),
    };

    /// <summary>
    /// The core provider for a Windows provider, or null for
    /// <see cref="CloudTranscriptionProvider.None"/> and for a value this build
    /// does not define (the preflight's unknown provider).
    /// </summary>
    internal static HwProvider? PreflightProvider(CloudTranscriptionProvider provider) =>
        provider == CloudTranscriptionProvider.None || !Enum.IsDefined(provider) ? null : HwProviderFor(provider);


    /// <summary>
    /// Build a core <see cref="TranscribeParams"/> from the platform's inputs.
    ///
    /// The core builds the vocabulary CSV itself from <paramref name="vocabulary"/>
    /// (trim + drop-empty, no lowercase/dedup) — pass the RAW term list, do NOT
    /// pre-encode. <paramref name="audioMime"/> is passed explicitly rather than
    /// letting the core re-resolve.
    ///
    /// <paramref name="shareAnonymousSpeedData"/> is deliberately REQUIRED, with
    /// no default, mirroring the core's required
    /// <c>TranscribeParams.share_anonymous_speed_data</c>: a new call site that
    /// forgets the user's privacy choice must fail to compile rather than
    /// silently default to sharing. Pass
    /// <c>SettingsService.Instance.ShareAnonymousSpeedData</c>. The core sends
    /// <c>X-Latency-Opt-Out</c> only when it is <c>false</c>, and only on the
    /// HyperWhisper Cloud / routed builders, so a direct-vendor request cannot
    /// carry it regardless of this value.
    /// </summary>
    internal static TranscribeParams TranscribeParams(
        string audioPath,
        string audioMime,
        string? language,
        IReadOnlyList<string> vocabulary,
        bool shareAnonymousSpeedData,
        string apiKey = "",
        string model = "",
        string? prompt = null,
        string? baseUrl = null,
        string? licenseKey = null,
        string? deviceId = null,
        string? routedProvider = null,
        string? routedModel = null,
        string? routedDomain = null,
        Guid? recordingId = null)
    {
        return new TranscribeParams(
            @apiKey: apiKey,
            @model: model,
            @language: language,
            @vocabulary: new List<string>(vocabulary),
            @prompt: prompt,
            @temperature: null,
            @audioPath: audioPath,
            @audioMime: audioMime,
            @baseUrl: baseUrl,
            @licenseKey: licenseKey,
            @deviceId: deviceId,
            @routedProvider: routedProvider,
            @routedModel: routedModel,
            @routedDomain: routedDomain,
            @shareAnonymousSpeedData: shareAnonymousSpeedData,
            @recordingId: recordingId?.ToString("D"));
    }

    /// <summary>
    /// Map the app's <see cref="CloudTranscriptionProvider"/> to an
    /// <see cref="HwProvider"/>. Used by the health probes
    /// (<c>BuildHealthRequest</c> / <c>ParseHealthResponse</c>). The three
    /// HW-Cloud-routed providers map onto the core's routed cases; every direct
    /// vendor maps 1:1.
    /// </summary>
    internal static HwProvider HwProviderFor(CloudTranscriptionProvider provider) => provider switch
    {
        CloudTranscriptionProvider.HyperWhisperCloud => HwProvider.HyperWhisperCloud,
        CloudTranscriptionProvider.OpenAI => HwProvider.Openai,
        CloudTranscriptionProvider.Groq => HwProvider.Groq,
        CloudTranscriptionProvider.Deepgram => HwProvider.Deepgram,
        CloudTranscriptionProvider.AssemblyAI => HwProvider.Assemblyai,
        CloudTranscriptionProvider.ElevenLabs => HwProvider.Elevenlabs,
        CloudTranscriptionProvider.Mistral => HwProvider.Mistral,
        CloudTranscriptionProvider.Soniox => HwProvider.Soniox,
        CloudTranscriptionProvider.Gemini => HwProvider.Gemini,
        // Gemini 3.5 Transcribe is its own core provider — mapping it onto
        // HwProvider.Gemini would probe/route the generateContent API instead.
        CloudTranscriptionProvider.GeminiTranscribe => HwProvider.GeminiTranscribe,
        CloudTranscriptionProvider.Meta => HwProvider.Meta,
        CloudTranscriptionProvider.Grok => HwProvider.Grok,
        CloudTranscriptionProvider.MicrosoftAzureSpeech => HwProvider.AzureMai,
        CloudTranscriptionProvider.GoogleSpeech => HwProvider.GoogleChirp,
        _ => HwProvider.HyperWhisperCloud
    };

    /// <summary>
    /// Read the HW-Cloud 402 credit context (<c>credits_remaining</c> /
    /// <c>credits_required</c>) from an error response body. Returns (0, 0) absent.
    /// Both are read as decimals: Cloud sends a fractional balance such as 0.5.
    /// Cloud's own <c>insufficientCreditsResponse</c> sends no <c>credits_required</c>
    /// (only <c>minutes_required</c>, rounded up), so Required stays 0 for it (#2807).
    /// </summary>
    internal static (double Remaining, double Required) CreditContext(HttpResponse response)
    {
        try
        {
            using var doc = JsonDocument.Parse(response.@body);
            var root = doc.RootElement;
            var remaining = root.TryGetProperty("credits_remaining", out var r) && r.ValueKind == JsonValueKind.Number && r.TryGetDouble(out var rv) ? rv : 0;
            var required = root.TryGetProperty("credits_required", out var q) && q.ValueKind == JsonValueKind.Number && q.TryGetDouble(out var qv) ? qv : 0;
            return (remaining, required);
        }
        catch
        {
            return (0, 0);
        }
    }

    /// <summary>
    /// The 402's exception message, which History stores as the FailedReason.
    /// Shows the required credits only when the body sent them, so a missing
    /// field never reads as "required: 0" (#2807). One decimal, the balance
    /// rounded down and the cost rounded up, so a short balance never prints
    /// as enough (0.96 of 1.0 reads 0.9 of 1) and a small cost never prints 0.
    /// </summary>
    internal static string InsufficientCreditsMessage(double remaining, double required)
    {
        var have = OneDecimal(Math.Floor(Math.Max(0, remaining) * 10) / 10);
        return required > 0
            ? $"Insufficient credits (remaining: {have}, required: {OneDecimal(Math.Ceiling(required * 10) / 10)})"
            : $"Insufficient credits (remaining: {have})";
    }

    private static string OneDecimal(double value) =>
        double.IsFinite(value) ? value.ToString("0.#", CultureInfo.InvariantCulture) : "0";

    /// <summary>Shared by HyperWhisper Cloud and its routed providers.</summary>
    internal static TranscriptionException MapBackendError(
        HwTranscriptionException error, string providerName, HttpResponse response)
    {
        int status = response.@status;
        if (status == 402)
        {
            var (remaining, required) = CreditContext(response);
            return MapTranscriptionError(error, providerName, status,
                insufficientCredits: true, creditsRemaining: remaining, creditsRequired: required);
        }

        if (status != 413)
            return MapTranscriptionError(error, providerName, status);

        try
        {
            using var doc = JsonDocument.Parse(response.@body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return MapTranscriptionError(error, providerName, status);

            long ReadInteger(string name) =>
                root.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.Number
                    && field.TryGetInt64(out var value) ? value : 0;

            // Duration refusals include compatibility sizes. InvalidRequest lets
            // the toast, History and retry all display the same localized Message.
            long seconds = ReadInteger("actual_seconds");
            long limit = ReadInteger("max_seconds");
            if (limit > 0 && seconds > limit)
            {
                return new TranscriptionException(TranscriptionErrorCode.InvalidRequest,
                    Loc.S("errors.audioTooLong", seconds, limit, providerName), providerName, status);
            }

            long bytes = root.TryGetProperty("actual_size_mb", out var size) && size.ValueKind == JsonValueKind.Number
                && size.TryGetDouble(out var mb) ? (long)(mb * 1_048_576) : 0;
            return MapTranscriptionError(error, providerName, status,
                fileTooLargeBytes: bytes, fileTooLargeLimit: ReadInteger("max_size_mb") * 1_048_576);
        }
        catch (JsonException)
        {
            // A proxy can return a bare 413. Keep the generic size message.
            return MapTranscriptionError(error, providerName, status);
        }
    }
}
