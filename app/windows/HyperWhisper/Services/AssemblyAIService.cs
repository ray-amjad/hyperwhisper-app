// ASSEMBLYAI SERVICE
// Cloud transcription via AssemblyAI's Speech-to-Text API.
// Uses a 3-step async workflow: upload -> create transcript -> poll for completion.
// Clips under the sync API's duration cap try a one-request sync fast path first
// (see SYNC FAST PATH below) and fall back to the async workflow on any failure.
//
// API WORKFLOW:
// 1. POST https://api.assemblyai.com/v2/upload (upload audio, get upload_url)
// 2. POST https://api.assemblyai.com/v2/transcript (create transcript job, get id)
// 3. GET https://api.assemblyai.com/v2/transcript/{id} (poll until status="completed")
//
// REQUEST FORMAT:
// - Upload: Binary POST with raw audio
// - Create: JSON with audio_url, speech_models, language_code, keyterms_prompt
//
// RESPONSE FORMAT:
// - Upload: { "upload_url": "..." }
// - Create: { "id": "...", "status": "queued" }
// - Poll: { "id": "...", "status": "completed|processing|error", "text": "..." }
//
// SYNC FAST PATH (clips < AssemblyaiSyncMaxDurationSecs(), currently 120s):
// - POST https://sync.assemblyai.com/v1/transcribe returns the finished
//   transcript in the SAME response (~134ms p50) — no upload_url, no job id,
//   no polling. Built/parsed by the Rust core (AssemblyaiBuildSyncRequest /
//   AssemblyaiParseSyncResponse); see hw-net's assemblyai.rs sync section for
//   the verified request/response contract.
// - Falls back to the 3-step async workflow above when: the exact NAudio
//   duration is unavailable, duration >= the sync cap, the sync HTTP call
//   errors/times out, or the response doesn't parse. A NoSpeech result is NOT
//   a fallback trigger — it's a legitimate terminal outcome, surfaced exactly
//   like the async poll path does.
//
// MODELS (as of 2026-04):
// - assemblyai-stt-3-7: STT-3.7 (2026-11-18, #3106), 32 languages, $0.21/hr (default
//   since the 15 Dec 2026 lineup review, which removed universal-3-5-pro).
// - universal-2: Multi-language (99 languages), auto-detection, $0.15/hr
//   Neither takes the sync fast path: the sync API runs only universal-3-6-pro; see SyncServesModel.
//   "assemblyai-stt-3-7-medical" is the same speech model + domain medical-v1
//   (GetAssemblyAIRequestParams strips the -medical suffix).
// Legacy "universal" / "slam-1" / "universal-3-pro" / "universal-3-5-pro" IDs are resolved via
// CloudTranscriptionModels.ResolveAssemblyAIModelAlias (hw-catalog ASSEMBLYAI_ALIASES).
//
// VOCABULARY BOOSTING:
// - keyterms_prompt: Array of terms (max 6 words per phrase).
//   Caps: 1000 for the hw-net HIGH_KEYTERM_CAP_MODELS set (assemblyai-stt-3-7, which
//   the retired Pro ids resolve to first), 200 otherwise. The cap is applied by the
//   Rust core's request builder (hw-net assemblyai max_keyterms_for), not here.
// - The legacy word_boost/boost_param fields are deprecated by AssemblyAI on 2026-05-11.
//
// ERROR HANDLING:
// - 401: Invalid API key
// - 429: Rate limited
// - 400: Invalid request
// - Transcript error: status="error" with error message
//
// NOTE: Uses TranscriptionApiKeyType.AssemblyAI (separate from post-processing)

using System.Diagnostics;
using System.IO;
using System.Net.Http;
using HyperWhisper.Models;
using HyperWhisper.Services.Transcription;
// Rust shared-core binding. HttpRequest / HttpResponse / HwTranscript /
// HwTranscriptionException / AssemblyaiPollOutcome collide with System types;
// qualify uniffi.hyperwhisper_core.* where ambiguous.
using uniffi.hyperwhisper_core;

namespace HyperWhisper.Services;

/// <summary>
/// Cloud transcription service using AssemblyAI's async transcription API.
/// Three-step workflow: upload -> create transcript -> poll for completion.
/// </summary>
public class AssemblyAIService : ApiKeyTranscriptionServiceBase
{
    // =========================================================================
    // CONSTANTS
    // =========================================================================

    private const int DefaultTimeoutSeconds = 30; // Per request timeout
    private const int MaxPollAttempts = 120; // 2 minutes max at 1s intervals
    private const int PollIntervalMs = 1000; // 1 second between polls

    // Sync fast path HTTP call timeout — sourced from the Rust core's shared
    // `AssemblyaiSyncTimeoutMs()` FFI constant (see hw-net's
    // assemblyai/sync_flow.rs) instead of a hardcoded literal, so Swift/C# can't
    // drift from each other. Tightened from an earlier 40s to a much smaller value
    // (AssemblyAI's sync p50 is ~134ms) so a stalled sync call blocks the async
    // fallback for far less time — a sequential sync-then-async redesign into a
    // concurrent race is out of scope; this just caps the worst case.
    private static readonly TimeSpan SyncTimeout =
        TimeSpan.FromMilliseconds(HyperwhisperCoreMethods.AssemblyaiSyncTimeoutMs());

    // =========================================================================
    // ITranscriptionProvider IMPLEMENTATION
    // =========================================================================

    /// <summary>
    /// Display name. It names no model: the model is per call (issue #753).
    /// </summary>
    public override string Name => "AssemblyAI";

    // =========================================================================
    // CONSTRUCTOR
    // =========================================================================

    // Timeout enforcement lives PER-CALL (via a linked CancellationTokenSource —
    // RustRetry's `perAttemptTimeout` for upload/create, an explicit CTS wrap for
    // poll, and the sync path's own `SyncTimeout` CTS below), not on the
    // HttpClient itself. A fixed HttpClient.Timeout here previously raced the
    // sync path's own (longer) timeout budget and won, mislabeling a
    // successful-but-slow sync call as "timed out" and needlessly falling back
    // to async — Timeout.InfiniteTimeSpan removes that race entirely.
    public AssemblyAIService(HttpMessageHandler? httpHandler = null)
        : base(Timeout.InfiniteTimeSpan, "universal-2", httpHandler: httpHandler)
    {
    }

    // =========================================================================
    // CONFIGURATION
    // =========================================================================

    /// <summary>
    /// Configures the service with an API key. The model is not configured
    /// here: it travels in each call's request (issue #753).
    /// </summary>
    public override void Configure(string apiKey)
    {
        ApiKey = apiKey;
    }

    /// <inheritdoc />
    protected override string ResolveModelId(string modelId)
        => CloudTranscriptionModels.ResolveAssemblyAIModelAlias(modelId);

    // =========================================================================
    // TRANSCRIPTION
    // =========================================================================

    /// <summary>
    /// Transcribes audio using AssemblyAI's async API (ITranscriptionProvider
    /// entry point — no pre-computed duration available to the caller).
    /// </summary>
    protected override Task<string> TranscribeCoreAsync(
        TranscriptionRequest request,
        CancellationToken cancellationToken)
        => TranscribeResolvedAsync(request, knownDurationSeconds: null, cancellationToken);

    /// <summary>
    /// Transcribes audio using AssemblyAI's async API.
    /// </summary>
    /// <param name="knownDurationSeconds">
    /// The audio duration the caller already computed for THIS SPECIFIC CALL
    /// (e.g. <c>TranscriptionOrchestrator</c> forwards the file-import flow's
    /// NAudio probe, or the live-recording flow's already-tracked
    /// <c>RecordingDuration</c>), so the sync-eligibility gate below can skip
    /// a redundant second <see cref="FileTranscriptionService.GetAudioDuration"/>
    /// probe of the same file. Pass <c>null</c> when no duration is already
    /// known — a fresh probe is then performed.
    ///
    /// Deliberately a per-call PARAMETER, not an instance field: this service
    /// is a reused singleton reachable concurrently from live-recording,
    /// file-import, History retry, and the Local API server's `/transcribe`
    /// endpoint. An earlier revision stored the known duration on a
    /// `_knownDurationSeconds` instance field set via a separate
    /// `SetKnownDuration` call before this method — two concurrent requests
    /// could race (thread B overwriting/clearing the field between thread A's
    /// set and its own read inside this method), corrupting thread A's
    /// sync-vs-async eligibility decision with the wrong clip's duration.
    /// Scoping the value to this call's parameter list removes that race
    /// entirely. The model id rides in <paramref name="request"/> for the same
    /// reason (issue #753).
    /// </param>
    internal Task<string> TranscribeAsync(
        TranscriptionRequest request,
        double? knownDurationSeconds,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return TranscribeResolvedAsync(WithResolvedModel(request), knownDurationSeconds, cancellationToken);
    }

    /// <summary>
    /// The transcription itself. <paramref name="request"/>'s model id is
    /// already resolved. Runs the dictation path, or the sync fast path, then
    /// the async upload -> create -> poll workflow.
    /// </summary>
    private async Task<string> TranscribeResolvedAsync(
        TranscriptionRequest request,
        double? knownDurationSeconds,
        CancellationToken cancellationToken)
    {
        var (audioPath, language, vocabulary) = (request.AudioPath, request.Language, request.Vocabulary);
        var totalSw = Stopwatch.StartNew();
        LoggingService.Info("========== ASSEMBLYAI CLOUD TRANSCRIPTION ==========");
        LoggingService.Info($"  Model: {request.ModelId}");
        LoggingService.Info($"  Language: {language ?? "auto-detect"}");
        LoggingService.Info($"  Vocabulary terms: {vocabulary?.Count ?? 0}");
        LoggingService.Info($"  Audio file: {LoggingService.DescribePath(audioPath)}");

        // STEP 1+2: Validate configuration and audio file (shared gate).
        // AssemblyAI does not cap the file size client-side.
        TranscriptionPreflight.Validate("AssemblyAI", ApiKey, audioPath);

        // STEP 3: Build core params (model/keyterms/language/domain owned by core).
        // Pass the RAW vocab list (keyterms_prompt is built + capped by the core).
        // TODO-verify (Windows/CI): Rust shared-core swap.
        var contentType = TranscriptionPreflight.MimeTypeFor(audioPath, "application/octet-stream");
        // NOTE: this ONE `coreParams` value is passed to BOTH the sync builder
        // (AssemblyaiBuildSyncRequest, in TryTranscribeSyncAsync below) AND —
        // on fallback — the async builders (AssemblyaiBuild{Upload,Create,Poll}
        // Request). The Rust core's doc comment on SYNC_BASE_URL warns against
        // exactly this when a params value's BaseUrl is set: sync and async
        // point at DIFFERENT hosts (sync.assemblyai.com vs api.assemblyai.com),
        // so one override can't correctly redirect both. Currently latent —
        // RustCoreMapping.TranscribeParams never sets BaseUrl here — but if a
        // future staging/test override is added to this call site, it must NOT
        // reuse this same coreParams value for both builders; build separate
        // params for sync vs async instead.
        var coreParams = BuildDirectVendorParams(request, contentType);

        if (request.ModelId is "dictation" or "dictation-medical")
        {
            return await TranscribeDictationAsync(coreParams, cancellationToken);
        }

        var syncText = await TrySyncFastPathAsync(request, coreParams, knownDurationSeconds, totalSw, cancellationToken);
        if (syncText != null)
        {
            return syncText;
        }

        var transcriptId = await UploadAndCreateAsync(coreParams, cancellationToken);

        // STEP 6: Poll for completion. The poll loop is driven natively and does
        // NOT go through the retry wrapper — the core build/parse is invoked per
        // poll, switching on AssemblyaiPollOutcome (.Pending -> sleep+continue;
        // .Done(transcript) -> return). Mirrors macOS: 120 attempts @ 1s.
        return await PollUntilDoneAsync(coreParams, transcriptId, totalSw, cancellationToken);
    }

    /// <summary>
    /// AssemblyAI Dictation (and its medical variant): one call through the
    /// shared core, with its own error map.
    /// </summary>
    private async Task<string> TranscribeDictationAsync(
        uniffi.hyperwhisper_core.TranscribeParams coreParams,
        CancellationToken cancellationToken)
    {
        try
        {
            var transcript = await HyperWhisper.SharedCore.AssemblyAiDictation.TranscribeAsync(
                coreParams, Http, cancellationToken);
            return transcript.text;
        }
        catch (HwTranscriptionException error)
        {
            throw RustCoreMapping.MapTranscriptionError(error, "AssemblyAI");
        }
        catch (InvalidDataException error)
        {
            throw new TranscriptionException(TranscriptionErrorCode.InvalidRequest, error.Message, "AssemblyAI");
        }
        catch (TimeoutException error)
        {
            throw new TranscriptionException(TranscriptionErrorCode.ProviderUnavailable, error.Message, "AssemblyAI");
        }
    }

    /// <summary>
    /// STEP 3.5: the sync fast path. Returns the transcript, or <c>null</c> when
    /// the clip is not eligible or the sync call fell back, so the caller runs
    /// the async workflow.
    /// </summary>
    private async Task<string?> TrySyncFastPathAsync(
        TranscriptionRequest request,
        uniffi.hyperwhisper_core.TranscribeParams coreParams,
        double? knownDurationSeconds,
        Stopwatch totalSw,
        CancellationToken cancellationToken)
    {
        // STEP 3.5: Try the sync fast path for short clips. Uses the EXACT NAudio
        // duration (not a byte-size estimate) since we have the file on disk.
        // Unknown duration, >= the sync cap, or a medical model (the sync API
        // has no medical/domain concept and runs only universal-3-6-pro,
        // so routing a medical request through sync would
        // silently drop the paid Medical Mode add-on) skip straight to the
        // async workflow — matches the cloud TS path's existing exclusion.
        //
        // Reuse the caller's already-computed duration (knownDurationSeconds)
        // when available instead of re-probing the same file a second time —
        // e.g. the file-import flow (MainViewModel.TranscribeFileAsync)
        // already reads it via NAudio moments earlier for the same audio
        // content. Scoped to this call's parameter — see the knownDurationSeconds
        // doc comment on TranscribeAsync for why this isn't a shared instance field.
        var durationResult = knownDurationSeconds.HasValue
            ? Result<double>.Success(knownDurationSeconds.Value)
            : FileTranscriptionService.GetAudioDuration(request.AudioPath);
        var syncMaxDurationSeconds = HyperwhisperCoreMethods.AssemblyaiSyncMaxDurationSecs();
        var (speechModel, isMedicalModel) = CloudTranscriptionModels.GetAssemblyAIRequestParams(request.ModelId);
        var syncServesModel = SyncServesModel(speechModel);
        if (IsSyncEligible(durationResult, syncMaxDurationSeconds, isMedicalModel, syncServesModel))
        {
            LoggingService.Info($"  Duration {durationResult.Value:F1}s < {syncMaxDurationSeconds:F0}s sync cap — trying sync fast path");
            var syncText = await TryTranscribeSyncAsync(coreParams, durationResult.Value, cancellationToken);
            if (syncText != null)
            {
                LoggingService.Info("========== ASSEMBLYAI TRANSCRIPTION COMPLETE (sync) ==========");
                LoggingService.Info($"  Characters: {syncText.Length}");
                LoggingService.Info($"  Total time: {totalSw.ElapsedMilliseconds}ms");
                return syncText;
            }
            LoggingService.Info("  Sync fast path unavailable — falling back to async upload/create/poll");
            return null;
        }

        LoggingService.Debug($"  Skipping sync fast path: {DescribeSyncSkipReason(durationResult, syncMaxDurationSeconds, isMedicalModel, syncServesModel)}");
        return null;
    }

    /// <summary>STEP 4 + 5: upload the audio, then create the transcript job. Returns its id.</summary>
    private async Task<string> UploadAndCreateAsync(
        uniffi.hyperwhisper_core.TranscribeParams coreParams,
        CancellationToken cancellationToken)
    {
        // STEP 4: Upload (through retry) -> parse upload URL.
        LoggingService.Info("  Step 1: Uploading audio...");
        var uploadResp = await PerformAsync(
            () => HyperwhisperCoreMethods.AssemblyaiBuildUploadRequest(coreParams),
            resp => MapError(resp, "upload", r => HyperwhisperCoreMethods.AssemblyaiParseUploadResponse(r)),
            cancellationToken);
        var uploadUrl = ParseStep(() => HyperwhisperCoreMethods.AssemblyaiParseUploadResponse(uploadResp));
        LoggingService.Info("  Upload complete");

        // STEP 5: Create transcript job (through retry) -> parse id.
        LoggingService.Info("  Step 2: Creating transcript...");
        var createResp = await PerformAsync(
            () => HyperwhisperCoreMethods.AssemblyaiBuildCreateRequest(coreParams, uploadUrl),
            resp => MapError(resp, "create transcript", r => HyperwhisperCoreMethods.AssemblyaiParseCreateResponse(r)),
            cancellationToken);
        var transcriptId = ParseStep(() => HyperwhisperCoreMethods.AssemblyaiParseCreateResponse(createResp));
        LoggingService.Info($"  Transcript ID: {transcriptId}");
        return transcriptId;
    }

    /// <summary>
    /// STEP 6: poll the transcript job until it is done, or throw once
    /// <see cref="MaxPollAttempts"/> polls have all come back pending.
    /// </summary>
    private async Task<string> PollUntilDoneAsync(
        uniffi.hyperwhisper_core.TranscribeParams coreParams,
        string transcriptId,
        Stopwatch totalSw,
        CancellationToken cancellationToken)
    {
        LoggingService.Info("  Step 3: Polling for completion...");
        var pollSw = Stopwatch.StartNew();
        for (int attempt = 0; attempt < MaxPollAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            uniffi.hyperwhisper_core.HttpResponse pollResp;
            try
            {
                var pollReq = HyperwhisperCoreMethods.AssemblyaiBuildPollRequest(coreParams, transcriptId);
                // Http.Timeout is Timeout.InfiniteTimeSpan (see the
                // constructor) — bound this single poll attempt with its own linked
                // CTS so a single stalled poll can't hang the whole loop forever;
                // this restores the same DefaultTimeoutSeconds budget the client-level
                // timeout used to provide for free.
                using var pollCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                pollCts.CancelAfter(TimeSpan.FromSeconds(DefaultTimeoutSeconds));
                pollResp = await RustHttpExecutor.ExecuteAsync(pollReq, Http, pollCts.Token);
            }
            catch (HwTranscriptionException ex)
            {
                throw RustCoreMapping.MapTranscriptionError(ex, "AssemblyAI");
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Our own per-poll timeout fired, not caller cancellation — transient,
                // same treatment as a network error: wait + retry the poll.
                LoggingService.Warn($"  Poll timed out after {DefaultTimeoutSeconds}s, retrying...");
                await Task.Delay(PollIntervalMs, cancellationToken);
                continue;
            }
            catch (HttpRequestException ex)
            {
                // Transient network error during poll — wait + retry the poll.
                LoggingService.Warn($"  Poll network error: {ex.Message}, retrying...");
                await Task.Delay(PollIntervalMs, cancellationToken);
                continue;
            }

            var outcome = ParsePollOutcome(pollResp);

            if (outcome is AssemblyaiPollOutcome.Done done)
            {
                LoggingService.Info("========== ASSEMBLYAI TRANSCRIPTION COMPLETE ==========");
                LoggingService.Info($"  Characters: {done.@transcript.@text.Length}");
                LoggingService.Info($"  Total time: {totalSw.ElapsedMilliseconds}ms");
                return done.@transcript.@text;
            }

            // Pending — wait and poll again.
            LoggingService.Debug($"  Poll attempt {attempt + 1}: pending (elapsed: {pollSw.ElapsedMilliseconds}ms)");
            await Task.Delay(PollIntervalMs, cancellationToken);
        }

        throw new TranscriptionException(
            TranscriptionErrorCode.ProviderUnavailable,
            $"Transcription timed out after {MaxPollAttempts} seconds",
            "AssemblyAI");
    }

    /// <summary>
    /// Pure duration+model gate decision for the sync fast path: eligible only
    /// when the duration probe succeeded, the exact duration is strictly under
    /// the sync cap, AND the model is not a medical variant (the sync API has
    /// no medical/domain concept and runs only universal-3-6-pro, so
    /// routing a medical request through sync would silently drop the paid
    /// Medical Mode add-on with no error or fallback signal). An unknown
    /// duration (probe failure), a duration at/over the cap, or a medical
    /// model all fall back to async — this must fail closed, never open,
    /// since a false "eligible" either wastes a round-trip AssemblyAI will
    /// reject as too long (>= the cap) or silently downgrades a paid feature
    /// (medical), while a false "ineligible" only costs the (larger) async
    /// latency, never correctness.
    /// </summary>
    /// <remarks>
    /// <paramref name="syncServesModel"/> (see <see cref="SyncServesModel"/>) is
    /// false for a model the sync endpoint cannot run: it would silently answer
    /// with universal-3-6-pro instead (#3106), so that model goes straight to async.
    /// </remarks>
    // internal for SmokeTests.
    internal static bool IsSyncEligible(
        Result<double> durationResult, double syncMaxDurationSeconds, bool isMedicalModel, bool syncServesModel = true)
    {
        return syncServesModel && !isMedicalModel && durationResult.IsSuccess && durationResult.Value < syncMaxDurationSeconds;
    }

    /// <summary>
    /// Models AssemblyAI's sync API runs (its API reference: universal-3-6-pro
    /// only). PARITY: hw-net <c>assemblyai::sync_flow::SYNC_MODELS</c>, macOS
    /// <c>AssemblyAIProvider.assemblyAISyncModels</c>.
    /// </summary>
    internal static readonly IReadOnlySet<string> SyncModels =
        new HashSet<string>(StringComparer.Ordinal) { "universal-3-6-pro" };

    /// <summary>
    /// Whether the sync fast path can serve a resolved speech model (the
    /// <c>-medical</c> suffix already stripped). A request runs the model it
    /// asked for, so only a model the sync API runs qualifies. No catalog row
    /// does today (STT-3.7 and universal-2 are async-only), so the fast path is
    /// dormant until one does. A null or empty model is the core default
    /// (STT-3.7), which sync does not run either. The core's sync builder
    /// refuses the same set (hw-net <c>is_sync_model</c>).
    /// </summary>
    // internal for SmokeTests.
    internal static bool SyncServesModel(string? resolvedSpeechModel)
    {
        return !string.IsNullOrEmpty(resolvedSpeechModel) && SyncModels.Contains(resolvedSpeechModel);
    }

    /// <summary>
    /// Why <see cref="IsSyncEligible"/> said no, for the debug log. Checked in
    /// the same order the log always used: a medical model first, then a
    /// duration at/over the cap, then a failed duration probe.
    /// </summary>
    // internal for SmokeTests.
    internal static string DescribeSyncSkipReason(
        Result<double> durationResult, double syncMaxDurationSeconds, bool isMedicalModel, bool syncServesModel = true)
    {
        return isMedicalModel
            ? "medical model (sync has no medical/domain concept)"
            : !syncServesModel
            ? "model not served by sync (sync runs only universal-3-6-pro)"
            : durationResult.IsSuccess
                ? $"duration {durationResult.Value:F1}s >= {syncMaxDurationSeconds:F0}s sync cap"
                : $"duration unknown ({durationResult.Error})";
    }

    /// <summary>Parse one poll response, mapping a classified error with the poll's HTTP status.</summary>
    // internal for SmokeTests.
    internal static AssemblyaiPollOutcome ParsePollOutcome(uniffi.hyperwhisper_core.HttpResponse pollResp)
    {
        try
        {
            return HyperwhisperCoreMethods.AssemblyaiParsePollResponse(pollResp);
        }
        catch (HwTranscriptionException ex)
        {
            throw RustCoreMapping.MapTranscriptionError(ex, "AssemblyAI", (int)pollResp.@status);
        }
    }

    /// <summary>
    /// Attempt AssemblyAI's sync transcription API (one blocking request — no
    /// upload/create/poll) for a clip already confirmed to be under the sync
    /// duration cap. Returns the transcript text on success, or <c>null</c> on
    /// any failure that should fall back to the async workflow (HTTP/transport
    /// error, non-2xx, malformed response, or a sync-specific timeout). Does
    /// NOT go through <see cref="RustRetry"/> — the sync product is meant to be
    /// a single fast call, and retrying a deterministic rejection (e.g. "too
    /// long") would just delay the async fallback.
    ///
    /// A genuine <see cref="OperationCanceledException"/> from the caller's
    /// <paramref name="cancellationToken"/> propagates uncaught (never treated
    /// as a fallback signal). A <c>NoSpeech</c> parse result is a legitimate
    /// terminal outcome — mirrors the async poll path by throwing the same
    /// mapped <see cref="TranscriptionException"/> instead of falling back.
    /// </summary>
    private async Task<string?> TryTranscribeSyncAsync(
        uniffi.hyperwhisper_core.TranscribeParams coreParams,
        double durationSeconds,
        CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(SyncTimeout);

        uniffi.hyperwhisper_core.HttpResponse response;
        try
        {
            var request = HyperwhisperCoreMethods.AssemblyaiBuildSyncRequest(coreParams);
            response = await RustHttpExecutor.ExecuteAsync(request, Http, timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Our own sync timeout fired, not caller cancellation.
            LoggingService.Warn($"  Sync transcription timed out after {SyncTimeout.TotalSeconds:F0}s ({durationSeconds:F1}s clip) — falling back to async");
            return null;
        }
        catch (HttpRequestException ex)
        {
            LoggingService.Warn($"  Sync transcription network error ({ex.Message}) — falling back to async");
            return null;
        }
        catch (HwTranscriptionException ex)
        {
            // Defense: ExecuteAsync itself never throws this, but a future
            // change funneling build errors through here shouldn't crash the
            // caller — treat it like any other sync failure.
            LoggingService.Warn($"  Sync transcription request build error ({ex.Message}) — falling back to async");
            return null;
        }

        try
        {
            var transcript = HyperwhisperCoreMethods.AssemblyaiParseSyncResponse(response);
            return transcript.@text;
        }
        catch (HwTranscriptionException ex) when (ex is HwTranscriptionException.NoSpeech)
        {
            throw RustCoreMapping.MapTranscriptionError(ex, "AssemblyAI", (int)response.@status);
        }
        catch (HwTranscriptionException ex)
        {
            LoggingService.Warn($"  Sync transcription failed ({ex.GetType().Name}: {ex.Message}) — falling back to async");
            return null;
        }
    }

    /// <summary>Run a build/RustRetry step, mapping a builder validation error.</summary>
    private async Task<uniffi.hyperwhisper_core.HttpResponse> PerformAsync(
        Func<uniffi.hyperwhisper_core.HttpRequest> buildRequest,
        Func<uniffi.hyperwhisper_core.HttpResponse, TranscriptionException> parseError,
        CancellationToken cancellationToken)
    {
        try
        {
            // Http.Timeout is now Timeout.InfiniteTimeSpan (see the
            // constructor) — pass the per-attempt budget explicitly so upload/create
            // still get the same DefaultTimeoutSeconds protection that used to come
            // for free from the client-level timeout.
            return await RustRetry.PerformAsync(
                Http, buildRequest, parseError, cancellationToken,
                perAttemptTimeout: TimeSpan.FromSeconds(DefaultTimeoutSeconds));
        }
        catch (HwTranscriptionException ex)
        {
            throw RustCoreMapping.MapTranscriptionError(ex, "AssemblyAI");
        }
    }

    /// <summary>Run a core parse step, mapping the classified error.</summary>
    private static string ParseStep(Func<string> parse)
    {
        try
        {
            return parse();
        }
        catch (HwTranscriptionException ex)
        {
            throw RustCoreMapping.MapTranscriptionError(ex, "AssemblyAI");
        }
    }

    /// <summary>
    /// Map a non-2xx step response to a TranscriptionException (retry give-up).
    /// <paramref name="classify"/> must be the parser MATCHING the step (upload →
    /// AssemblyaiParseUploadResponse, create → AssemblyaiParseCreateResponse) —
    /// both throw the classified error via classify_http on any non-2xx. The poll
    /// parser is NOT interchangeable: it reads the transcript `status` field and
    /// would misclassify upload/create error bodies.
    /// </summary>
    // internal for SmokeTests.
    internal static TranscriptionException MapError(
        uniffi.hyperwhisper_core.HttpResponse resp,
        string operation,
        Action<uniffi.hyperwhisper_core.HttpResponse> classify)
    {
        try
        {
            classify(resp);
            // Defense: the step parsers throw on every non-2xx, so this is
            // unreachable for the responses the retry wrapper hands us.
            return new TranscriptionException(
                TranscriptionErrorCode.Unknown, $"Unexpected non-error response ({operation})", "AssemblyAI", (int)resp.@status);
        }
        catch (HwTranscriptionException ex)
        {
            return RustCoreMapping.MapTranscriptionError(ex, "AssemblyAI", (int)resp.@status);
        }
    }
}
