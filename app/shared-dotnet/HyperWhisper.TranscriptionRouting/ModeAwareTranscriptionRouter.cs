using HyperWhisper.Data.Entities;
using HyperWhisper.PortableApplication.Transcription;
using HyperWhisper.SharedCore;

namespace HyperWhisper.TranscriptionRouting;

public interface IBatchCloudTranscriptionClient
{
    Task<CloudTranscriptionResult> TranscribeAsync(
        CloudTranscriptionRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>Opens the connection to HyperWhisper Cloud early. True when the server answered.</summary>
    Task<bool> WarmUpAsync(bool force = false, CancellationToken cancellationToken = default) => Task.FromResult(false);
}

public sealed class SharedCoreBatchCloudClient(CloudTranscriptionService service) :
    IBatchCloudTranscriptionClient, IDisposable
{
    private readonly CloudTranscriptionService _service = service ?? throw new ArgumentNullException(nameof(service));
    public Task<CloudTranscriptionResult> TranscribeAsync(
        CloudTranscriptionRequest request,
        CancellationToken cancellationToken = default) =>
        _service.TranscribeAsync(request, cancellationToken);
    public Task<bool> WarmUpAsync(bool force = false, CancellationToken cancellationToken = default) =>
        _service.WarmUpAsync(LlmPostProcessing.DefaultHyperWhisperCloudBaseUrl, force, cancellationToken);
    public void Dispose() => _service.Dispose();
}

/// <summary>Routes one completed audio file using the selected persisted mode.</summary>
public sealed partial class ModeAwareTranscriptionRouter :
    IRecordedAudioTranscriber, ILocalEngineVocabularyCorrection, IDisposable
{
    private readonly IRecordedAudioTranscriber _whisper;
    private readonly IRecordedAudioTranscriber _parakeet;
    private readonly IBatchCloudTranscriptionClient _cloud;
    private readonly bool _ownsDependencies;

    public ModeAwareTranscriptionRouter(
        IRecordedAudioTranscriber whisper,
        IRecordedAudioTranscriber parakeet,
        IBatchCloudTranscriptionClient cloud,
        bool ownsDependencies = false)
    {
        _whisper = whisper ?? throw new ArgumentNullException(nameof(whisper));
        _parakeet = parakeet ?? throw new ArgumentNullException(nameof(parakeet));
        _cloud = cloud ?? throw new ArgumentNullException(nameof(cloud));
        _ownsDependencies = ownsDependencies;
    }

    public TranscriptionBackendCapability Capability => new(
        true,
        "Mode-selected transcription",
        "The selected transcription provider is validated when transcription starts.");

    public Task<PortableTranscriptionResult> TranscribeAsync(
        string audioPath,
        string? language,
        CancellationToken cancellationToken = default) =>
        _whisper.TranscribeAsync(audioPath, language, cancellationToken);

    public async Task<PortableTranscriptionResult> TranscribeAsync(
        string audioPath,
        TranscriptionWorkflowRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var mode = request.SelectedMode;
        if (!string.Equals(mode?.ProviderType, "cloud", StringComparison.OrdinalIgnoreCase))
        {
            // The engine's own text, untouched: TranscriptionWorkflow keeps it
            // as the raw transcript, then calls ApplyLocalVocabularyCorrection
            // below once, then runs the \b replacement pass once (issue #1622).
            var local = IsParakeet(mode) ? _parakeet : _whisper;
            return await local.TranscribeAsync(audioPath, request, cancellationToken)
                .ConfigureAwait(false);
        }

        // A Cloud mode with no stored provider runs on HyperWhisper Cloud — the shared rule
        // macOS and Windows read too (issue #1709). It used to fail here as "not supported".
        if (!TryMapProvider(SharedCoreBridge.EffectiveModeCloudProvider(mode!.CloudProvider), out var provider))
            return PortableTranscriptionResult.Failed(
                PortableTranscriptionErrorCode.InvalidRequest,
                "The selected cloud transcription provider is not supported.",
                "Cloud transcription");

        if (provider == CloudTranscriptionProvider.HyperWhisperCloud
            && SharedCoreBridge.CanonicalCloudSttTier(mode.CloudAccuracyTier) == "assemblyAI"
            && mode.CloudTranscriptionModel == "dictation-medical")
            return PortableTranscriptionResult.Failed(PortableTranscriptionErrorCode.InvalidRequest,
                "AssemblyAI Dictation does not support Medical Mode.", "AssemblyAI");
        var cloudRequest = BuildCloudRequest(audioPath, request, mode, provider);
        var result = await _cloud.TranscribeAsync(cloudRequest, cancellationToken).ConfigureAwait(false);
        var attribution = ProviderDisplayName(provider);
        if (result.IsSuccess && !string.IsNullOrWhiteSpace(result.Transcript!.Text))
        {
            var raw = string.IsNullOrWhiteSpace(result.Transcript.RawProvider)
                ? attribution
                : $"{attribution} · {result.Transcript.RawProvider}";
            return PortableTranscriptionResult.Success(result.Transcript.Text.Trim(), raw) with
            {
                DetectedLanguage = result.Transcript.DetectedLanguage,
                // HyperWhisper Cloud's own X-STT-Provider wording (transcribe-completion.ts).
                ServedByFallback = result.Transcript.RawProvider?.Contains("(fallback from ", StringComparison.Ordinal) == true,
                AnsweredBy = provider == CloudTranscriptionProvider.HyperWhisperCloud ? result.Transcript.RawProvider : null,
            };
        }

        var failure = result.Failure;
        // No speech is an answer with no text, as the local engines report it: the workflow
        // then says "No speech detected", not "Transcription failed" (#1742).
        if (failure?.Code == CloudTranscriptionErrorCode.NoSpeech)
            return PortableTranscriptionResult.Success(string.Empty, attribution) with
            {
                CreditsCharged = failure.CreditsCharged,
            };
        return PortableTranscriptionResult.Failed(
            MapCloudError(failure?.Code),
            failure?.Message ?? "The cloud provider returned no transcription.",
            attribution,
            CauseOf(failure?.Code, provider));
    }

    /// <summary>
    /// The on-device phonetic (Beider-Morse) vocabulary pass over the raw local
    /// engine text, for parakeet only (issue #283). It corrects a misheard token
    /// towards a spelling-hint row (a vocabulary row with NO replacement); the
    /// core skips every row that carries a replacement, so it never applies a
    /// swap. macOS runs it for Parakeet and Nemotron and NOT for Qwen3-ASR or
    /// Apple Speech; whisper.cpp is this head's equivalent of the latter, so it
    /// is gated the same way. A cloud transcription never sees it.
    ///
    /// <see cref="TranscribeAsync(string, TranscriptionWorkflowRequest, CancellationToken)"/>
    /// returns the engine's text untouched. <c>TranscriptionWorkflow</c> calls
    /// this once, AFTER it has kept that text as the raw transcript (the History
    /// row's <c>TranscribedText</c>), and <c>SpeechOutputProcessor</c> then runs
    /// its <c>\b</c>-anchored replacement pass once over the result.
    ///
    /// There used to be a second local pass here, for every local engine: the
    /// unanchored, diacritic-insensitive <c>ApplySubstringVocabulary</c>, a copy
    /// of the macOS providers' shape. It is gone (issue #1622, Ray's decision of
    /// 2026-10-09, as Windows #1596). It matched inside words ("art" -> "ART"
    /// turned "quarterly" into "quARTerly"), and the \b pass then applied every
    /// replacement row a second time ("fox" -> "fox terrier" gave
    /// "fox terrier terrier"). Replacement rows are now applied by the \b pass
    /// alone, whole words only, as on Whisper.
    /// </summary>
    public string ApplyLocalVocabularyCorrection(string rawText, TranscriptionWorkflowRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var mode = request.SelectedMode;
        if (string.IsNullOrEmpty(rawText)
            || string.Equals(mode?.ProviderType, "cloud", StringComparison.OrdinalIgnoreCase)
            || !IsParakeet(mode))
            return rawText;

        var entries = BuildVocabularyEntries(request);
        return entries.Count == 0
            ? rawText
            : SharedCoreBridge.ApplyPhoneticVocabulary(rawText, entries).Text;
    }

    private static bool IsParakeet(Mode? mode) =>
        string.Equals(mode?.LocalEngine, "parakeet", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Rebuild the whole vocabulary rows — word plus its optional replacement —
    /// from the two lists the request already carries.
    ///
    /// <c>Vocabulary</c> is every word in list order; <c>VocabularyReplacements</c>
    /// is the subset that has a replacement. macOS and Windows hand the core
    /// whole rows because they read them straight out of Core Data / EF; this
    /// head reassembles the same shape rather than growing a third field that
    /// could go stale against the two above.
    ///
    /// A duplicate word keeps its LAST replacement, matching the dictionary
    /// build rather than throwing on it — legacy rows can carry duplicates.
    ///
    /// <c>ModeVocabularyReplacements</c> is deliberately NOT folded in. macOS
    /// and Windows run both local passes over the GLOBAL vocabulary only, and
    /// this head passes an empty mode list anyway; merging it here would invent
    /// a precedence rule neither platform has.
    /// </summary>
    private static List<PortableVocabularyEntry> BuildVocabularyEntries(
        TranscriptionWorkflowRequest request)
    {
        var words = request.Vocabulary ?? [];
        if (words.Count == 0) return [];

        var replacements = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in request.VocabularyReplacements ?? [])
        {
            if (entry is null || string.IsNullOrWhiteSpace(entry.Word)) continue;
            replacements[entry.Word] = entry.Replacement;
        }

        return [.. words
            .Where(word => !string.IsNullOrWhiteSpace(word))
            .Select(word => new PortableVocabularyEntry(
                word,
                replacements.TryGetValue(word, out var replacement) ? replacement : null))];
    }

    public static CloudTranscriptionRequest BuildCloudRequest(
        string audioPath,
        TranscriptionWorkflowRequest request,
        Mode mode,
        CloudTranscriptionProvider provider)
    {
        var language = NormalizeLanguage(request.Language ?? mode.Language);
        var model = BodyModel(provider, mode.CloudTranscriptionModel);
        // The shared core owns sanitize -> drop-empty -> case-insensitive dedupe.
        // The 1000-term cap is this route's own budget and stays here.
        var vocabulary = SharedCoreBridge.NormalizeVocabularyTerms(
            [.. (request.Vocabulary ?? []), .. (mode.CustomVocabulary ?? [])],
            1000);

        if (provider != CloudTranscriptionProvider.HyperWhisperCloud)
            return new(provider, audioPath, model, language, vocabulary,
                provider == CloudTranscriptionProvider.Gemini ? Normalize(mode.GeminiCustomPrompt) : null,
                // `Model` is what a BYOK adapter puts in its own request body. It
                // is NOT what the HW-Cloud-routed providers send: their wire model
                // is `X-STT-Model`, which hw-net builds from `routed_model` alone
                // (`azure_mai::build_transcribe_request` → `hyperwhisper_cloud::
                // build_routed_request`). Leaving it null let the backend pick its
                // own default, so a mode pinned to `mai-transcribe-1.5` ran — and
                // billed — as `mai-transcribe-2`. See RoutedModelFor.
                RoutedModel: RoutedModelFor(provider, mode.CloudTranscriptionModel),
                RecordingId: request.RecordingId);

        var tier = SharedCoreBridge.CanonicalCloudSttTier(mode.CloudAccuracyTier);
        var routedModel = RoutedHyperWhisperCloudModel(mode.CloudAccuracyTier, mode.CloudTranscriptionModel);
        return new(
            provider,
            audioPath,
            string.Empty,
            language,
            vocabulary,
            // HyperWhisper Cloud is the one provider whose host is ours, so the Rust builder has no
            // default to fall back on: `hyperwhisper_cloud.rs` rejects an empty base_url with
            // BadRequest{status:0} before any I/O. Leaving it null made every Cloud transcription on
            // the only head that routes through here — Linux — fail with `workflow.invalidrequest`,
            // and all six seeded modes are Cloud modes, so a default install could never transcribe.
            // The same property already carries the DEBUG/staging split both native heads use.
            BaseUrl: HyperWhisper.SharedCore.LlmPostProcessing.DefaultHyperWhisperCloudBaseUrl,
            RoutedProvider: SharedCoreBridge.CloudSttProvider(tier) ?? "deepgram",
            RoutedModel: routedModel,
            RoutedDomain: NormalizeDomain(mode.CloudTranscriptionDomain),
            RecordingId: request.RecordingId);
    }

    public static bool TryMapProvider(string? value, out CloudTranscriptionProvider provider)
    {
        provider = value?.Trim().ToLowerInvariant() switch
        {
            "openai" => CloudTranscriptionProvider.OpenAi,
            "groq" => CloudTranscriptionProvider.Groq,
            "elevenlabs" => CloudTranscriptionProvider.ElevenLabs,
            "mistral" => CloudTranscriptionProvider.Mistral,
            "grok" => CloudTranscriptionProvider.Grok,
            "deepgram" => CloudTranscriptionProvider.Deepgram,
            "assemblyai" => CloudTranscriptionProvider.AssemblyAi,
            "soniox" => CloudTranscriptionProvider.Soniox,
            "gemini" => CloudTranscriptionProvider.Gemini,
            "geminitranscribe" or "gemini-transcribe" => CloudTranscriptionProvider.GeminiTranscribe,
            "microsoftazurespeech" or "azure-mai" => CloudTranscriptionProvider.AzureMai,
            "googlespeech" or "google-chirp" => CloudTranscriptionProvider.GoogleChirp,
            "hyperwhisper" => CloudTranscriptionProvider.HyperWhisperCloud,
            "meta" => CloudTranscriptionProvider.Meta,
            _ => default,
        };
        return value?.Trim().ToLowerInvariant() is
            "openai" or "groq" or "elevenlabs" or "mistral" or "grok" or "deepgram"
            or "assemblyai" or "soniox" or "gemini" or "geminitranscribe"
            or "gemini-transcribe" or "microsoftazurespeech"
            or "azure-mai" or "googlespeech" or "google-chirp" or "hyperwhisper" or "meta";
    }

    public void Dispose()
    {
        if (!_ownsDependencies) return;
        if (_whisper is IDisposable whisper) whisper.Dispose();
        if (_parakeet is IDisposable parakeet) parakeet.Dispose();
        if (_cloud is IDisposable cloud) cloud.Dispose();
    }

    private static string? Normalize(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    private static string? NormalizeLanguage(string? value) =>
        string.IsNullOrWhiteSpace(value) || string.Equals(value.Trim(), "auto", StringComparison.OrdinalIgnoreCase)
            ? null : value.Trim();
    private static string? NormalizeDomain(string? value) =>
        string.Equals(value?.Trim(), "medical", StringComparison.OrdinalIgnoreCase) ? "medical" : null;

    /// <summary>
    /// The <c>X-STT-Model</c> value for a provider that has NO direct vendor
    /// route and always terminates at the HyperWhisper Cloud <c>/transcribe</c>
    /// proxy. Null for every BYOK provider, whose model travels in its own
    /// request body instead — those keep today's behaviour exactly.
    ///
    /// Azure MAI is the reachable case: <c>TryMapProvider</c> accepts a mode
    /// carrying <c>cloudProvider = "microsoftazurespeech"</c> (the Linux Modes
    /// screen is a free-text field, and a backup restore or Local API write can
    /// set it on any head), and both MAI models are served by the same proxy.
    /// Without a routed model the backend applies its own default, so picking
    /// 1.5 silently ran v2 — a different transcribeStyle and a different price.
    ///
    /// Validation mirrors the HyperWhisper Cloud branch below: a model that is
    /// not a pre-recorded model of this provider's catalog entry (a stale id, a
    /// BYOK id left in the shared field, a live-only id) falls back to the
    /// entry's default rather than being forwarded into a backend 400.
    ///
    /// GoogleChirp is the one other provider routed this way and it has the
    /// same gap, but NOT the same fix: catalog v8 retired its `googleChirp3`
    /// entry, so there is no model list to validate against and no default to
    /// fall back to (see <see cref="CatalogTier"/>). Left as-is deliberately.
    /// </summary>
    private static string? RoutedModelFor(CloudTranscriptionProvider provider, string? storedModel)
    {
        if (provider != CloudTranscriptionProvider.AzureMai) return null;

        var tier = CatalogTier(provider);
        var trimmed = storedModel?.Trim();
        return !string.IsNullOrEmpty(trimmed)
            && SharedCoreBridge.CloudSttContainsDictationModel(tier, trimmed)
                ? trimmed
                : SharedCoreBridge.CloudSttDefaultModel(tier);
    }

    /// <summary>
    /// The <c>X-STT-Model</c> value HyperWhisper Cloud dispatches a PRE-RECORDED
    /// request on, for a mode's stored accuracy tier and model.
    /// </summary>
    /// <remarks>
    /// Dictation is the pre-recorded route, so a live-only model id falls back to
    /// the tier default instead of being forwarded. There is no picker filtering
    /// it out on Linux — the model box is a bare text field — so a mode carrying
    /// <c>gemini-3.5-transcribe-live</c> would otherwise POST it and take an HTTP
    /// 400 on every dictation. The same fallback heals a blank field, an id left
    /// behind by a BYOK provider, and an id that belongs to a DIFFERENT tier.
    ///
    /// Empty (or null, when the catalog has no default) means "omit the header"
    /// and let the backend apply the provider default — which is a real answer
    /// for a single-model tier, not a failure to resolve.
    /// </remarks>
    private static string? RoutedHyperWhisperCloudModel(string? accuracyTier, string? storedModel)
    {
        var tier = SharedCoreBridge.CanonicalCloudSttTier(accuracyTier);
        return !string.IsNullOrWhiteSpace(storedModel)
            && SharedCoreBridge.CloudSttContainsDictationModel(tier, storedModel)
                ? storedModel
                : SharedCoreBridge.CloudSttDefaultModel(tier);
    }

    /// <summary>
    /// The model a BYOK adapter puts in its own request body. Soniox resolves
    /// retired ids before sending. Blank ids use the provider's catalog default.
    /// </summary>
    private static string BodyModel(CloudTranscriptionProvider provider, string? storedModel)
    {
        if (string.IsNullOrWhiteSpace(storedModel)) return DefaultModel(provider);
        var model = storedModel.Trim();
        return provider == CloudTranscriptionProvider.Soniox
            ? SharedCoreBridge.ResolveCloudSttModelAlias(model, ProviderIdentifier(provider))
            : model;
    }

    /// <summary>
    /// The model id that will ACTUALLY transcribe a request routed to
    /// <paramref name="provider"/> with these stored mode fields — the same
    /// value <see cref="BuildCloudRequest"/> puts on the wire, by construction.
    /// </summary>
    /// <remarks>
    /// This exists so the Local API's <c>model</c> response field can be the
    /// dispatched model rather than a second opinion about it (issue #533).
    /// <c>/transcribe</c> used to project <c>mode.CloudTranscriptionModel</c>
    /// raw, which is the ordinary UNSET state for a HyperWhisper Cloud mode —
    /// that provider chooses by accuracy tier — so the endpoint answered
    /// <c>model: ""</c> for a run that really did dispatch, say, Scribe v2.
    ///
    /// Resolving HERE rather than where a transient mode is built is deliberate,
    /// for the reason Windows records in <c>TranscribeEndpoints.ModelLabel</c>:
    /// the engine-applying step runs only when the request carries an
    /// <c>engine</c>, so a fix planted there leaves a bare <c>mode_id</c>
    /// request still reporting an empty string, and the two request forms go on
    /// disagreeing about the same Mode.
    ///
    /// The three arms mirror <see cref="BuildCloudRequest"/> exactly:
    /// HyperWhisper Cloud dispatches on <c>routed_model</c>, Azure MAI is the
    /// one BYOK-named provider that also terminates at our proxy and so carries
    /// a routed model, and everything else sends <see cref="BodyModel"/> in its
    /// own request body.
    /// </remarks>
    public static string DispatchedCloudModelId(
        CloudTranscriptionProvider provider,
        string? accuracyTier,
        string? storedModel)
    {
        if (provider == CloudTranscriptionProvider.HyperWhisperCloud)
            return RoutedHyperWhisperCloudModel(accuracyTier, storedModel) ?? string.Empty;
        return RoutedModelFor(provider, storedModel) ?? BodyModel(provider, storedModel);
    }

    /// <summary>
    /// The default to store for this provider. HyperWhisper Cloud leaves it
    /// empty and resolves the actual request model from the accuracy tier.
    /// </summary>
    /// <remarks>
    /// Public so the Local API's engine-override step can drop a model that
    /// belongs to ANOTHER vendor and land on this provider's own default rather
    /// than inventing a second opinion about it (issue #566).
    /// </remarks>
    public static string DefaultCloudModelId(CloudTranscriptionProvider provider) =>
        DefaultModel(provider);

    /// <summary>
    /// The persisted <c>cloudProvider</c> identifier for a routed provider: the
    /// spelling a <c>Mode</c> carries in that column, and the scope key the
    /// shared alias table reads.
    /// </summary>
    /// <remarks>
    /// This head had no such map, which is the reason issue #566 could not be
    /// fixed inside #565: <c>CloudProviderDescriptor</c>'s second field is the
    /// catalog TIER id (<c>deepgramNova3</c>), and <see cref="CatalogTier"/> is
    /// the same namespace again — neither is the provider key
    /// <c>cloud_stt_resolve_model_alias</c> wants. <see cref="TryMapProvider"/>
    /// is the inverse of this map and accepts strictly more spellings, including
    /// the two catalog <c>sttProvider</c> keys (<c>azure-mai</c>,
    /// <c>gemini-transcribe</c>) that no head persists.
    ///
    /// Mirrors Windows <c>CloudTranscriptionProviderExtensions.GetIdentifier</c>
    /// verbatim, camelCase included, so one model id resolves to one alias on
    /// both heads. The core lowercases the identifier before matching, so the
    /// casing costs nothing there and keeps the two tables textually comparable.
    /// </remarks>
    public static string ProviderIdentifier(CloudTranscriptionProvider provider) =>
        CloudTranscriptionProviderIdentifiers.Of(provider);

    /// <summary>
    /// Whether <paramref name="modelId"/> is really one of
    /// <paramref name="provider"/>'s own models, resolving legacy aliases first.
    /// </summary>
    /// <remarks>
    /// The membership half of the Local API's foreign-model guard (issue #566),
    /// and the portable equivalent of Windows
    /// <c>CloudTranscriptionModels.GetById(id, provider) != null</c> and macOS
    /// <c>CloudTranscriptionModels.model(withId:provider:) != nil</c>. Both of
    /// those apply the alias table before the lookup, and so does this: a raw
    /// catalog scan judges AssemblyAI <c>universal</c> foreign and replaces it
    /// with a different-priced model, which for a BYOK provider changes what
    /// RUNS.
    ///
    /// A live-only id is deliberately still a member. This answers "whose model
    /// is it", not "can this route serve it" — the pre-recorded question is
    /// <see cref="SharedCoreBridge.CloudSttContainsDictationModel"/>, which
    /// <see cref="RoutedModelFor"/> and <see cref="RoutedHyperWhisperCloudModel"/>
    /// apply to the two PROXY-routed providers afterwards. A BYOK provider gets
    /// no such second pass: <see cref="BodyModel"/> forwards its stored id
    /// verbatim, so a mode saved with <c>gpt-live-transcribe</c> still posts a
    /// live-only model to the pre-recorded route. That gap predates this method
    /// and is unchanged by it — widening the membership test to close it would
    /// silently rewrite a model the user chose, which is the opposite of what a
    /// foreign-model guard is for.
    ///
    /// GoogleChirp is answered from its pinned default rather than the catalog:
    /// v8 retired the <c>googleChirp3</c> entry, and <see cref="CatalogTier"/>'s
    /// fallback arm is <c>deepgramNova3</c>, so a catalog lookup would report
    /// Deepgram's models as Google's.
    /// </remarks>
    public static bool CloudModelBelongsToProvider(
        CloudTranscriptionProvider provider,
        string? modelId)
    {
        var trimmed = modelId?.Trim();
        if (string.IsNullOrEmpty(trimmed)) return false;
        if (provider == CloudTranscriptionProvider.GoogleChirp)
            return string.Equals(trimmed, DefaultModel(provider), StringComparison.OrdinalIgnoreCase);
        return SharedCoreBridge.CloudSttContainsModelResolvingAlias(
                CatalogTier(provider), trimmed, ProviderIdentifier(provider))
            // A model that runs on the user's own key only (Scribe v3) has no cloud tier row.
            || SharedCoreBridge.SharedModelsListVoiceModel(ProviderIdentifier(provider), trimmed);
    }

    private static string DefaultModel(CloudTranscriptionProvider provider) => provider switch
    {
        // Chirp 3 lost its catalog entry in v8 (geminiTranscribe took Google's
        // tier slot) but the standalone BYOK provider stays, so its default has
        // to be pinned here — a catalog lookup on the dead id returns null and
        // we would post a request with an empty model.
        CloudTranscriptionProvider.GoogleChirp => "chirp_3",
        CloudTranscriptionProvider.HyperWhisperCloud => string.Empty,
        _ => SharedCoreBridge.CloudSttDefaultModel(CatalogTier(provider)) ?? string.Empty,
    };

    private static string CatalogTier(CloudTranscriptionProvider provider) => provider switch
    {
        CloudTranscriptionProvider.OpenAi => "openaiWhisper",
        CloudTranscriptionProvider.Groq => "groqWhisper",
        CloudTranscriptionProvider.ElevenLabs => "elevenLabsScribeV2",
        CloudTranscriptionProvider.Mistral => "mistralVoxtral",
        CloudTranscriptionProvider.Grok => "grokStt",
        CloudTranscriptionProvider.Deepgram => "deepgramNova3",
        CloudTranscriptionProvider.AssemblyAi => "assemblyAI",
        CloudTranscriptionProvider.Soniox => "soniox",
        CloudTranscriptionProvider.Gemini => "gemini",
        CloudTranscriptionProvider.AzureMai => "azureMaiTranscribe",
        CloudTranscriptionProvider.GeminiTranscribe => "geminiTranscribe",
        CloudTranscriptionProvider.Meta => "metaMuse",
        // GoogleChirp is deliberately absent: catalog v8 retired `googleChirp3`,
        // so it has no entry to look up. `DefaultModel` pins its model directly.
        CloudTranscriptionProvider.HyperWhisperCloud => "deepgramNova3",
        _ => "deepgramNova3",
    };

    private static string ProviderDisplayName(CloudTranscriptionProvider provider) =>
        CloudTranscriptionService.Providers.First(item => item.Provider == provider).DisplayName;

    private static PortableTranscriptionFailureCause CauseOf(
        CloudTranscriptionErrorCode? code, CloudTranscriptionProvider provider) => code switch
    {
        CloudTranscriptionErrorCode.CloudAccountRequired => PortableTranscriptionFailureCause.CloudAccount,
        CloudTranscriptionErrorCode.Unauthorized or CloudTranscriptionErrorCode.QuotaExceeded =>
            provider == CloudTranscriptionProvider.HyperWhisperCloud
                ? PortableTranscriptionFailureCause.CloudAccount : PortableTranscriptionFailureCause.ApiKey,
        _ => PortableTranscriptionFailureCause.None,
    };

    private static PortableTranscriptionErrorCode MapCloudError(CloudTranscriptionErrorCode? code) => code switch
    {
        CloudTranscriptionErrorCode.Cancelled => PortableTranscriptionErrorCode.Cancelled,
        CloudTranscriptionErrorCode.InvalidRequest or CloudTranscriptionErrorCode.FileTooLarge
            or CloudTranscriptionErrorCode.Unsupported => PortableTranscriptionErrorCode.InvalidRequest,
        CloudTranscriptionErrorCode.Unauthorized => PortableTranscriptionErrorCode.BackendUnavailable,
        CloudTranscriptionErrorCode.CloudAccountRequired => PortableTranscriptionErrorCode.CloudAccountRequired,
        _ => PortableTranscriptionErrorCode.TranscriptionFailed,
    };
}
