// TRANSCRIPTION ORCHESTRATOR
// Central routing hub for all transcription operations.
// Replaces duplicated logic in MainViewModel and HistoryViewModel.
//
// RESPONSIBILITIES:
// - Route to correct provider (cloud vs local) based on mode
// - Handle post-processing if enabled
// - Apply vocabulary replacements
// - Return complete TranscriptionResult for history
//
// DESIGN:
// - Does NOT manage TranscriptionService lifecycle (model loading)
// - Caller must ensure local model is loaded before local transcription
// - Post-processing failures are graceful (returns raw text with warning)

using HyperWhisper.Data.Entities;
using HyperWhisper.Models;
using HyperWhisper.Services.Memory;
using HyperWhisper.Utilities;

namespace HyperWhisper.Services.Transcription;

/// <summary>
/// Central orchestrator for all transcription operations.
/// Routes to cloud or local providers and handles post-processing.
/// </summary>
public class TranscriptionOrchestrator : IDisposable
{
    // =========================================================================
    // DEPENDENCIES
    // =========================================================================

    private readonly TranscriptionProviderFactory _providerFactory;
    private readonly PostProcessingService _postProcessingService;
    private readonly VocabularyProcessor _vocabularyProcessor;
    private bool _disposed;

    // Foreground keepalive — periodic warmup while the app is the active window.
    // `SocketsHttpHandler` lets pooled HTTP/2 connections idle out after a few
    // minutes; pinging /warmup every 45s keeps the pool warm so a hotkey press
    // after a long idle window still reuses the connection instead of paying
    // TCP+TLS handshake again.
    private System.Timers.Timer? _keepaliveTimer;
    private Func<Mode?>? _keepaliveModeGetter;
    // `System.Timers.Timer.Stop()` doesn't cancel an already-queued Elapsed
    // callback on the ThreadPool, so a stale tick can still fire after
    // Deactivated / Dispose. Check this flag inside the tick handler.
    private volatile bool _keepaliveStopped;
    private static readonly TimeSpan KeepaliveInterval = TimeSpan.FromSeconds(45);

    /// <summary>
    /// Event raised when post-processing fails but transcription succeeded.
    /// Allows UI to show warning to user. Args are
    /// <see cref="OrchestratorPostProcessingWarningEventArgs"/> when emitted
    /// during <see cref="TranscribeAsync"/> so subscribers can branch on
    /// <see cref="TranscriptionCallSite"/>.
    /// </summary>
    public event EventHandler<ErrorToastEventArgs>? PostProcessingWarning;

    /// <summary>
    /// Tracks the call site of the currently-running TranscribeAsync on this
    /// async flow so the bridged PostProcessingWarning can tag itself before
    /// raising to subscribers. AsyncLocal so concurrent API+GUI calls don't
    /// step on each other.
    /// </summary>
    private static readonly System.Threading.AsyncLocal<TranscriptionCallSite> _currentCallSite = new();

    // =========================================================================
    // CONSTRUCTOR
    // =========================================================================

    public TranscriptionOrchestrator()
        : this(new TranscriptionProviderFactory(), new PostProcessingService())
    {
    }

    /// <summary>Test seam: both services over fakes. The orchestrator disposes them.</summary>
    internal TranscriptionOrchestrator(TranscriptionProviderFactory providerFactory, PostProcessingService postProcessingService)
    {
        _providerFactory = providerFactory;
        _postProcessingService = postProcessingService;
        _vocabularyProcessor = new VocabularyProcessor();

        // Forward post-processing warnings to callers
        _postProcessingService.WarningOccurred += OnPostProcessingWarning;

        LoggingService.Info("TranscriptionOrchestrator: Initialized");
    }

    private void OnPostProcessingWarning(object? sender, ErrorToastEventArgs e)
    {
        // Tag the warning with the current call site so GUI subscribers can
        // suppress the toast for API-driven calls. If the warning came from
        // outside a TranscribeAsync flow (PostProcessingService called
        // directly), AsyncLocal returns the default (Gui) — safe baseline.
        var tagged = new OrchestratorPostProcessingWarningEventArgs(e, _currentCallSite.Value);
        PostProcessingWarning?.Invoke(this, tagged);
    }

    /// <summary>
    /// Pre-warms the HyperWhisper Cloud connection if the given mode resolves to cloud.
    /// Fire-and-forget — safe to call from any hotkey-down path.
    /// </summary>
    public void PrewarmCloudConnectionIfActive(Mode? mode)
        => _providerFactory.PrewarmCloudConnectionIfActive(mode);

    /// <summary>
    /// Starts the foreground keepalive ticker. Call from
    /// <c>MainWindow.Activated</c>; pair with <see cref="StopKeepalive"/> on
    /// <c>MainWindow.Deactivated</c> so we don't keep pinging while the app is
    /// in the background.
    /// </summary>
    public void StartKeepalive(Func<Mode?> selectedModeGetter)
    {
        if (selectedModeGetter == null) throw new ArgumentNullException(nameof(selectedModeGetter));
        _keepaliveModeGetter = selectedModeGetter;
        _keepaliveStopped = false;
        if (_keepaliveTimer != null) return;

        var timer = new System.Timers.Timer(KeepaliveInterval.TotalMilliseconds)
        {
            AutoReset = true
        };
        timer.Elapsed += OnKeepaliveTick;
        _keepaliveTimer = timer;
        timer.Start();
        LoggingService.Debug("TranscriptionOrchestrator: Keepalive started");
    }

    /// <summary>
    /// Stops the keepalive ticker. Idempotent.
    /// </summary>
    public void StopKeepalive()
    {
        _keepaliveStopped = true;

        var timer = _keepaliveTimer;
        if (timer == null) return;
        _keepaliveTimer = null;

        try
        {
            timer.Stop();
            timer.Elapsed -= OnKeepaliveTick;
            timer.Dispose();
        }
        catch (Exception ex)
        {
            LoggingService.Warn($"TranscriptionOrchestrator: Keepalive stop failed: {ex.Message}");
        }
        LoggingService.Debug("TranscriptionOrchestrator: Keepalive stopped");
    }

    private void OnKeepaliveTick(object? sender, System.Timers.ElapsedEventArgs e)
    {
        // Stop()/Dispose() on System.Timers.Timer doesn't cancel an
        // already-queued Elapsed callback, so drop late ticks here.
        if (_keepaliveStopped || _disposed) return;
        try
        {
            var mode = _keepaliveModeGetter?.Invoke();
            _providerFactory.PrewarmCloudConnectionIfActiveForced(mode);
        }
        catch (Exception ex)
        {
            LoggingService.Warn($"TranscriptionOrchestrator: Keepalive tick failed: {ex.Message}");
        }
    }

    // =========================================================================
    // MAIN API
    // =========================================================================

    /// <summary>
    /// Performs transcription using the appropriate provider based on mode settings.
    /// Handles post-processing and vocabulary replacements.
    /// </summary>
    /// <param name="audioPath">Path to audio file.</param>
    /// <param name="mode">Mode containing provider and post-processing settings.</param>
    /// <param name="vocabulary">Custom vocabulary terms for accuracy boosting.</param>
    /// <param name="localTranscriptionProvider">Local transcription provider for local modes (must be available).</param>
    /// <param name="applicationContext">Optional application context for prompt enrichment.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="applyAiPostProcessing">
    /// Whether to run the LLM rewrite (STEP 3's first branch). This gates the AI
    /// rewrite ONLY. The deterministic passes below it — filler-word removal,
    /// dictated break commands and vocabulary replacements — always run, because
    /// they are the user's own settings and contain no LLM. The Local API's
    /// /transcribe route passes false here: /post-process is the formatting
    /// endpoint, but the deterministic passes belong to every transcript
    /// (issues #495, #498).
    /// </param>
    /// <param name="knownDurationSeconds">
    /// Audio duration the caller already computed (e.g. the file-import flow's
    /// NAudio probe), if any. Passed through to cloud providers that can reuse
    /// it instead of re-probing the same file (currently AssemblyAI's
    /// sync-eligibility gate). Null means "unknown" — the provider probes itself.
    /// </param>
    /// <param name="recordingId">
    /// The History row's recording ID, sent to HyperWhisper Cloud only. A caller with no
    /// row (the Local API, the onboarding try-it) leaves it null and gets one for this call.
    /// </param>
    /// <returns>TranscriptionResult with raw text, final text, and provider info.</returns>
    /// <exception cref="TranscriptionException">On transcription failure.</exception>
    /// <exception cref="InvalidOperationException">If local mode but service not initialized.</exception>
    public async Task<TranscriptionResult> TranscribeAsync(
        string audioPath,
        Mode mode,
        IReadOnlyList<string>? vocabulary = null,
        ITranscriptionProvider? localTranscriptionProvider = null,
        ApplicationContext? applicationContext = null,
        CancellationToken cancellationToken = default,
        TranscriptionCallSite callSite = TranscriptionCallSite.Gui,
        bool applyAiPostProcessing = true,
        double? knownDurationSeconds = null,
        Guid? recordingId = null)
    {
        // Guard clauses
        if (string.IsNullOrEmpty(audioPath))
            throw new ArgumentException("Audio path cannot be empty", nameof(audioPath));
        if (mode == null)
            throw new ArgumentNullException(nameof(mode));

        // Stamp the call site on the async flow so the bridged
        // post-processing warning carries it to the GUI subscriber.
        _currentCallSite.Value = callSite;
        recordingId ??= Guid.NewGuid();

        LoggingService.Info(
            "TranscriptionOrchestrator: Starting transcription " +
            $"(provider={mode.ProviderType}, mode_preset={mode.Preset}, callSite={callSite})");

        // Determine language (null for auto-detect)
        string? language = mode.Language == "auto" ? null : mode.Language;

        // STEP 1: Perform transcription (cloud or local)
        string rawText;
        Func<string, string>? correctVocabulary = null;
        string transcriptionProvider;
        TranscriptionProviderDiagnostics? diagnostics = null;
        string? detectedLanguage = null;

        if (mode.ProviderType == "cloud")
        {
            (rawText, transcriptionProvider, diagnostics) = await TranscribeCloudAsync(audioPath, mode, language, vocabulary, cancellationToken, knownDurationSeconds, recordingId,
                detected => detectedLanguage = detected);
        }
        else
        {
            // The same vocabulary the cloud branch gets. On-device Whisper uses it as
            // its initial prompt for audio of up to 30 s (#1564).
            ((rawText, correctVocabulary), transcriptionProvider, diagnostics) = await TranscribeLocalAsync(
                audioPath, language, vocabulary, localTranscriptionProvider, cancellationToken);
        }

        // STEP 2: Check for empty result
        if (string.IsNullOrWhiteSpace(rawText))
        {
            // This is the frame that first sees the failure, and until now it said
            // only that there was one. Everything below is metadata about the
            // attempt - never the result - and it is the same set the Sentry
            // no-speech diagnostic reports, so the local log and the issue agree.
            diagnostics ??= new TranscriptionProviderDiagnostics(
                transcriptionProvider,
                AttemptSource: TranscriptionAttemptSource.Unknown,
                RawResultLength: rawText?.Length ?? 0);

            LoggingService.Warn(
                "TranscriptionOrchestrator: Empty transcription result " +
                $"(provider={transcriptionProvider}, attempt_source={diagnostics.AttemptSource ?? TranscriptionAttemptSource.Unknown}, " +
                $"provider_type={mode.ProviderType}, mode_preset={mode.Preset}, language={mode.Language ?? "unset"}, " +
                $"attempt_ms={diagnostics.AttemptElapsedMs?.ToString("F0") ?? "unknown"}, " +
                $"raw_length={diagnostics.RawResultLength?.ToString() ?? "unknown"}, " +
                $"backend_status={diagnostics.HttpStatusCode?.ToString() ?? "n/a"}, " +
                $"backend_stt_provider={diagnostics.BackendSttProvider ?? "n/a"}, " +
                $"backend_no_speech={diagnostics.BackendNoSpeechDetected?.ToString() ?? "unknown"})");

            throw new TranscriptionException(
                TranscriptionErrorCode.NoSpeechDetected,
                "No speech detected in audio",
                transcriptionProvider,
                providerDiagnostics: diagnostics);
        }

        // STEP 2b: the local engine's own vocabulary correction (the Parakeet
        // family's phonetic pass). It runs HERE, after rawText is kept, so the
        // History row's raw transcript is the engine's own text, exactly as it is
        // for Whisper; it used to run inside the engine, so RawText already held
        // the swaps (issue #1596). It runs once, and only for a local engine that
        // has one. Everything below works on the corrected text, and the \b
        // vocabulary pass in STEP 3 then runs once over it.
        var correctedText = ApplyLocalEngineVocabularyCorrection(rawText, correctVocabulary);

        // STEP 3: Post-processing.
        //
        // Two halves, and only the FIRST is optional. The AI rewrite is the
        // LLM call, and a caller can decline it. The deterministic passes in the
        // `else` arm are the user's own settings — Remove filler words, dictated
        // break commands, and vocabulary replacements — so they run on every
        // transcript this orchestrator returns.
        //
        // The `else` used to read `else if (applyPostProcessing)`, which tied the
        // three deterministic passes to the LLM gate. The Local API is the only
        // caller that declines the rewrite, so /transcribe returned text with no
        // vocabulary replacement (issue #495) and no break commands or filler
        // removal (issue #498) — contradicting the comments inside that very arm.
        string finalText = correctedText;
        string? postProcessedText = null;
        string? postProcessingProvider = null;

        if (applyAiPostProcessing && mode.PostProcessingMode != 0)
        {
            LoggingService.Info("TranscriptionOrchestrator: Starting post-processing");
            var postProcessingResult = await _postProcessingService.ProcessPreservingBreaksAsync(correctedText, mode, applicationContext, cancellationToken, recordingId);
            // Apply vocabulary replacements whether or not AI post-processing succeeded.
            // Matches macOS + v1.6: when post-processing fails/skips, ProcessAsync returns the
            // original transcription, and the user's vocabulary corrections must still be applied.
            // (ApplyReplacements no-ops on empty input; trims but otherwise no-ops when no vocabulary is configured.)
            finalText = _vocabularyProcessor.ApplyReplacements(postProcessingResult.Text);
            if (postProcessingResult.WasApplied)
            {
                postProcessedText = finalText; // Store final processed text
                postProcessingProvider = mode.PostProcessingProvider;
                LoggingService.Info($"TranscriptionOrchestrator: Post-processing complete ({rawText.Length} -> {finalText.Length} chars)");
            }
            else
            {
                LoggingService.Info($"TranscriptionOrchestrator: Post-processing skipped or failed; applied vocabulary to original transcription ({rawText.Length} -> {finalText.Length} chars)");
            }
        }
        else
        {
            // No AI post-processing — optionally apply lightweight filler word removal.
            // The mode's language is required: the shared core strips fillers for
            // English only, and leaves every other language (and "auto") alone,
            // because "er" and "um" are real German words. The old local copy took
            // no language and stripped them from every transcript (issue #278).
            // On "auto", the language the server heard decides, as on macOS.
            if (SettingsService.Instance.RemoveFillerWords)
            {
                finalText = TranscriptionTextProcessing.RemoveFillerWords(finalText, detectedLanguage ?? mode.Language);
            }
            // Honor dictated break commands ("new line" / "new paragraph") in the
            // batch path too — they were streaming-only, so with AI post-processing
            // off they were silently dropped (issue #1).
            finalText = TranscriptionTextProcessing.ProcessVoiceCommands(finalText);
            // Vocabulary replacements are the user's own spelling corrections, not
            // part of AI post-processing — turning post-processing off must not
            // discard them. Applied last, mirroring the post-processing branch
            // above where it is the final transformation.
            finalText = _vocabularyProcessor.ApplyReplacements(finalText);
        }

        return new TranscriptionResult(
            RawText: rawText,
            FinalText: finalText,
            TranscriptionProvider: transcriptionProvider,
            PostProcessingProvider: postProcessingProvider,
            PostProcessedText: postProcessedText,
            Diagnostics: diagnostics);
    }

    /// <summary>
    /// Simplified overload for retry operations that don't need vocabulary.
    /// </summary>
    public Task<TranscriptionResult> TranscribeAsync(
        string audioPath,
        Mode mode,
        ITranscriptionProvider? localTranscriptionProvider = null,
        ApplicationContext? applicationContext = null,
        CancellationToken cancellationToken = default,
        TranscriptionCallSite callSite = TranscriptionCallSite.Gui,
        bool applyAiPostProcessing = true)
    {
        return TranscribeAsync(audioPath, mode, vocabulary: null, localTranscriptionProvider, applicationContext, cancellationToken, callSite, applyAiPostProcessing);
    }

    // =========================================================================
    // CLOUD TRANSCRIPTION
    // =========================================================================

    private async Task<(string text, string provider, TranscriptionProviderDiagnostics? diagnostics)> TranscribeCloudAsync(
        string audioPath,
        Mode mode,
        string? language,
        IReadOnlyList<string>? vocabulary,
        CancellationToken cancellationToken,
        double? knownDurationSeconds = null,
        Guid? recordingId = null,
        Action<string>? languageDetected = null)
    {
        var providerType = CloudTranscriptionProviderExtensions.FromModeCloudProvider(mode.CloudProvider);

        LoggingService.LogPerformanceMarker("TranscriptionOrchestrator", $"Cloud transcription via {providerType}");

        // Capture before provider resolution reads any key. A later key edit
        // advances the generation and makes this request's outcome stale.
        var healthService = CloudProviderHealthService.Instance;
        var credentialGeneration = healthService.CaptureTranscriptionCredentialGeneration(providerType);

        // Get configured provider (validates API key). A BYOK provider is a
        // cached instance shared with every overlapping transcription, so it
        // holds no model: this call's model and Gemini custom prompt go in the
        // request below, not onto the instance (issue #753).
        var provider = _providerFactory.GetConfiguredCloudProvider(providerType, mode.CloudTranscriptionModel);

        // Perform transcription
        // Note: per-provider vocabulary field handling lives in each service
        var effectiveVocabulary = providerType.SupportsVocabulary() ? vocabulary : null;

        var request = new TranscriptionRequest(
            AudioPath: audioPath,
            Language: language,
            Vocabulary: effectiveVocabulary,
            ModelId: TranscriptionProviderFactory.ResolveModelId(providerType, mode.CloudTranscriptionModel),
            // Only Gemini reads a custom prompt, as before.
            CustomPrompt: providerType == CloudTranscriptionProvider.Gemini ? mode.GeminiCustomPrompt : null,
            RecordingId: recordingId);

        // Measured around the provider call, and around every provider, because only
        // HyperWhisper Cloud implements ITranscriptionDiagnosticsSource. A no-speech
        // event from a BYOK vendor used to carry no timing at all, so "the vendor
        // answered instantly with nothing" and "the vendor took 30s and gave up"
        // reached Sentry as the same report.
        var attemptSw = System.Diagnostics.Stopwatch.StartNew();

        // HEALTH FEEDBACK (issue #379): this is the narrowest place that has BOTH
        // the provider identity and the exception, so the real outcome of the
        // cloud call — and only that call — is what reaches the health cache. The
        // caller's own catch further up also sees post-processing and file
        // failures, which say nothing about whether the provider is up.
        string result;
        try
        {
            if (providerType == CloudTranscriptionProvider.HyperWhisperCloud && provider is HyperWhisperCloudService hwCloud)
            {
                // HyperWhisper Cloud supports accuracy tier + per-provider model + domain selection
                result = await hwCloud.TranscribeAsync(audioPath, language, effectiveVocabulary,
                    mode.CloudAccuracyTier, mode.CloudTranscriptionModel, mode.CloudTranscriptionDomain, cancellationToken, recordingId, languageDetected);
            }
            else if (providerType == CloudTranscriptionProvider.AssemblyAI && provider is AssemblyAIService assemblyAIService)
            {
                // Pass an already-known duration (e.g. the file-import flow's
                // NAudio probe, or the live-recording flow's RecordingDuration) as
                // a PER-CALL parameter, not a shared setter, so AssemblyAI's
                // sync-eligibility gate can skip re-probing the same file without
                // risking a concurrent request overwriting a shared instance
                // field — see AssemblyAIService's internal TranscribeAsync
                // overload doc comment for why.
                result = await assemblyAIService.TranscribeAsync(request, knownDurationSeconds, cancellationToken);
            }
            else
            {
                result = await provider.TranscribeAsync(request, cancellationToken);
            }
        }
        catch (Exception ex)
        {
            healthService.RecordTranscriptionOutcome(providerType, credentialGeneration, ex);
            throw;
        }

        attemptSw.Stop();

        // Recorded after Stop() so the outcome bookkeeping never lands inside the
        // measured provider latency.
        healthService.RecordTranscriptionOutcome(providerType, credentialGeneration, null);

        var displayName = TranscriptionProviderFactory.GetProviderDisplayName(providerType, mode.CloudTranscriptionModel);

        // A provider that reports nothing gets a record built here rather than a
        // null one, so the no-speech diagnostic can still say WHICH provider and HOW
        // LONG. The backend fields stay null - unknown is reported as unknown, never
        // as zero. Note this line is not reached when the provider throws (e.g.
        // HyperWhisper Cloud's 200-but-no-speech), which is why that path stamps its
        // own AttemptSource onto the exception's diagnostics.
        var reported = (provider as ITranscriptionDiagnosticsSource)?.LastDiagnostics;
        var diagnostics = (reported ?? new TranscriptionProviderDiagnostics(
            displayName,
            AttemptSource: TranscriptionAttemptSource.CloudUninstrumented)) with
        {
            AttemptElapsedMs = attemptSw.Elapsed.TotalMilliseconds,
            RawResultLength = result?.Length ?? 0
        };

        return (result, displayName, diagnostics);
    }

    // =========================================================================
    // LOCAL TRANSCRIPTION
    // =========================================================================

    /// <summary>
    /// Runs the local engine. Returns diagnostics like the cloud arm does — before,
    /// this arm returned none, so every local no-speech event (HYPERWHISPER-RM,
    /// -XR) reached Sentry with no engine timing and no result size.
    /// </summary>
    /// <remarks>
    /// <c>BackendNoSpeechDetected</c> and <c>EmptyTranscriptWithoutFlag</c> are left
    /// null on purpose. They are the two fields
    /// <c>TranscriptionDiagnosticsService.ClassifyNoSpeechDiagnostic</c> reads, and
    /// both already coalesce a null to false, so the classifier sees exactly what it
    /// saw before this change: the Sentry arm and fingerprint for a local no-speech
    /// event do not move, and the existing issues stay intact.
    /// </remarks>
    private async Task<(LocalEngineResult result, string provider, TranscriptionProviderDiagnostics? diagnostics)> TranscribeLocalAsync(
        string audioPath,
        string? language,
        IReadOnlyList<string>? vocabulary,
        ITranscriptionProvider? provider,
        CancellationToken cancellationToken)
    {
        // Validate local provider is provided and available
        if (provider == null)
        {
            LoggingService.Error(
                "TranscriptionOrchestrator: Local transcription requested with no provider instance");
            throw new InvalidOperationException(
                "ITranscriptionProvider must be provided for local transcription");
        }

        if (!provider.IsAvailable)
        {
            // Was a silent throw. The provider name says which engine reported
            // itself unloaded, which is the first thing a report of this needs.
            LoggingService.Error(
                $"TranscriptionOrchestrator: Local engine is not available (provider={provider.Name})");
            throw new TranscriptionException(
                TranscriptionErrorCode.ModelNotLoaded,
                "Local transcription model not loaded",
                "Local");
        }

        LoggingService.LogPerformanceMarker("TranscriptionOrchestrator", "Local transcription");

        var attemptSw = System.Diagnostics.Stopwatch.StartNew();
        // An engine with its own vocabulary pass (the Parakeet family, STEP 2b)
        // takes the vocabulary there, not in the decode, so it still gets none
        // here, exactly as before. Whisper gets it as its initial prompt (#1564).
        var result = provider is ILocalVocabularyCorrection local
            ? await local.TranscribeWithCorrectionAsync(audioPath, language, null, cancellationToken)
            : new LocalEngineResult(await provider.TranscribeAsync(audioPath, language, vocabulary, cancellationToken), null);
        attemptSw.Stop();

        // A local engine may expose its own record; take it when it does, so the
        // arm keeps working if one starts to.
        var reported = (provider as ITranscriptionDiagnosticsSource)?.LastDiagnostics;
        var diagnostics = (reported ?? new TranscriptionProviderDiagnostics(provider.Name)) with
        {
            AttemptSource = TranscriptionAttemptSource.LocalEngine,
            AttemptElapsedMs = attemptSw.Elapsed.TotalMilliseconds,
            RawResultLength = result.RawText?.Length ?? 0
        };

        return (result, provider.Name, diagnostics);
    }

    /// <summary>
    /// Runs the local engine's own vocabulary correction over its raw text, when
    /// it has one (<see cref="ILocalVocabularyCorrection"/>; the Parakeet family).
    /// Whisper and every other provider get <paramref name="rawText"/> back.
    /// A failure is logged and degrades to the raw text: a vocabulary pass must
    /// never fail a transcription that already succeeded.
    /// </summary>
    private static string ApplyLocalEngineVocabularyCorrection(string rawText, Func<string, string>? correctVocabulary)
    {
        if (correctVocabulary == null)
        {
            return rawText;
        }

        try
        {
            var corrected = correctVocabulary(rawText);
            return string.IsNullOrWhiteSpace(corrected) ? rawText : corrected;
        }
        catch (Exception ex)
        {
            LoggingService.Warn($"TranscriptionOrchestrator: Local vocabulary correction failed, using the raw text: {ex.Message}");
            return rawText;
        }
    }

    // =========================================================================
    // LOW MEMORY
    // Dictation's local LLM, through the shared post-processor. The Local API's
    // /post-process keeps its own copy (LocalApiLlmCache), freed separately.
    // =========================================================================

    /// <summary>True while the shared post-processor's local LLM holds its weights.</summary>
    public bool IsLocalLlmLoaded => !_disposed && _postProcessingService.IsLocalLlmLoaded;

    /// <summary><see cref="PostProcessingService.DownloadedLocalLlmPath"/>.</summary>
    internal string? DownloadedLocalLlmPath(Mode mode) =>
        _disposed ? null : _postProcessingService.DownloadedLocalLlmPath(mode);

    /// <summary>The file of the local LLM in memory, else null.</summary>
    internal string? LoadedLocalLlmPath => _disposed ? null : _postProcessingService.LoadedLocalLlmPath;

    /// <summary>Loads a local LLM before a dictation needs it.</summary>
    internal Task PreloadLocalLlmAsync(string modelPath) =>
        _disposed ? Task.CompletedTask : _postProcessingService.PreloadLocalLlmAsync(modelPath);

    /// <summary>True while that local LLM is loading or generating.</summary>
    public bool IsLocalLlmBusy => !_disposed && _postProcessingService.IsLocalLlmBusy;

    /// <summary>Frees that local LLM's weights if it is idle. Never waits.</summary>
    public ModelFreeOutcome TryUnloadLocalLlmIfIdle() =>
        _disposed ? ModelFreeOutcome.NotLoaded : _postProcessingService.TryUnloadLocalLlmIfIdle();

    // =========================================================================
    // DISPOSAL
    // =========================================================================

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        StopKeepalive();

        _postProcessingService.WarningOccurred -= OnPostProcessingWarning;
        _providerFactory.Dispose();
        _postProcessingService.Dispose();

        LoggingService.Info("TranscriptionOrchestrator: Disposed");
        GC.SuppressFinalize(this);
    }
}
