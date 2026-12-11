using System.Net;
using HyperWhisper.Localization;
using HyperWhisper.Models;
using HyperWhisper.Utilities;

namespace HyperWhisper.Services;

public sealed class ModelLibraryManager
{
    private readonly WhisperModelService _whisper;
    private readonly ParakeetModelService _parakeet;
    private readonly LocalLlmModelService _localLlm;
    private readonly ApiKeyService _apiKeys;
    private readonly CloudProviderHealthService _health;

    public ModelLibraryManager(
        WhisperModelService whisper,
        ParakeetModelService parakeet,
        LocalLlmModelService localLlm,
        ApiKeyService apiKeys,
        CloudProviderHealthService health)
    {
        _whisper = whisper;
        _parakeet = parakeet;
        _localLlm = localLlm;
        _apiKeys = apiKeys;
        _health = health;
    }

    /// <summary>
    /// Builds the library rows. <paramref name="keys"/> is a key-presence
    /// snapshot from <see cref="ReadKeyPresence"/>; with none, this reads
    /// Credential Manager itself, so a UI-thread caller passes one (#2385).
    /// </summary>
    public List<LibraryModel> Rebuild(ApiKeyPresence? keys = null)
    {
        keys ??= ReadKeyPresence();

        var voiceRows = new List<LibraryModel>();
        voiceRows.AddRange(BuildCloudTranscriptionRows(keys));
        voiceRows.AddRange(BuildWhisperRows());
        voiceRows.AddRange(BuildParakeetRows());

        var postRows = BuildPostProcessingRows(keys).ToList();

        var rows = new List<LibraryModel>();
        rows.AddRange(RecommendedSort(voiceRows));
        rows.AddRange(RecommendedSort(postRows));
        rows.AddRange(BuildLocalLlmRows());

        rows.AddRange(BuildCustomEndpointRows());

        return rows;
    }

    /// <summary>
    /// Reads which keyed providers have a stored API key. Every lookup is a
    /// Credential Manager read (~20-30 ms for the whole set on the dev box),
    /// so the Model Library page calls this off the UI thread (#2385).
    /// </summary>
    public ApiKeyPresence ReadKeyPresence()
    {
        // A cloud provider reads the shared key map (issue #1220): the paired
        // post-processing key, else its own slot. A keyed provider with no slot
        // in GetTranscriptionApiKeyType() reads as "not configured". Providers
        // that route through HW Cloud take no key and are never looked up.
        var cloud = Enum.GetValues<CloudTranscriptionProvider>()
            .Where(p => p.RequiresApiKey() && _apiKeys.HasApiKey(p));
        var post = Enum.GetValues<PostProcessingProvider>()
            .Where(p => p.RequiresApiKey() && _apiKeys.HasApiKey(p));
        return new ApiKeyPresence(cloud, post);
    }

    private static List<LibraryModel> RecommendedSort(IEnumerable<LibraryModel> models)
        => models
            .OrderByDescending(m => m.Speed + m.Accuracy)
            .ThenByDescending(m => m.Accuracy)
            .ThenByDescending(m => m.Speed)
            .ToList();

    private IEnumerable<LibraryModel> BuildCloudTranscriptionRows(ApiKeyPresence keys)
    {
        foreach (var model in CloudTranscriptionModels.All.Where(m => m.IsAvailable))
        {
            var providerKey = SharedModelsCatalog.CatalogKey(model.Provider);
            var lang = SharedModelsCatalog.GetLanguageSupport(providerKey, CatalogKind.Voice, model.Id);
            yield return new LibraryModel
            {
                Id = $"cloud-tx-{model.Provider.GetIdentifier()}-{model.Id}",
                DisplayName = model.DisplayName,
                ProviderName = model.Provider.GetDisplayName(),
                ProviderAssetName = CloudProviderAssetName(model.Provider),
                Kind = LibraryModelKind.Voice,
                LocationKind = LibraryModelLocationKind.Cloud,
                StatusKind = StatusForCloud(model.Provider, keys, out var message),
                StatusMessage = message,
                Source = LibraryModelSource.CloudTranscription,
                Speed = CloudSpeed(model.Id),
                Accuracy = CloudAccuracy(model.Id),
                Detail = model.Description,
                SupportsCustomVocabulary = SharedModelsCatalog.SupportsCustomVocabulary(providerKey, CatalogKind.Voice, model.Id),
                AvailableViaHyperWhisperCloud = SharedModelsCatalog.AvailableViaHyperWhisperCloud(providerKey, CatalogKind.Voice, model.Id),
                SupportedLanguages = lang.Codes.ToArray(),
                SupportsAllLanguages = lang.SupportsAll,
                IsHyperWhisperProvider = model.Provider == CloudTranscriptionProvider.HyperWhisperCloud,
                Payload = model
            };
        }
    }

    private IEnumerable<LibraryModel> BuildWhisperRows()
    {
        var vocab = SharedModelsCatalog.SupportsCustomVocabulary(SharedModelsCatalog.LocalWhisperKey, CatalogKind.Voice, "*");
        var cloud = SharedModelsCatalog.AvailableViaHyperWhisperCloud(SharedModelsCatalog.LocalWhisperKey, CatalogKind.Voice, "*");
        foreach (var model in WhisperModelInfo.AllModels)
        {
            var installed = _whisper.IsModelDownloaded(model);
            var unsupportedReason = PlatformHelper.SupportsWhisperTranscription ? null : WhisperUnsupportedReason();
            var status = OfflineStatus(installed, unsupportedReason);
            yield return new LibraryModel
            {
                Id = $"whisper-{model.Type}",
                DisplayName = model.DisplayName.Replace(" (English)", "", StringComparison.Ordinal),
                ProviderName = "Whisper",
                ProviderAssetName = "providerLocalWhisper",
                Kind = LibraryModelKind.Voice,
                LocationKind = LibraryModelLocationKind.Offline,
                StatusKind = status,
                StatusMessage = unsupportedReason != null ? UnsupportedArchitectureMessage() : null,
                Source = LibraryModelSource.Whisper,
                SizeDescription = model.Size,
                Speed = WhisperSpeed(model.Type),
                Accuracy = WhisperAccuracy(model.Type),
                Tag = model.IsEnglishOnly ? "EN" : null,
                Detail = $"Requires {model.RecommendedVramDisplay} VRAM",
                DetailToolTip = unsupportedReason ?? $"Requires {model.RecommendedVramDisplay} VRAM",
                SupportsCustomVocabulary = vocab,
                AvailableViaHyperWhisperCloud = cloud,
                // Multilingual Whisper covers the full base language set; the
                // `.en` variants are English-only.
                SupportedLanguages = model.IsEnglishOnly ? new[] { "en" } : Array.Empty<string>(),
                SupportsAllLanguages = !model.IsEnglishOnly,
                Payload = model
            };
        }
    }

    private IEnumerable<LibraryModel> BuildParakeetRows()
    {
        var vocab = SharedModelsCatalog.SupportsCustomVocabulary(SharedModelsCatalog.ParakeetKey, CatalogKind.Voice, "*");
        var cloud = SharedModelsCatalog.AvailableViaHyperWhisperCloud(SharedModelsCatalog.ParakeetKey, CatalogKind.Voice, "*");
        foreach (var model in ParakeetModelInfo.AllModels)
        {
            var installed = _parakeet.IsModelDownloaded(model);
            var unsupportedReason = !PlatformHelper.SupportsParakeetTranscription ? ParakeetUnsupportedReason()
                : model.IsSupportedByEngine(ParakeetModelInfo.PackagedSherpaVersion) ? null
                : EngineTooOldReason(model);
            var status = OfflineStatus(installed, unsupportedReason);
            var rating = ParakeetRatings.TryGetValue(model.Id, out var r) ? r : (speed: 5, accuracy: 3);
            // Parakeet v2 is English-only; v3 carries an explicit 25-language set
            // (base-normalized to match the filter's base codes).
            var parakeetLangs = model.IsEnglishOnly
                ? new[] { "en" }
                : LibraryLanguageFilter.BaseCodes(model.SupportedLanguages).ToArray();
            yield return new LibraryModel
            {
                Id = $"parakeet-{model.Id}",
                DisplayName = model.DisplayName.Replace(" (English)", "", StringComparison.Ordinal)
                    .Replace(" (Multilingual)", "", StringComparison.Ordinal),
                ProviderName = model.ProviderDisplayName,
                ProviderAssetName = model.ProviderAssetName,
                Kind = LibraryModelKind.Voice,
                LocationKind = LibraryModelLocationKind.Offline,
                StatusKind = status,
                StatusMessage = unsupportedReason == null ? null
                    : PlatformHelper.SupportsParakeetTranscription ? "Unavailable in this build"
                    : UnsupportedArchitectureMessage(),
                Source = LibraryModelSource.Parakeet,
                SizeDescription = model.Size,
                Speed = rating.speed,
                Accuracy = rating.accuracy,
                Tag = model.IsEnglishOnly ? "EN" : "Multilingual",
                Detail = string.Join(", ", model.SupportedLanguages.Take(8)) + (model.SupportedLanguages.Length > 8 ? "..." : ""),
                DetailToolTip = unsupportedReason,
                SupportsCustomVocabulary = vocab,
                AvailableViaHyperWhisperCloud = cloud,
                SupportedLanguages = parakeetLangs,
                SupportsAllLanguages = false,
                Payload = model
            };
        }
    }

    private IEnumerable<LibraryModel> BuildPostProcessingRows(ApiKeyPresence keys)
    {
        foreach (var model in LanguageModelInfo.AvailableModels.Where(m => m.Provider != PostProcessingProvider.LocalLlm))
        {
            var providerKey = SharedModelsCatalog.CatalogKey(model.Provider);
            yield return new LibraryModel
            {
                Id = $"pp-{model.Provider.ToStringValue()}-{model.Id}",
                DisplayName = model.DisplayName,
                ProviderName = model.Provider.ToDisplayName(),
                ProviderAssetName = ProviderAssetName(model.Provider),
                Kind = LibraryModelKind.Text,
                LocationKind = LibraryModelLocationKind.Cloud,
                StatusKind = StatusForPostProcessing(model.Provider, keys, out var message),
                StatusMessage = message,
                Source = LibraryModelSource.PostProcessing,
                Speed = PostSpeed(model.Id),
                Accuracy = PostAccuracy(model.Id),
                Detail = model.Description,
                SupportsCustomVocabulary = SharedModelsCatalog.SupportsCustomVocabulary(providerKey, CatalogKind.Text, model.Id),
                AvailableViaHyperWhisperCloud = SharedModelsCatalog.AvailableViaHyperWhisperCloud(providerKey, CatalogKind.Text, model.Id),
                IsHyperWhisperProvider = model.Provider == PostProcessingProvider.HyperWhisperCloud,
                Payload = model
            };
        }
    }

    private IEnumerable<LibraryModel> BuildLocalLlmRows()
    {
        var vocab = SharedModelsCatalog.SupportsCustomVocabulary(SharedModelsCatalog.LocalLlmKey, CatalogKind.Text, "*");
        var cloud = SharedModelsCatalog.AvailableViaHyperWhisperCloud(SharedModelsCatalog.LocalLlmKey, CatalogKind.Text, "*");
        foreach (var model in LocalLlmModelInfo.AllModels)
        {
            var installed = _localLlm.IsModelDownloaded(model);
            var unsupportedReason = PlatformHelper.SupportsLocalLlmPostProcessing ? null : LocalLlmUnsupportedReason();
            var status = OfflineStatus(installed, unsupportedReason);
            // Per-model, pin-aware plan: a backend that previously crashed the
            // process for this model is excluded, so the badge never claims an
            // offload the load path would refuse.
            var runtimePlan = LocalLlmGpuHelper.GetRuntimePlan(_localLlm.GetModelPath(model));
            var runtimeGuidance = BuildLocalLlmRuntimeGuidance(runtimePlan);
            var offloads = runtimePlan.Backend != LocalLlmBackend.None;
            var detail = $"{model.Size} - Requires {model.RecommendedVramDisplay} VRAM - Runtime: {runtimePlan.BackendSummary}";
            yield return new LibraryModel
            {
                Id = $"local-llm-{model.Id}",
                DisplayName = model.DisplayName.Replace(" (Recommended)", "", StringComparison.Ordinal),
                ProviderName = "Local LLM",
                ProviderAssetName = "providerLocalLLM",
                Kind = LibraryModelKind.Text,
                LocationKind = LibraryModelLocationKind.Offline,
                StatusKind = status,
                StatusMessage = unsupportedReason != null ? UnsupportedArchitectureMessage() : null,
                Source = LibraryModelSource.LocalLlm,
                SizeDescription = model.Size,
                Speed = 3,
                Accuracy = model.IsRecommended ? 4 : 3,
                // "Recommended" implies GPU offload; on CPU-fallback machines the
                // recommendation would be misleading (~29 s for a 5 s clip), so
                // hide it when the plan cannot offload.
                Tag = model.IsRecommended && offloads ? "Recommended" : null,
                RuntimeBadge = unsupportedReason == null
                    ? runtimePlan.Backend switch
                    {
                        LocalLlmBackend.Cuda => "GPU · CUDA",
                        LocalLlmBackend.Vulkan => "GPU · Vulkan",
                        _ => "CPU"
                    }
                    : null,
                Detail = detail,
                DetailToolTip = unsupportedReason != null
                    ? $"{model.Description} {unsupportedReason}"
                    : $"{model.Description} Requires {model.RecommendedVramDisplay} VRAM. {runtimeGuidance}",
                SupportsCustomVocabulary = vocab,
                AvailableViaHyperWhisperCloud = cloud,
                Payload = model
            };
        }
    }

    private static string UnsupportedArchitectureMessage()
        => $"Unavailable on {FormatArchitectureName()}";

    private static LibraryModelStatusKind OfflineStatus(bool installed, string? unsupportedReason)
    {
        if (unsupportedReason != null) return LibraryModelStatusKind.Error;
        return installed ? LibraryModelStatusKind.Enabled : LibraryModelStatusKind.Downloadable;
    }

    private static string WhisperUnsupportedReason()
        => PlatformHelper.IsArm64
            ? $"Unavailable on {FormatArchitectureName()}: Whisper.net local transcription on Windows ARM64 requires Windows 11 or Windows Server 2022 or newer."
            : $"Unavailable on {FormatArchitectureName()}: this build does not include a compatible Whisper runtime for this architecture.";

    private static string ParakeetUnsupportedReason()
        => $"Unavailable on {FormatArchitectureName()}: this build does not include a native {FormatArchitectureName()} sherpa-onnx engine daemon for Parakeet, Qwen3 ASR, and Nemotron.";

    private static string EngineTooOldReason(ParakeetModelInfo model)
        => $"Unavailable in this build: {model.DisplayName} needs sherpa-onnx {ParakeetModelInfo.MinimumCohereSherpaVersion} or newer in the bundled engine daemon.";

    private static string LocalLlmUnsupportedReason()
        => $"Unavailable on {FormatArchitectureName()}: this build does not include a compatible local-LLM runtime for this architecture.";

    private static string FormatArchitectureName()
        => PlatformHelper.ArchitectureName.Equals("Arm64", StringComparison.OrdinalIgnoreCase)
            ? "ARM64"
            : PlatformHelper.ArchitectureName;

    private static string BuildLocalLlmRuntimeGuidance(LocalLlmGpuHelper.RuntimePlan plan)
    {
        if (plan.Gpu == null)
        {
            return Loc.S("settings.models.localLlm.hardware.cpuFallback");
        }

        var guidance = plan.Backend switch
        {
            LocalLlmBackend.Cuda => Loc.S("settings.models.localLlm.hardware.cudaFirst"),
            LocalLlmBackend.Vulkan => Loc.S("settings.models.localLlm.hardware.vulkanFirst"),
            _ => Loc.S("settings.models.localLlm.hardware.gpuUnsupported")
        };

        var summary = Loc.S(
            "settings.models.localLlm.hardware.runtimeFormat",
            plan.BackendSummary,
            plan.Gpu.Name,
            guidance);

        return plan.SharesGpuWithWhisper
            ? $"{summary} {Loc.S("settings.models.localLlm.hardware.sharedGpu")}"
            : summary;
    }

    private IEnumerable<LibraryModel> BuildCustomEndpointRows()
    {
        foreach (var endpoint in CustomEndpointManager.Instance.GetAllEndpoints())
        {
            var isLocalEndpoint = IsLocalEndpoint(endpoint.EndpointURL);
            yield return new LibraryModel
            {
                Id = $"custom-{endpoint.Id}",
                DisplayName = endpoint.Name,
                ProviderName = isLocalEndpoint ? "Local OpenAI-compatible" : "OpenAI-compatible",
                ProviderAssetName = isLocalEndpoint ? "providerLocalLLM" : "providerOpenAI",
                Kind = LibraryModelKind.Text,
                LocationKind = isLocalEndpoint ? LibraryModelLocationKind.Offline : LibraryModelLocationKind.Cloud,
                // Three outcomes, three states. `null` — never tested, or not
                // tested since the URL/model/key changed — used to share the
                // `true` branch, so every endpoint anyone ever created rendered
                // as "Connected" about a server the app had never reached (#509).
                StatusKind = endpoint.LastTestSuccess switch
                {
                    true => LibraryModelStatusKind.Enabled,
                    false => LibraryModelStatusKind.Error,
                    null => LibraryModelStatusKind.Untested
                },
                StatusMessage = endpoint.LastTestSuccess == false ? "Test failed" : null,
                Source = LibraryModelSource.CustomEndpoint,
                SizeDescription = isLocalEndpoint ? "Local" : null,
                Speed = 3,
                Accuracy = 3,
                Tag = endpoint.LastTestSuccess == true ? "Verified" : null,
                Detail = $"{endpoint.DisplayURL} - {endpoint.ModelName}",
                SupportsCustomVocabulary = false,
                AvailableViaHyperWhisperCloud = false,
                Payload = endpoint
            };
        }
    }

    private static bool IsLocalEndpoint(string endpointUrl)
    {
        if (!Uri.TryCreate(endpointUrl, UriKind.Absolute, out var uri)) return false;

        if (uri.IsLoopback) return true;

        var host = uri.Host.TrimEnd('.');
        if (host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)) return true;

        if (!IPAddress.TryParse(host, out var address)) return false;
        if (IPAddress.IsLoopback(address)) return true;

        var bytes = address.GetAddressBytes();
        return address.AddressFamily switch
        {
            System.Net.Sockets.AddressFamily.InterNetwork => IsPrivateIPv4(bytes),
            System.Net.Sockets.AddressFamily.InterNetworkV6 => address.IsIPv6LinkLocal || address.IsIPv6SiteLocal,
            _ => false
        };
    }

    private static bool IsPrivateIPv4(byte[] bytes)
        => bytes.Length == 4
            && (bytes[0] == 10
                || (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31)
                || (bytes[0] == 192 && bytes[1] == 168)
                || (bytes[0] == 169 && bytes[1] == 254));

    private LibraryModelStatusKind StatusForCloud(CloudTranscriptionProvider provider, ApiKeyPresence keys, out string? message)
    {
        message = null;
        if (!provider.RequiresApiKey())
        {
            return LibraryModelStatusKind.Enabled;
        }

        var hasKey = keys.Has(provider);
        var status = _health.GetStatus(provider);
        return StatusForHealth(status, hasKey, out message);
    }

    private LibraryModelStatusKind StatusForPostProcessing(PostProcessingProvider provider, ApiKeyPresence keys, out string? message)
    {
        message = null;
        if (!provider.RequiresApiKey())
        {
            return LibraryModelStatusKind.Enabled;
        }

        var status = _health.GetStatus(provider);
        return StatusForHealth(status, keys.Has(provider), out message);
    }

    private static LibraryModelStatusKind StatusForHealth(ProviderHealth health, bool hasKey, out string? message)
    {
        message = null;
        return health switch
        {
            ProviderHealth.Healthy => LibraryModelStatusKind.Enabled,
            ProviderHealth.Unauthorized => WithMessage(LibraryModelStatusKind.Error, "Key invalid", out message),
            ProviderHealth.Unreachable => WithMessage(LibraryModelStatusKind.Error, "Provider unreachable", out message),
            ProviderHealth.Checking => hasKey ? LibraryModelStatusKind.Enabled : LibraryModelStatusKind.Locked,
            ProviderHealth.Unknown => hasKey ? LibraryModelStatusKind.Enabled : LibraryModelStatusKind.Locked,
            _ => hasKey ? LibraryModelStatusKind.Enabled : LibraryModelStatusKind.Locked
        };
    }

    private static LibraryModelStatusKind WithMessage(LibraryModelStatusKind status, string value, out string? message)
    {
        message = value;
        return status;
    }

    // Single-sourced on CloudTranscriptionProviderExtensions.GetAssetName so the
    // model library and the onboarding provider chips can never disagree about
    // which logo a provider gets. ApiKeysSettingsPage.xaml names the same files
    // literally; keep the three in step. Kept `internal` under this name because
    // HyperWhisper.SmokeTests pins it directly.
    internal static string CloudProviderAssetName(CloudTranscriptionProvider provider) =>
        provider.GetAssetName();

    private static string ProviderAssetName(PostProcessingProvider provider) => provider switch
    {
        PostProcessingProvider.OpenAI => "providerOpenAI",
        PostProcessingProvider.Anthropic => "providerAnthropic",
        PostProcessingProvider.Groq => "providerGroq",
        PostProcessingProvider.Grok => "providerGrok",
        PostProcessingProvider.Gemini => "providerGemini",
        PostProcessingProvider.Cerebras => "providerCerebras",
        PostProcessingProvider.Mistral => "providerMistral",
        PostProcessingProvider.LocalLlm => "providerLocalLLM",
        _ => "providerLocalLLM"
    };

    // Empirical (speed, accuracy) ratings sourced from the macOS benchmark
    // in `benchmarks/`. Unknown ids fall back to (3, 3) — "average,
    // unmeasured". Mirror of `cloudRatings` in
    // app/macos/hyperwhisper/Managers/ModelLibraryManager.swift.
    private static readonly Dictionary<string, (int speed, int accuracy)> CloudRatings = new()
    {
        // OpenAI
        ["gpt-4o-mini-transcribe-2025-12-15"] = (4, 3),
        ["gpt-4o-transcribe"]                 = (4, 2),
        ["gpt-4o-mini-transcribe"]            = (4, 3),
        ["whisper-1"]                         = (3, 3),
        ["gpt-transcribe"]                    = (4, 3),
        ["gpt-live-transcribe"]               = (5, 3),
        // Groq
        ["whisper-large-v3-turbo"]            = (5, 4),
        ["whisper-large-v3"]                  = (5, 3),
        // Deepgram
        ["nova-3-general"]                    = (3, 3),
        ["nova-3-medical"]                    = (3, 4),
        ["nova-2-general"]                    = (3, 2),
        ["nova-2-medical"]                    = (3, 2),
        // AssemblyAI
        ["universal-2"]                       = (3, 4),
        ["universal-3-5-pro"]                 = (2, 5),
        ["universal-2-medical"]               = (2, 4),
        ["universal-3-5-pro-medical"]         = (2, 5),
        // STT-3.7 (#3106): copied from 3.5 Pro pending a benchmark.
        ["assemblyai-stt-3-7"]                = (2, 5),
        ["assemblyai-stt-3-7-medical"]        = (2, 5),
        // ElevenLabs
        ["scribe_v1"]                         = (3, 5),
        ["scribe_v2"]                         = (3, 5),
        ["scribe_v2_medical"]                 = (3, 5),
        ["scribe_v3"]                         = (3, 5),
        // Mistral
        ["voxtral-mini-latest"]               = (4, 2),
        // Soniox
        ["stt-async-v6"]                      = (2, 5),  // v5 removed 2026-12-15 (#3030), same rating
        // Gemini
        ["gemini-3.8-flash"]                  = (2, 4),
        ["gemini-2.5-flash-lite"]             = (3, 3),
        // gemini-2.5-pro / gemini-2.5-flash voice rows removed (#3009). gemini-2.5-flash is gone
        // entirely (Ray, 10:43 JST): a saved id aliases to gemini-3.8-flash.
        ["gemini-3.1-flash-lite"]             = (3, 4),
        ["gemini-3.6-flash"]                  = (2, 4),
        ["gemini-3.1-pro-preview"]            = (1, 5),
        // Microsoft (HyperWhisper Cloud routed tier). MAI-Transcribe is
        // comparably accurate to the slow high-accuracy models but returns in a
        // single multipart round-trip (~5s), which is what earns the 4 on speed.
        // v2 keeps 1.5's bars rather than raising them: Microsoft claims it is
        // both faster and more accurate, but that is a vendor figure on vendor
        // audio and these bars are our own. Both rows are needed, not just the
        // new one — a missing id falls back to (3, 3), so listing only v2 would
        // rank 1.5 below Groq Whisper Turbo and disagree with macOS, which
        // deliberately gives the two models equal bars.
        //
        // `chirp_3` is the one row macOS still has and this table does not; it
        // is a Google tier this change does not touch, so it is left as
        // pre-existing drift rather than folded in here.
        ["mai-transcribe-2"]                  = (4, 5),
        ["mai-transcribe-1.5"]                = (4, 5),
    };

    private static readonly Dictionary<string, (int speed, int accuracy)> WhisperRatings = new()
    {
        ["tiny"]           = (5, 1),
        ["tiny.en"]        = (5, 1),
        ["base"]           = (5, 1),
        ["base.en"]        = (5, 2),
        ["small"]          = (4, 2),
        ["small.en"]       = (5, 2),
        ["medium"]         = (4, 3),
        ["medium.en"]      = (4, 2),
        ["large-v2"]       = (3, 3),
        ["large-v3"]       = (3, 3),
        ["large-v3-turbo"] = (4, 3),
    };

    private static readonly Dictionary<string, (int speed, int accuracy)> ParakeetRatings = new()
    {
        ["parakeet-v2"] = (5, 3),
        ["parakeet-v3"] = (5, 3),
        // Qwen3 decodes autoregressively on CPU — slower than the transducer, but
        // strong on Japanese/CJK.
        ["qwen3-asr-0.6b"] = (3, 4),
        // Nemotron-3.5 streaming transducer: fast (real-time-class on CPU),
        // multilingual. Accuracy rating is PROVISIONAL until measured against v3
        // on a real clip — per-VAD-segment streaming may trail offline beam search.
        ["nemotron-3.5-ml-560ms"] = (5, 4),
    };

    private static readonly Dictionary<string, (int speed, int accuracy)> PostProcessingRatings = new()
    {
        ["gpt-4.1"]                                       = (4, 5),
        ["gpt-5.1"]                                       = (4, 5),
        ["gpt-4.1-mini"]                                  = (4, 5),
        ["gpt-5.2"]                                       = (4, 5),
        ["gpt-5.4"]                                       = (3, 5),
        ["gpt-5.4-nano"]                                  = (4, 4),
        ["gpt-5.4-mini"]                                  = (4, 4),
        ["gpt-5.6-luna"]                                  = (4, 4),
        ["gpt-6-luna"]                                    = (4, 4),
        ["claude-sonnet-4-6"]                             = (4, 5),
        ["claude-sonnet-5"]                               = (4, 5),
        ["claude-sonnet-5-5"]                             = (4, 5),
        ["claude-haiku-5-5"]                              = (4, 4),
        ["gemini-3.5-flash"]                              = (2, 5),
        ["gemini-3.6-flash"]                              = (2, 5),
        ["gemini-3.7-flash"]                              = (2, 5),
        ["gemini-3.8-flash"]                              = (2, 5),
        ["gemini-2.5-flash-lite"]                         = (4, 5),
        ["gemini-3.5-flash-lite"]                         = (5, 4),
        ["gemini-2.5-pro"]                                = (2, 4),
        ["gemini-3.1-pro-preview"]                        = (2, 3),
        ["gemini-3.1-flash-lite"]                         = (4, 3),
        ["openai/gpt-oss-120b"]                           = (4, 4),
        ["openai/gpt-oss-20b"]                            = (4, 4),
        ["qwen/qwen3.8-27b"]                              = (4, 3),
        ["grok-4.3"]                                      = (2, 5),
        ["grok-4.5"]                                      = (2, 5),
        ["grok-4.6"]                                      = (2, 5),
        ["mistral-small-latest"]                          = (2, 3),
        ["mistral-medium-3-5"]                            = (2, 4),
        ["gpt-oss-120b"]                                  = (5, 3),
        ["qwen-3.8-27b"]                                  = (4, 3),
        ["gemma-4-E2B-it-Q4_K_M.gguf"]                    = (5, 1),
        ["gemma-4-E4B-it-Q4_K_M.gguf"]                    = (4, 2),
        ["gemma-4-12b-it-Q4_K_M.gguf"]                    = (3, 3),
        ["gemma-4-26B-A4B-it-UD-Q4_K_M.gguf"]             = (2, 4),
        ["gemma-4-31B-it-Q4_K_M.gguf"]                    = (1, 5),
    };

    private static int CloudSpeed(string id) => CloudRatings.TryGetValue(id, out var r) ? r.speed : 3;
    private static int CloudAccuracy(string id) => CloudRatings.TryGetValue(id, out var r) ? r.accuracy : 3;
    private static int WhisperSpeed(string id) => WhisperRatings.TryGetValue(id, out var r) ? r.speed : 3;
    private static int WhisperAccuracy(string id) => WhisperRatings.TryGetValue(id, out var r) ? r.accuracy : 3;
    private static int PostSpeed(string id) => PostProcessingRatings.TryGetValue(id, out var r) ? r.speed : 3;
    private static int PostAccuracy(string id) => PostProcessingRatings.TryGetValue(id, out var r) ? r.accuracy : 3;
}

/// <summary>
/// Which keyed providers had a stored API key when
/// <see cref="ModelLibraryManager.ReadKeyPresence"/> ran. A provider that takes
/// no key always counts as configured.
/// </summary>
public sealed class ApiKeyPresence
{
    private readonly HashSet<CloudTranscriptionProvider> _cloud;
    private readonly HashSet<PostProcessingProvider> _postProcessing;

    public ApiKeyPresence(IEnumerable<CloudTranscriptionProvider> cloud, IEnumerable<PostProcessingProvider> postProcessing)
    {
        _cloud = new HashSet<CloudTranscriptionProvider>(cloud);
        _postProcessing = new HashSet<PostProcessingProvider>(postProcessing);
    }

    public bool Has(CloudTranscriptionProvider provider) => !provider.RequiresApiKey() || _cloud.Contains(provider);

    public bool Has(PostProcessingProvider provider) => !provider.RequiresApiKey() || _postProcessing.Contains(provider);
}
