// HYPERWHISPER ROUTED TRANSCRIPTION CLIENT
// Shared HTTP client for providers that route through the Fly transcribe
// service but pin a specific upstream via the `X-STT-Provider` header.
//
// Used by:
//  - AzureMAITranscriptionService (X-STT-Provider: azure-mai)
//  - GoogleChirpTranscriptionService (X-STT-Provider: google-chirp)
//
// Same /transcribe contract as HyperWhisperCloudService — same query params,
// same response shape, same 402/429/401/413 mapping.

using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using HyperWhisper.Configuration;
using HyperWhisper.Models;
using HyperWhisper.Services.Transcription;
// Rust shared-core binding. HttpRequest / HttpResponse / HwTranscript /
// HwTranscriptionException collide with System.Net.Http; qualify with
// uniffi.hyperwhisper_core. where ambiguous.
using uniffi.hyperwhisper_core;

namespace HyperWhisper.Services;

internal static class HyperWhisperRoutedTranscriptionClient
{
    private const int DefaultTimeoutSeconds = 180;

    /// <summary>
    /// Process-wide shared HttpClient for HW-Cloud-routed providers
    /// (Azure-MAI, Google-Chirp). One pooled SocketsHttpHandler across
    /// all routed services avoids paying TCP+TLS per provider and lets
    /// HTTP/2 multiplex across them to transcribe.hyperwhisper.com.
    /// </summary>
    public static readonly HttpClient SharedClient = CreateHttpClient();

    public static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(5),
        };

        return new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(DefaultTimeoutSeconds),
        };
    }

    public static async Task<string> TranscribeAsync(
        HttpClient client,
        string sttProviderHeader,
        string providerDisplayName,
        string audioPath,
        string? language,
        IReadOnlyList<string>? vocabulary,
        CancellationToken cancellationToken,
        string? model = null,
        string? domain = null,
        string? tierStorageId = null,
        (string Identifier, bool IsLicensed)? identity = null,
        Guid? recordingId = null,
        CloudLicenseRecovery? licenseRecovery = null)
    {
        // WAVE 3 / Win-2: URL / header / vocabulary construction and request/
        // response handling now run through the Rust shared core's routed
        // builders (AzureMaiBuildTranscribeRequest / GoogleChirpBuildTranscribeRequest
        // and their parsers), which bake the X-STT-Provider header, pass through
        // X-STT-Model / X-STT-Domain, build the Authorization header (account key)
        // and the query (language, initial_prompt), and encode the @raw raw-stream body. This
        // file keeps only the platform-owned I/O shell: the shared HttpClient, the
        // executor + core retry loop, file preflight, and cancellation.
        // TODO-verify (Windows/CI): Rust shared-core swap.
        var totalSw = Stopwatch.StartNew();

        // `identity` lets a test pass a licence without activating one; every
        // production caller leaves it null and reads LicenseManager (#1421).
        // A passed licence has no repair unless the test scripts one too, so a
        // scripted 401 never reaches the real licence server.
        var recovery = licenseRecovery ?? (identity is null ? CloudLicenseRecovery.Live : null);
        var (identifier, isLicensed) = identity ?? recovery!.CurrentIdentity();

        // Fail fast: the guest/device-credit path is dead server-side
        // (entitlement is enforced there), so an unlicensed request is doomed —
        // surface guidance instead of burning a network round-trip on a 401.
        if (!isLicensed)
        {
            throw new TranscriptionException(
                TranscriptionErrorCode.CloudAccountRequired,
                "HyperWhisper Cloud requires an account key",
                providerDisplayName);
        }

        LoggingService.Info($"========== HW-ROUTED TRANSCRIPTION ({sttProviderHeader}) ==========");
        LoggingService.Info($"  Auth: {(isLicensed ? "License Key" : "Device Credits")}");
        LoggingService.Info($"  Language: {language ?? "auto-detect"}");
        LoggingService.Info($"  Vocabulary terms: {vocabulary?.Count ?? 0}");

        if (!File.Exists(audioPath))
        {
            throw new TranscriptionException(
                TranscriptionErrorCode.AudioFileNotFound,
                $"Audio file not found: {LoggingService.DescribePath(audioPath)}",
                providerDisplayName);
        }

        var contentType = TranscriptionPreflight.MimeTypeFor(audioPath, "audio/wav");

        // Gate `initial_prompt` on the catalog's customVocabulary flag — the core
        // only builds the CSV (trim + drop-empty), it does NOT gate on support.
        // Callers may pass the catalog tier storage id; otherwise reverse-map the
        // pinned X-STT-Provider back to its tier entry. An unresolvable tier
        // (unknown provider) passes the terms through un-gated.
        var catalog = AppClassification.CloudSttCatalog.Shared;
        var resolvedTierId = string.IsNullOrEmpty(tierStorageId)
            ? catalog.Providers.FirstOrDefault(p =>
                string.Equals(p.SttProvider, sttProviderHeader, StringComparison.OrdinalIgnoreCase))?.Id
            : tierStorageId;

        var effectiveVocabulary = vocabulary;
        if (vocabulary != null && vocabulary.Count > 0 && !string.IsNullOrEmpty(resolvedTierId))
        {
            var modelKnown = !string.IsNullOrEmpty(model) && catalog.GetModel(resolvedTierId, model) != null;
            var vocabSupported = modelKnown
                ? catalog.ModelSupportsCustomVocabulary(resolvedTierId, model)
                : catalog.SupportsCustomVocabulary(resolvedTierId);
            if (!vocabSupported)
            {
                LoggingService.Info($"HW-routed dropping initial_prompt · tier={resolvedTierId} model={model ?? "(default)"} reason=catalog_unsupported");
                effectiveVocabulary = null;
            }
        }

        var coreParams = RustCoreMapping.TranscribeParams(
            audioPath: audioPath,
            audioMime: contentType,
            language: language,
            vocabulary: effectiveVocabulary ?? Array.Empty<string>(),
            // Core appends the `/transcribe` path itself — pass the BASE, not the
            // full endpoint, or the path would double up.
            baseUrl: NetworkConfig.HyperWhisperCloudBaseUrl,
            licenseKey: identifier,
            // Guest/device-credit auth is dead server-side and unreachable past
            // the pre-check above. The core's deviceId param stays (macOS still
            // populates it); this call site just never uses it.
            deviceId: null,
            routedProvider: sttProviderHeader,
            routedModel: string.IsNullOrEmpty(model) ? null : model,
            routedDomain: string.IsNullOrEmpty(domain) ? null : domain,
            recordingId: recordingId,
            // Opt-out only: the core adds X-Latency-Opt-Out: 1 when this is
            // false and nothing at all when it is true. The setting reads TRUE
            // for "share" (default true), so it passes straight through — no
            // inversion here. Read once per transcription rather than per retry
            // attempt: rebuilding coreParams per attempt would cost more than
            // the freshness is worth.
            shareAnonymousSpeedData: SettingsService.Instance.ShareAnonymousSpeedData);

        Task<uniffi.hyperwhisper_core.HttpResponse> Send(string licenseKey) =>
            RustRetry.PerformAsync(
                client,
                buildRequest: () => ClientInfoHeaders.Apply(
                    BuildRoutedRequest(sttProviderHeader, coreParams with { @licenseKey = licenseKey })),
                // Not on RustSingleShot: this sequence needs its own give-up
                // mapper — MapRoutedError below adds the 402 credit / 413 size
                // context from the body — and its own tail, the single
                // "  Completed · totalMs=… · chars=…" line at the end of this
                // method.
                parseError: resp => MapRoutedError(sttProviderHeader, providerDisplayName, resp),
                cancellationToken: cancellationToken);

        uniffi.hyperwhisper_core.HttpResponse response;
        try
        {
            response = recovery is null
                ? await Send(identifier)
                : await recovery.SendAsync(identifier, Send, cancellationToken);
        }
        catch (HwTranscriptionException ex)
        {
            // Thrown by the routed builder (request-build validation).
            throw RustCoreMapping.MapTranscriptionError(ex, providerDisplayName);
        }

        cancellationToken.ThrowIfCancellationRequested();

        HwTranscript transcript;
        try
        {
            transcript = ParseRoutedResponse(sttProviderHeader, response);
        }
        catch (HwTranscriptionException ex)
        {
            throw RustCoreMapping.MapTranscriptionError(ex, providerDisplayName);
        }

        LoggingService.Info($"  Completed · totalMs={totalSw.ElapsedMilliseconds} · chars={transcript.@text.Length}");
        return transcript.@text;
    }

    /// <summary>
    /// Route to the correct core builder by the pinned X-STT-Provider value. Both
    /// builders force their own provider header; any other value falls back to the
    /// base HyperWhisper Cloud builder (defensive — callers pass only the two
    /// routed values today).
    /// </summary>
    private static uniffi.hyperwhisper_core.HttpRequest BuildRoutedRequest(string sttProviderHeader, TranscribeParams coreParams)
    {
        return sttProviderHeader switch
        {
            "azure-mai" => HyperwhisperCoreMethods.AzureMaiBuildTranscribeRequest(coreParams),
            "google-chirp" => HyperwhisperCoreMethods.GoogleChirpBuildTranscribeRequest(coreParams),
            _ => HyperwhisperCoreMethods.HyperwhisperCloudBuildTranscribeRequest(coreParams)
        };
    }

    /// <summary>Route to the correct core parser by the pinned X-STT-Provider value.</summary>
    private static HwTranscript ParseRoutedResponse(string sttProviderHeader, uniffi.hyperwhisper_core.HttpResponse resp)
    {
        return sttProviderHeader switch
        {
            "azure-mai" => HyperwhisperCoreMethods.AzureMaiParseTranscribeResponse(resp),
            "google-chirp" => HyperwhisperCoreMethods.GoogleChirpParseTranscribeResponse(resp),
            _ => HyperwhisperCoreMethods.HyperwhisperCloudParseTranscribeResponse(resp)
        };
    }

    /// <summary>
    /// Map a non-2xx routed response into a TranscriptionException, enriching the
    /// 402 credit context + 413 size context from the response body (mirrors the
    /// deleted native handleHTTPError). Called by the retry wrapper on give-up.
    /// </summary>
    private static TranscriptionException MapRoutedError(
        string sttProviderHeader, string providerDisplayName, uniffi.hyperwhisper_core.HttpResponse resp)
    {
        try
        {
            ParseRoutedResponse(sttProviderHeader, resp);
            return new TranscriptionException(
                TranscriptionErrorCode.Unknown, "Unexpected non-error response", providerDisplayName, (int)resp.@status);
        }
        catch (HwTranscriptionException ex)
        {
            var (remaining, required) = RustCoreMapping.CreditContext(resp);
            var (tooBigBytes, tooBigLimit) = RustCoreMapping.FileTooLargeContext(resp);
            return RustCoreMapping.MapTranscriptionError(
                ex,
                providerDisplayName,
                httpStatusCode: (int)resp.@status,
                insufficientCredits: resp.@status == 402,
                creditsRemaining: remaining,
                creditsRequired: required,
                fileTooLargeBytes: tooBigBytes,
                fileTooLargeLimit: tooBigLimit);
        }
    }

}
