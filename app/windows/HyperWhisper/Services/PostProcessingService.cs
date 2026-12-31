// POST-PROCESSING SERVICE
// Handles AI-powered text enhancement via LLM APIs (OpenAI, Anthropic, Groq, Grok).
// Takes raw transcription text and returns enhanced/formatted text based on mode settings.
//
// API INTEGRATION:
// Endpoints, JSON bodies, auth headers, the api.groq.com completion cap and the
// --TRANSCRIPT-- wrapper are NOT written here. They live in the shared Rust core
// (hw-net/src/providers/llm) and arrive through LlmPostProcessing.BuildRequest,
// so Windows, macOS and the Linux head all send the same bytes (issue #282).
//
// ERROR HANDLING:
// - Returns original text on failure (graceful degradation)
// - Logs errors for debugging
// - HTTP providers time out after 30 seconds; Local LLM inference times out after 60 seconds

using System.IO;
using System.Net.Http;
using HyperWhisper.Data.Entities;
using HyperWhisper.Localization;
using HyperWhisper.Models;
using HyperWhisper.Services.Memory;
using HyperWhisper.SharedCore;
using HyperWhisper.Utilities;
// LLM completion termination/wrapper policy lives in the shared Rust core so all
// platforms share one implementation. See EvaluateLlmResponseJson / EvaluateCompletion.
using uniffi.hyperwhisper_core;

namespace HyperWhisper.Services;

/// <summary>
/// Service for post-processing transcriptions using LLM APIs.
/// Implements IDisposable to properly clean up HttpClient.
/// </summary>
public class PostProcessingService : IDisposable
{
    // =========================================================================
    // HTTP CLIENT
    // =========================================================================

    private readonly HttpClient _httpClient;

    // ONE HyperWhisper Cloud client for every post-process call in the process,
    // never disposed. Building a new HyperWhisperCloudService per call built a
    // new SocketsHttpHandler, so each dictation paid a fresh TCP+TLS handshake
    // (35-50 ms warm DNS, ~305 ms cold) and the dispose threw 4 first-chance
    // IOExceptions + 1 TaskCanceledException inside the runtime (#981). Shared
    // across instances because the Local API builds a PostProcessingService per
    // request. Safe to share: PostProcessAsync reads its credentials per request
    // and touches no per-call state, and its handler recycles pooled connections
    // every 10 min, so a DNS change is still picked up.
    private static readonly Lazy<HyperWhisperCloudService> SharedCloudService =
        new(() => new HyperWhisperCloudService(), LazyThreadSafetyMode.ExecutionAndPublication);

    // Null in the app, which uses SharedCloudService. Only the smoke tests pass one.
    private readonly HyperWhisperCloudService? _cloudService;
    private readonly LocalLlmModelService _localLlmModelService;

    // /post-process has a wrapper per request to isolate WarningOccurred. Only
    // local requests borrow its weights, independently of dictation's model.
    private static readonly Lazy<LocalLlmService> DictationLlm = new(() => new LocalLlmService());
    private static readonly LocalApiLlmCache ApiLlm = new(TimeSpan.FromMinutes(5));
    private readonly LocalLlmService? _ownedLocalLlm;
    private readonly LocalApiLlmCache? _apiCache;
    private readonly Lazy<LocalLlmService>? _borrowedLlm;
    internal LocalLlmService LocalLlm => _ownedLocalLlm ?? _borrowedLlm?.Value ?? DictationLlm.Value;
    private bool _disposed;

    // =========================================================================
    // EVENTS
    // =========================================================================

    /// <summary>
    /// Raised when post-processing fails and falls back to original text.
    /// </summary>
    public event EventHandler<ErrorToastEventArgs>? WarningOccurred;

    public PostProcessingService()
        : this(
            new HttpClient { Timeout = TimeSpan.FromSeconds(30) },
            new LocalLlmModelService(),
            localLlmService: null)
    {
    }

    internal static PostProcessingService ForLocalApi(LocalApiLlmCache? cache = null) => new(cache ?? ApiLlm);

    private PostProcessingService(LocalApiLlmCache cache) : this()
    {
        _apiCache = cache;
        _borrowedLlm = new(cache.Acquire);
    }

    /// <summary>
    /// The seam the smoke suite uses to drive the graceful-degradation routes
    /// through a scripted <see cref="HttpMessageHandler"/> (#741).
    /// </summary>
    /// <remarks>
    /// The service owns the HTTP client and any injected local LLM. A null
    /// local LLM uses the process-wide service, which outlives this request.
    /// </remarks>
    internal PostProcessingService(
        HttpClient httpClient,
        LocalLlmModelService localLlmModelService,
        LocalLlmService? localLlmService,
        HyperWhisperCloudService? cloudService = null)
    {
        _cloudService = cloudService;
        _httpClient = httpClient;
        _localLlmModelService = localLlmModelService;
        _ownedLocalLlm = localLlmService;
    }

    // =========================================================================
    // PUBLIC API
    // =========================================================================

    /// <summary>
    /// Processes transcription text while honouring the paragraph breaks the user
    /// dictated ("new line" / "new paragraph").
    /// <para>
    /// The LLM will not keep a mid-body break, whatever the prompt says: measured
    /// against the cloud model, it merged a dictated "new paragraph" back into one
    /// paragraph on 5 of 5 runs — even with the break already inserted in its input
    /// and an explicit do-not-merge-paragraphs instruction (issue #1). So the break is never shown
    /// to the LLM. The transcript is split on the dictated commands, each segment is
    /// post-processed independently, and the breaks are restored afterwards.
    /// </para>
    /// <para>
    /// A transcript with no dictated break is a single segment and takes exactly the
    /// old path — one LLM call, no added latency for the common case.
    /// </para>
    /// </summary>
    public async Task<PostProcessingResult> ProcessPreservingBreaksAsync(
        string text,
        Mode mode,
        ApplicationContext? applicationContext = null,
        CancellationToken cancellationToken = default,
        Guid? recordingId = null)
    {
        var segments = TranscriptionTextProcessing.SplitOnDictatedBreaks(text);
        if (segments.Count <= 1)
        {
            return await ProcessAsync(text, mode, applicationContext, cancellationToken, recordingId);
        }

        LoggingService.Info($"PostProcessingService: dictated break(s) found — post-processing {segments.Count} segments separately");

        var processed = new List<string>(segments.Count);
        var anyApplied = false;
        // Segments here are always non-empty (SplitOnDictatedBreaks filters those
        // out) and share the same `mode`, so a per-segment ProcessAsync failure
        // (WasApplied == false) can only be a genuine runtime failure (provider
        // error, rejected/timed-out response, etc.) — never a settings-driven
        // skip, since settings-driven skips (post-processing disabled, no
        // provider, empty system prompt, ...) are uniform across every segment
        // in a single call and would already make `anyApplied` false overall.
        // Track that separately from the OR-aggregated `anyApplied` so a
        // partial failure (some segments applied, at least one did not) isn't
        // silently reported as a full success.
        var anyFailed = false;
        // Resolved provider/model (#314) are aggregated FIRST-NON-NULL rather than
        // last-write-wins: every segment shares one `mode`, so they can only
        // disagree if a provider fell back differently mid-request. A disagreement
        // is logged, never asserted — Debug.Assert is compiled out of Release, and
        // failing a working transcription over a label would be worse than the
        // mislabel.
        //
        // A MIXED-MODEL RESPONSE NAMES NO MODEL. When two segments really did run
        // on different models, the first one is not the honest answer for the
        // combined text — it is an affirmative claim about text a different model
        // produced, which is issue #314 inside one response. The whole call is
        // reported as `ResolvedModel = ""`: "an LLM ran and no single model names
        // this text", the same meaning `""` carries everywhere else in this fix.
        // Rejecting the result instead would throw away perfectly good
        // post-processed text over a label, and `AnyPartialFailure` already covers
        // a genuinely broken mix. (`resolvedProvider` keeps first-non-null: `""`
        // there would read as "nothing ran" to `WindowsLocalApiBackend.ResponseLabels`,
        // and segments that differ by provider differ by model too, so the model
        // field already carries the warning.)
        string? resolvedProvider = null;
        string? resolvedModel = null;
        var modelsDisagreed = false;
        var anyCloudAccountMissing = false;
        foreach (var segment in segments)
        {
            var result = await ProcessAsync(segment, mode, applicationContext, cancellationToken, recordingId);
            anyApplied |= result.WasApplied;
            anyFailed |= !result.WasApplied;
            anyCloudAccountMissing |= result.CloudAccountMissing;
            if (result.ResolvedProvider != null)
            {
                if (resolvedProvider == null)
                {
                    resolvedProvider = result.ResolvedProvider;
                }
                else if (!string.Equals(resolvedProvider, result.ResolvedProvider, StringComparison.Ordinal))
                {
                    LoggingService.Warn(
                        $"PostProcessingService: segments disagree on the provider that ran — reporting the first ('{resolvedProvider}'), saw '{result.ResolvedProvider}'");
                }
            }
            if (result.ResolvedModel != null)
            {
                if (resolvedModel == null)
                {
                    resolvedModel = result.ResolvedModel;
                }
                else if (!string.Equals(resolvedModel, result.ResolvedModel, StringComparison.Ordinal))
                {
                    modelsDisagreed = true;
                    LoggingService.Warn(
                        $"PostProcessingService: segments disagree on the model that ran — naming none ('{resolvedModel}'), saw '{result.ResolvedModel}'");
                }
            }
            var trimmed = result.Text.Trim();
            if (trimmed.Length > 0)
            {
                processed.Add(trimmed);
            }
        }

        return new PostProcessingResult(
            string.Join("\n\n", processed),
            anyApplied,
            AnyPartialFailure: anyApplied && anyFailed,
            CloudAccountMissing: anyCloudAccountMissing,
            ResolvedProvider: resolvedProvider,
            // Non-null (a run happened) but unnamed, when the segments disagreed.
            ResolvedModel: modelsDisagreed ? string.Empty : resolvedModel);
    }

    /// <summary>
    /// Processes transcription text using the LLM configured in the mode.
    /// </summary>
    /// <param name="text">The raw transcription text.</param>
    /// <param name="mode">The mode containing post-processing settings.</param>
    /// <param name="applicationContext">Optional application context for prompt enrichment.</param>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <param name="recordingId">Sent only to HyperWhisper Cloud. Null for text with no recording.</param>
    /// <returns>The processed text, or the original text if processing fails or is disabled.</returns>
    public async Task<PostProcessingResult> ProcessAsync(
        string text,
        Mode mode,
        ApplicationContext? applicationContext = null,
        CancellationToken cancellationToken = default,
        Guid? recordingId = null)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            LoggingService.Debug("PostProcessingService: Empty transcript, skipping");
            return PostProcessingResult.Skipped(text);
        }

        // Check if post-processing is enabled
        if (mode.PostProcessingMode == 0)
        {
            LoggingService.Debug("PostProcessingService: Post-processing disabled for this mode");
            return PostProcessingResult.Skipped(text);
        }

        // Get the provider
        var isCustomEndpoint = CustomPostProcessingEndpoint.IsCustomProviderString(mode.PostProcessingProvider);
        var provider = isCustomEndpoint
            ? PostProcessingProvider.None
            : PostProcessingProviderExtensions.FromString(mode.PostProcessingProvider ?? "");

        if (!isCustomEndpoint && provider == PostProcessingProvider.None)
        {
            LoggingService.Debug("PostProcessingService: No provider configured");
            return PostProcessingResult.Skipped(text);
        }

        bool DroppedContent(string cleaned)
        {
            if (!SharedCoreBridge.CleanupDroppedContent(mode.Preset, mode.UserSystemPrompt, text, cleaned))
                return false;

            LoggingService.Warn("PostProcessingService: Cleanup omitted content, keeping original transcription");
            WarningOccurred?.Invoke(this, new ErrorToastEventArgs(Loc.S("postprocessing.error.failed")));
            return true;
        }

        // HyperWhisper Cloud uses license/device auth, not API keys — handle separately
        if (provider == PostProcessingProvider.HyperWhisperCloud)
        {
            try
            {
                var cloudVocabulary = VocabularyService.Instance.GetVocabularyWords(100);
                var cloudSystemPrompt = PromptBuilder.SystemPrompt(mode, applicationContext);
                if (string.IsNullOrEmpty(cloudSystemPrompt))
                {
                    LoggingService.Debug("PostProcessingService: Empty system prompt, skipping");
                    return PostProcessingResult.Skipped(text);
                }
                var cloudSystemInfo = PromptBuilder.SystemInfo(mode, cloudVocabulary, applicationContext);

                // The transcript travels in `text`, ONCE. It used to be sent twice
                // here — again inside `prompt`, wrapped in --TRANSCRIPT-- markers —
                // which macOS never did. That is a different input-token count, a
                // different credit cost and a different prompt for the same
                // recording (#282). The hosted route builds its own provider call
                // from `prompt`, so `prompt` carries only the two prompt halves.
                var fullPrompt = $"{cloudSystemPrompt}\n\n{cloudSystemInfo}";

                LoggingService.Info("PostProcessingService: Processing with HyperWhisper Cloud");

                var cloudService = _cloudService ?? SharedCloudService.Value;
                var cloudModel = CloudPostProcessingModelExtensions.FromString(mode.CloudPostProcessingModel);
                var response = await cloudService.PostProcessAsync(
                    text,
                    fullPrompt,
                    cloudModel.ToLlmProviderHeader(),
                    cloudModel.ToLlmModelHeader(),
                    cancellationToken,
                    recordingId);
                if (string.IsNullOrWhiteSpace(response))
                {
                    LoggingService.Warn("PostProcessingService: Empty cloud response; keeping original transcription");
                    return PostProcessingResult.Skipped(text);
                }
                if (!SharedCoreBridge.AcceptsHostedCorrection(text, response) || DroppedContent(response))
                    return PostProcessingResult.Skipped(text);
                LoggingService.Info($"PostProcessingService: Successfully processed ({text.Length} -> {response.Length} chars)");
                // Record what RAN, not what the Mode stored (#314). This branch
                // never reads `mode.LanguageModel` — the engine comes from
                // `mode.CloudPostProcessingModel` — so echoing `LanguageModel`
                // reported an unrelated field, not just a stale one. The model is
                // the `X-LLM-Model` value sent above, falling back to the catalog
                // model id when the catalog does not override it.
                //
                // DELIBERATELY NOT the `X-LLM-Provider` RESPONSE header. The
                // hosted route runs its own server-side fallback (a 5xx on the
                // primary provider, or a prompt-leakage reroute) and names the
                // pair that answered in that header — but the value is
                // `servedLLMName(provider, model)`, a provider-prefixed DISPLAY
                // label ("groq-gpt-oss-120b" for the model id
                // "openai/gpt-oss-120b"), and it is set on EVERY 200, not only
                // after a reroute. Reporting it here would make `model` speak two
                // vocabularies — a catalog model id for BYOK/local/custom runs, a
                // backend display label for hosted ones — and a client that feeds
                // `model` back into a mode (the Local API `/modes` backend takes it unvalidated)
                // would write an id `LanguageModelInfo.GetById` cannot resolve.
                // Until the backend exposes the served MODEL ID separately, a
                // backend-side reroute stays invisible here; `openapi.yaml` says so.
                return PostProcessingResult.Applied(
                    response,
                    PostProcessingProvider.HyperWhisperCloud.ToStringValue(),
                    cloudModel.ToLlmModelHeader() ?? cloudModel.ModelId);
            }
            catch (OperationCanceledException)
            {
                LoggingService.Info("PostProcessingService: Operation cancelled");
                return PostProcessingResult.Skipped(text);
            }
            catch (TranscriptionException ex) when (ex.Code == TranscriptionErrorCode.CloudAccountRequired)
            {
                // No account key. Still a graceful skip in-app, but flagged so
                // the Local API can refuse with MISSING_API_KEY (issue #1487).
                LoggingService.Warn("PostProcessingService: HyperWhisper Cloud skipped, no account key");
                WarningOccurred?.Invoke(this, new ErrorToastEventArgs(
                    ex.GetUserMessage(),
                    showSettingsButton: true,
                    settingsSection: "Cloud"));
                return PostProcessingResult.AccountKeyMissing(text);
            }
            catch (HttpRequestException ex)
            {
                LoggingService.Error($"PostProcessingService: HTTP error: {ex.Message}");
                WarningOccurred?.Invoke(this, new ErrorToastEventArgs(
                    Loc.S("postprocessing.error.failed")));
                return PostProcessingResult.Skipped(text);
            }
            catch (Exception ex)
            {
                LoggingService.Error($"PostProcessingService: Failed: {ex.Message}");
                WarningOccurred?.Invoke(this, new ErrorToastEventArgs(
                    Loc.S("postprocessing.error.failed")));
                return PostProcessingResult.Skipped(text);
            }
        }

        // For built-in providers, get the API key and model
        string? apiKey = null;
        string? resolvedModelId = null;
        if (!isCustomEndpoint)
        {
            if (provider.RequiresApiKey())
            {
                apiKey = ApiKeyService.Instance.GetApiKey(provider);
                if (string.IsNullOrEmpty(apiKey))
                {
                    LoggingService.Warn($"PostProcessingService: No API key configured for {provider}");
                    WarningOccurred?.Invoke(this, new ErrorToastEventArgs(
                        Loc.S("postprocessing.error.apiKeyNotSet"),
                        showSettingsButton: true,
                        openApiKeysManager: true));
                    return PostProcessingResult.Skipped(text);
                }
            }

            var selectedModelId = SelectedModelId(mode, provider);
            var model = ResolveModel(provider, selectedModelId);
            if (model == null)
            {
                LoggingService.Warn($"PostProcessingService: Unknown model '{selectedModelId}' for {provider}");
                return PostProcessingResult.Skipped(text);
            }

            if (model.Id != LanguageModelInfo.MigrateModelId(selectedModelId))
            {
                LoggingService.Warn($"PostProcessingService: Unknown model '{selectedModelId}' for {provider}; using {model.Id}");
            }
            resolvedModelId = model.Id;
        }

        // Fetch global vocabulary words for prompt context
        var vocabulary = VocabularyService.Instance.GetVocabularyWords(100);

        // Build the static system prompt (cached across requests) and dynamic system info
        var systemPrompt = PromptBuilder.SystemPrompt(mode, applicationContext);
        if (string.IsNullOrEmpty(systemPrompt))
        {
            LoggingService.Debug("PostProcessingService: Empty system prompt, skipping");
            return PostProcessingResult.Skipped(text);
        }
        var systemInfo = PromptBuilder.SystemInfo(mode, vocabulary, applicationContext);

        // Wrap the transcript with markers, prepending dynamic system info.
        // System info rides in the user message so the static system prompt stays
        // byte-identical between requests and keeps its cache hit. The wrapper is
        // the shared one (#282): every HTTP provider gets it from the Rust request
        // builder, and the in-process local LLM below asks for the same string so
        // the two cannot drift.
        var userMessage = LlmPostProcessing.WrapTranscript(systemInfo, text);

        // The custom-endpoint model name is only known inside
        // CallCustomEndpointAsync — it comes from the lenient validator, which can
        // repair the endpoint's stored ModelName — so it is handed back here for
        // the resolved label (#314) rather than looked up a second time.
        string? customEndpointModel = null;

        try
        {
            CompletionEvaluation evaluation;

            if (isCustomEndpoint)
            {
                var (responseJson, endpointModel) = await CallCustomEndpointAsync(mode, systemPrompt, systemInfo, text, cancellationToken);
                customEndpointModel = endpointModel;
                evaluation = HyperwhisperCoreMethods.EvaluateLlmResponseJson(WireProtocol.OpenAiChat, responseJson, text);
            }
            else
            {
                LoggingService.Info($"PostProcessingService: Processing with {provider}/{resolvedModelId}");

                evaluation = provider switch
                {
                    // One arm for every HTTP provider: the endpoint, the body shape
                    // and the auth header all come from the shared builder, so
                    // Anthropic no longer needs a branch of its own here.
                    PostProcessingProvider.OpenAI or PostProcessingProvider.Groq or PostProcessingProvider.Grok
                        or PostProcessingProvider.Gemini or PostProcessingProvider.Cerebras
                        or PostProcessingProvider.Mistral or PostProcessingProvider.Anthropic =>
                        HyperwhisperCoreMethods.EvaluateLlmResponseJson(
                            provider == PostProcessingProvider.Anthropic
                                ? WireProtocol.AnthropicMessages
                                : WireProtocol.OpenAiChat,
                            await CallLlmAsync(
                                MapToPortableProvider(provider), apiKey!, resolvedModelId!,
                                systemPrompt, systemInfo, text, cancellationToken),
                            text),
                    PostProcessingProvider.LocalLlm => EvaluateLocalCompletion(text, await CallLocalLlmAsync(resolvedModelId!, systemPrompt, userMessage, cancellationToken)),
                    _ => HyperwhisperCoreMethods.EvaluateCompletion(text, "", CompletionState.Malformed)
                };
            }

            if (!evaluation.accepted)
            {
                LoggingService.Warn($"PostProcessingService: Response rejected ({evaluation.failure}); keeping original transcription");
                WarningOccurred?.Invoke(this, new ErrorToastEventArgs(Loc.S("postprocessing.error.failed")));
                return PostProcessingResult.Skipped(evaluation.text);
            }
            if (DroppedContent(evaluation.text)) return PostProcessingResult.Skipped(text);
            LoggingService.Info($"PostProcessingService: Successfully processed ({text.Length} -> {evaluation.text.Length} chars)");

            // Record what RAN (#314). For a custom endpoint the caller's own
            // `custom:<guid>` string IS the resolved provider — it is already the
            // wire vocabulary — and the model is the validator's repaired name.
            // Otherwise `resolvedModelId` is the post-fallback id that went into
            // the request body: the migrated id, or the provider default that
            // replaced a model the Mode named for another provider.
            return PostProcessingResult.Applied(
                evaluation.text,
                isCustomEndpoint ? mode.PostProcessingProvider : provider.ToStringValue(),
                isCustomEndpoint ? customEndpointModel : resolvedModelId);
        }
        catch (OperationCanceledException)
        {
            LoggingService.Info("PostProcessingService: Operation cancelled");
            return PostProcessingResult.Skipped(text);
        }
        catch (HttpRequestException ex)
        {
            LoggingService.Error($"PostProcessingService: HTTP error: {ex.Message}");
            WarningOccurred?.Invoke(this, new ErrorToastEventArgs(
                Loc.S("postprocessing.error.failed")));
            return PostProcessingResult.Skipped(text);
        }
        catch (FileNotFoundException ex) when (ex.Message.Contains("Local LLM model", StringComparison.OrdinalIgnoreCase))
        {
            LoggingService.Error($"PostProcessingService: Local LLM model missing: {ex.Message}");
            WarningOccurred?.Invoke(this, new ErrorToastEventArgs(
                Loc.S("postprocessing.error.failed"),
                showSettingsButton: true,
                settingsSection: "Models"));
            return PostProcessingResult.Skipped(text);
        }
        catch (Exception ex) when (!isCustomEndpoint && provider == PostProcessingProvider.LocalLlm)
        {
            LoggingService.Error($"PostProcessingService: Local LLM failed: {ex.Message}");
            WarningOccurred?.Invoke(this, new ErrorToastEventArgs(
                Loc.S("postprocessing.error.failed"),
                showSettingsButton: true,
                settingsSection: "Models"));
            return PostProcessingResult.Skipped(text);
        }
        catch (Exception ex)
        {
            LoggingService.Error($"PostProcessingService: Failed: {ex.Message}");
            WarningOccurred?.Invoke(this, new ErrorToastEventArgs(
                Loc.S("postprocessing.error.failed")));
            return PostProcessingResult.Skipped(text);
        }
    }

    // =========================================================================
    // API IMPLEMENTATIONS
    // =========================================================================

    /// <summary>
    /// Calls any HTTP post-processing provider.
    /// </summary>
    /// <remarks>
    /// One method for all of them. The endpoint, the JSON body, the auth header
    /// and the Groq completion cap come from the shared Rust builder (#282), so
    /// there is nothing provider-specific left to branch on here. What stays
    /// native is the transport: this HttpClient and its 30-second timeout.
    /// </remarks>
    private async Task<string> CallLlmAsync(
        PortableLlmProvider provider,
        string apiKey,
        string model,
        string systemPrompt,
        string systemInfo,
        string transcript,
        CancellationToken cancellationToken)
    {
        using var request = LlmPostProcessing.BuildRequest(new PortableLlmRequest(
            provider, model, apiKey, systemPrompt, systemInfo, transcript));

        var response = await _httpClient.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();

        return await response.Content.ReadAsStringAsync(cancellationToken);
    }

    /// <summary>
    /// Maps a Windows <see cref="PostProcessingProvider"/> onto the shared
    /// provider enum the Rust builder takes.
    /// </summary>
    internal static PortableLlmProvider MapToPortableProvider(PostProcessingProvider provider) => provider switch
    {
        PostProcessingProvider.OpenAI => PortableLlmProvider.OpenAi,
        PostProcessingProvider.Anthropic => PortableLlmProvider.Anthropic,
        PostProcessingProvider.Groq => PortableLlmProvider.Groq,
        PostProcessingProvider.Grok => PortableLlmProvider.Grok,
        PostProcessingProvider.Gemini => PortableLlmProvider.Gemini,
        PostProcessingProvider.Cerebras => PortableLlmProvider.Cerebras,
        PostProcessingProvider.Mistral => PortableLlmProvider.Mistral,
        _ => throw new ArgumentOutOfRangeException(nameof(provider), provider, "Provider has no shared LLM builder arm")
    };

    /// <summary>
    /// The model id a mode stores for this provider. A local-LLM mode keeps its
    /// GGUF in <see cref="Mode.LocalPostProcessingModel"/>; older modes kept it in
    /// the legacy <see cref="Mode.LanguageModel"/>.
    /// </summary>
    internal static string? SelectedModelId(Mode mode, PostProcessingProvider provider) =>
        provider == PostProcessingProvider.LocalLlm
            ? mode.LocalPostProcessingModel ?? mode.LanguageModel
            : mode.LanguageModel;

    /// <summary>
    /// The model an AI rewrite actually runs on: the stored id after
    /// <see cref="LanguageModelInfo.MigrateModelId"/>, or the provider's default
    /// when that id is missing, unknown or another provider's. Null only when the
    /// provider has no models. <see cref="ModelInUse"/> asks the same question (#2536).
    /// </summary>
    internal static LanguageModelInfo? ResolveModel(PostProcessingProvider provider, string? selectedModelId)
    {
        var model = LanguageModelInfo.GetById(LanguageModelInfo.MigrateModelId(selectedModelId));
        return model != null && model.Provider == provider
            ? model
            : LanguageModelInfo.GetDefaultForProvider(provider);
    }

    internal static CompletionEvaluation EvaluateLocalCompletion(string transcript, LocalLlmCompletion completion) =>
        HyperwhisperCoreMethods.EvaluateCompletion(transcript, completion.Text, completion.State);

    /// <summary>
    /// Calls the local LLamaSharp runtime for offline post-processing.
    /// </summary>
    private async Task<LocalLlmCompletion> CallLocalLlmAsync(
        string modelId,
        string systemPrompt,
        string userMessage,
        CancellationToken cancellationToken)
    {
        if (!PlatformHelper.SupportsLocalLlmPostProcessing)
        {
            throw new PlatformNotSupportedException(
                "Local LLM post-processing is not supported by this Windows architecture.");
        }

        var model = LocalLlmModelInfo.GetByIdOrDefault(modelId);
        if (!_localLlmModelService.IsModelDownloaded(model))
        {
            throw new FileNotFoundException(
                Loc.S("settings.models.localLlm.missingModel", model.DisplayName),
                _localLlmModelService.GetModelPath(model));
        }

        var modelPath = _localLlmModelService.GetModelPath(model);
        LoggingService.Info($"PostProcessingService: Processing with local LLM {model.DisplayName}");
        return await LocalLlm.GenerateAsync(modelPath, systemPrompt, userMessage, cancellationToken);
    }

    // =========================================================================
    // CUSTOM ENDPOINT
    // =========================================================================

    /// <summary>
    /// Calls a custom OpenAI-compatible endpoint for post-processing.
    /// Prompts are built by the caller (ProcessAsync) to avoid duplication.
    /// </summary>
    /// <remarks>
    /// The URL is validated leniently, not strictly. A user's saved endpoint may
    /// predate the tightened rule (#282), and silently skipping post-processing
    /// forever is the failure this change exists to stop — so an endpoint that is
    /// still safe to call keeps working, with a warning naming the repair.
    /// </remarks>
    /// <returns>
    /// The raw response JSON, plus the model name actually called — the
    /// validator's <c>Model</c>, which can differ from the endpoint's stored
    /// <c>ModelName</c>. The caller needs the second value for the resolved
    /// label on <see cref="PostProcessingResult"/> (#314); it is returned here
    /// rather than re-derived so the endpoint lookup is not duplicated.
    /// </returns>
    private async Task<(string ResponseJson, string Model)> CallCustomEndpointAsync(
        Mode mode,
        string systemPrompt,
        string systemInfo,
        string transcript,
        CancellationToken cancellationToken)
    {
        // Look up the custom endpoint
        var endpoint = CustomEndpointManager.Instance.EndpointFromProviderString(mode.PostProcessingProvider);
        if (endpoint == null)
        {
            LoggingService.Warn($"PostProcessingService: Custom endpoint not found for '{mode.PostProcessingProvider}'");
            throw new InvalidOperationException($"Custom endpoint not found for '{mode.PostProcessingProvider}'");
        }

        LoggingService.Info($"PostProcessingService: Processing with custom endpoint '{endpoint.Name}' / {endpoint.ModelName}");

        var verdict = LlmPostProcessing.ValidateExistingCustomEndpoint(
            endpoint.EndpointURL, endpoint.ModelName);
        if (verdict.Status == PortableEndpointStatus.NeedsRepair)
        {
            LoggingService.Warn(
                $"PostProcessingService: Custom endpoint '{endpoint.Name}' needs repair ({verdict.Message}); "
                + $"suggested URL: {verdict.Suggestion ?? "none"}");
        }
        if (!verdict.IsUsable)
        {
            throw new InvalidOperationException(
                $"Custom endpoint '{endpoint.Name}' cannot be called: {verdict.Message}");
        }

        var apiKey = CustomEndpointManager.Instance.GetApiKey(endpoint.Id);
        using var request = LlmPostProcessing.BuildRequest(new PortableLlmRequest(
            PortableLlmProvider.Custom,
            verdict.Model,
            apiKey ?? string.Empty,
            systemPrompt,
            systemInfo,
            transcript,
            CustomEndpoint: verdict.Url));

        var response = await _httpClient.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();

        return (await response.Content.ReadAsStringAsync(cancellationToken), verdict.Model);
    }

    // =========================================================================
    // PRELOAD AND LOW MEMORY
    // =========================================================================

    /// <summary>
    /// The file a local-LLM mode runs on, as <see cref="CallLocalLlmAsync"/> picks it. Null when
    /// it is not downloaded or this PC cannot run it.
    /// </summary>
    internal string? DownloadedLocalLlmPath(Mode mode)
    {
        if (!PlatformHelper.SupportsLocalLlmPostProcessing) return null;
        var resolved = ResolveModel(
            PostProcessingProvider.LocalLlm, SelectedModelId(mode, PostProcessingProvider.LocalLlm));
        var model = LocalLlmModelInfo.GetByIdOrDefault(resolved?.Id);
        return _localLlmModelService.IsModelDownloaded(model) ? _localLlmModelService.GetModelPath(model) : null;
    }

    /// <summary>The file of the local LLM in memory, else null.</summary>
    internal string? LoadedLocalLlmPath
    {
        get
        {
            var llm = ExistingLocalLlm;
            return llm?.IsModelLoaded == true ? llm.ActiveModelPath : null;
        }
    }

    /// <summary>Loads dictation's local LLM before the first clean-up needs it.</summary>
    internal Task PreloadLocalLlmAsync(string modelPath) =>
        _disposed ? Task.CompletedTask : LocalLlm.LoadModelAsync(modelPath);

    /// <summary>The injected local LLM or dictation's, without creating one just to ask.</summary>
    private LocalLlmService? ExistingLocalLlm =>
        _disposed ? null : _ownedLocalLlm ?? (DictationLlm.IsValueCreated ? DictationLlm.Value : null);

    /// <summary>True while dictation's local LLM holds its weights.</summary>
    public bool IsLocalLlmLoaded => ExistingLocalLlm?.IsModelLoaded == true;

    /// <summary>True while a load or generation on it is running.</summary>
    public bool IsLocalLlmBusy => ExistingLocalLlm?.IsBusy == true;

    /// <summary>Frees its weights if no generation is using them. Never waits.</summary>
    public ModelFreeOutcome TryUnloadLocalLlmIfIdle() =>
        ExistingLocalLlm?.TryUnloadModelIfIdle() ?? ModelFreeOutcome.NotLoaded;

    /// <summary>True while the Local API's own copy (kept between requests) is in memory.</summary>
    internal static bool IsLocalApiLlmLoaded => ApiLlm.IsLoaded;

    /// <summary>Frees the Local API's copy if no request holds it. Never waits.</summary>
    internal static ModelFreeOutcome TryUnloadLocalApiLlmIfIdle() => ApiLlm.TryClearIfIdle();

    // =========================================================================
    // IDISPOSABLE
    // =========================================================================

    internal static void ShutdownLocalLlm()
    {
        ApiLlm.Dispose();
        if (DictationLlm.IsValueCreated) DictationLlm.Value.Dispose();
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            if (disposing)
            {
                _httpClient.Dispose();
                if (_borrowedLlm?.IsValueCreated == true) _apiCache!.Release();
                _ownedLocalLlm?.Dispose();
            }
            _disposed = true;
        }
    }
}

/// <param name="Text">The (possibly post-processed) text.</param>
/// <param name="WasApplied">True if at least one LLM call actually ran and
/// produced this text (OR-aggregated across segments for
/// <see cref="PostProcessingService.ProcessPreservingBreaksAsync"/>).</param>
/// <param name="AnyPartialFailure">True only for a multi-segment call where
/// some segments applied and at least one did not — i.e. <paramref name="WasApplied"/>
/// is `true` but the result is a mix of processed and raw/unprocessed segment
/// text. Callers that only check <see cref="WasApplied"/> would otherwise
/// treat this as a full success.</param>
/// <param name="ResolvedProvider">The provider that ACTUALLY produced
/// <paramref name="Text"/> — not the one stored on the Mode (issue #314). Speaks
/// the same vocabulary as <c>Mode.PostProcessingProvider</c>: a
/// <see cref="PostProcessingProviderExtensions.ToStringValue"/> result
/// (<c>"anthropic"</c>, <c>"local_llm"</c>, …) or a <c>custom:&lt;guid&gt;</c>
/// string, so a caller can put it on the wire unchanged. Written ONLY by
/// <see cref="PostProcessingResult.Applied"/>, so a non-null value means "an LLM
/// ran, and this is what it was" — a run that resolves a model and then fails
/// leaves no stale label behind, and a reader needs no
/// <paramref name="WasApplied"/> cross-check. Null when nothing ran; readers
/// then fall back to the Mode's stored labels.</param>
/// <param name="ResolvedModel">See <paramref name="ResolvedProvider"/>. The
/// post-fallback model id: the replacement that stood in for an unknown or
/// retired id, the <c>X-LLM-Model</c> value the cloud route really sent, or the
/// model name the custom-endpoint validator repaired to.</param>
/// <param name="CloudAccountMissing">True when a HyperWhisper Cloud run was
/// refused before it started because no account key is stored (issue #1487).
/// The Local API answers MISSING_API_KEY for it, the same refusal
/// <c>/transcribe</c> gives; every other skip keeps its existing shape.</param>
public readonly record struct PostProcessingResult(
    string Text,
    bool WasApplied,
    bool AnyPartialFailure = false,
    string? ResolvedProvider = null,
    string? ResolvedModel = null,
    bool CloudAccountMissing = false)
{
    public static PostProcessingResult Applied(string text, string? provider = null, string? model = null) =>
        new(text, true, ResolvedProvider: provider, ResolvedModel: model);
    public static PostProcessingResult Skipped(string text) => new(text, false);
    public static PostProcessingResult AccountKeyMissing(string text) => new(text, false, CloudAccountMissing: true);
}

// `OpenAICompatibleProvider` and its endpoint table used to live here. It was the
// Windows copy of a URL list that also existed in PostProcessingProvider.swift and
// CloudPostProcessingService.cs; the three were byte-identical and only the arm
// count drifted. The one copy now lives in hw-net (issue #282).
