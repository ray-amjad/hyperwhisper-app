// CLOUD TRANSCRIPTION MODEL REGISTRY
// Defines available models for each cloud transcription provider.
// This mirrors the macOS CloudTranscriptionModels.swift for cross-platform consistency.
//
// MODEL SELECTION:
// Each mode can specify a cloudTranscriptionModel (e.g., "whisper-1").
// The model ID is sent directly to the cloud API.
//
// PRICING (as of Dec 2024):
// - whisper-1: $0.006/min
// - gpt-4o-transcribe: ~$0.006/min (varies)
// - gpt-4o-mini-transcribe: ~$0.003/min (varies)

using uniffi.hyperwhisper_core;

namespace HyperWhisper.Models;

/// <summary>
/// Represents a cloud transcription model with metadata.
/// </summary>
public record CloudTranscriptionModel
{
    /// <summary>API model ID (sent to the cloud API).</summary>
    public required string Id { get; init; }

    /// <summary>
    /// The user-visible model name.
    ///
    /// Read from <c>shared-models/models-catalog.json</c> through the shared
    /// core, never stored here. This file used to carry its own 36 literals and
    /// they had drifted from macOS: <c>Whisper Large V3</c> here against
    /// <c>Whisper Large v3</c> there, <c>Scribe V2</c> against <c>Scribe v2</c>,
    /// and 4 rows appended <c>(Preview)</c> beside the <c>previewStatus</c>
    /// field that already said so (#837).
    ///
    /// The <c>?? Id</c> fallback has 1 job: a native core that fails to load.
    /// <c>SharedModelsCatalog.DisplayName</c> answers null then, instead of
    /// throwing, and the row draws its id. A row with no catalog entry cannot
    /// reach it: <c>HyperWhisper.Application.Tests</c> fails on one.
    /// </summary>
    public string DisplayName =>
        DisplayNameOverride
        ?? Services.SharedModelsCatalog.DisplayName(
            Services.SharedModelsCatalog.CatalogKey(Provider), Services.CatalogKind.Voice, Id)
        ?? Id;

    /// <summary>
    /// The one row that is NOT a model, and so has no catalog name: the
    /// HyperWhisper Cloud sentinel, which keeps <c>GetById(HyperWhisperCloud,
    /// "default")</c> stable for persisted modes. Nothing else may set it.
    /// </summary>
    public string? DisplayNameOverride { get; init; }

    /// <summary>Brief description of the model's characteristics.</summary>
    public required string Description { get; init; }

    /// <summary>Which provider offers this model.</summary>
    public required CloudTranscriptionProvider Provider { get; init; }

    /// <summary>Whether this model is currently available.</summary>
    public bool IsAvailable { get; init; } = true;

    /// <summary>Price per minute in USD (null if pricing is not publicly available).</summary>
    public decimal? PricePerMinute { get; init; }

    /// <summary>Whether this model should appear in the shortened default picker.</summary>
    public bool IsPopular { get; init; }
}

/// <summary>
/// Registry of all available cloud transcription models.
/// </summary>
public static class CloudTranscriptionModels
{
    // =========================================================================
    // OPENAI MODELS
    // =========================================================================

    /// <summary>
    /// OpenAI Whisper models.
    /// - whisper-1: Classic Whisper model, most cost-effective
    /// - gpt-4o-transcribe: GPT-4o based, most capable and accurate
    /// - gpt-4o-mini-transcribe: Balanced cost and capability
    /// </summary>
    public static readonly CloudTranscriptionModel[] OpenAI = new[]
    {
        new CloudTranscriptionModel
        {
            Id = "gpt-4o-mini-transcribe-2025-12-15",
            Description = "Latest dated snapshot of GPT-4o Mini Transcribe",
            Provider = CloudTranscriptionProvider.OpenAI,
            PricePerMinute = 0.003m
        },
        // The three rows below were deprecated by OpenAI on 2026-08-26 and shut
        // down 2027-02-26. They still work, and a user who has one selected keeps
        // working, so the rows stay for this release — but they are no longer
        // promoted, and ResolveModelAlias now migrates them through the shared
        // Rust table. Delete the rows once a build carrying it has shipped.
        new CloudTranscriptionModel
        {
            Id = "gpt-4o-transcribe",
            Description = "Deprecated by OpenAI - retires 2027-02-26, use GPT Transcribe",
            Provider = CloudTranscriptionProvider.OpenAI,
            PricePerMinute = 0.006m
        },
        new CloudTranscriptionModel
        {
            Id = "gpt-4o-mini-transcribe",
            Description = "Deprecated by OpenAI - retires 2027-02-26, use the 2025-12-15 snapshot",
            Provider = CloudTranscriptionProvider.OpenAI,
            PricePerMinute = 0.003m
        },
        new CloudTranscriptionModel
        {
            Id = "whisper-1",
            Description = "Deprecated by OpenAI - retires 2027-02-26, use GPT Transcribe",
            Provider = CloudTranscriptionProvider.OpenAI,
            PricePerMinute = 0.006m
        },
        new CloudTranscriptionModel
        {
            Id = "gpt-transcribe",
            Description = "OpenAI's flat-rate transcription model billed per audio minute",
            Provider = CloudTranscriptionProvider.OpenAI,
            PricePerMinute = 0.0045m,
            IsPopular = true
        },
        new CloudTranscriptionModel
        {
            Id = "gpt-live-transcribe",
            // Requires OpenAI's Realtime WebSocket API. NOT request-capable via this
            // catalog today: OpenAIWhisperService (the consumer of this registry) is a
            // REST/batch client, and Windows has no live
            // WebSocket transport (streaming mode was removed). Marked unavailable so it can't be
            // selected until a REST or streaming path is built for it — same caveat
            // macOS flagged for this model. Kept in the catalog for pricing/metadata.
            Description = "OpenAI's realtime transcription model for the Realtime WebSocket API, billed per audio minute. Not yet functional in this app (REST-only integration).",
            Provider = CloudTranscriptionProvider.OpenAI,
            PricePerMinute = 0.017m,
            IsAvailable = false
        }
    };

    // =========================================================================
    // GROQ MODELS
    // Groq uses OpenAI-compatible API with Whisper Large V3 models.
    // Very fast inference due to Groq's LPU hardware.
    // =========================================================================

    /// <summary>
    /// Groq Whisper models.
    /// - whisper-large-v3-turbo: Faster, optimized for speed
    /// - whisper-large-v3: Full model, highest accuracy
    /// </summary>
    public static readonly CloudTranscriptionModel[] Groq = new[]
    {
        new CloudTranscriptionModel
        {
            Id = "whisper-large-v3-turbo",
            Description = "Fastest - optimized for speed with good accuracy",
            Provider = CloudTranscriptionProvider.Groq,
            IsPopular = true
        },
        new CloudTranscriptionModel
        {
            Id = "whisper-large-v3",
            Description = "Full model - highest accuracy, slower",
            Provider = CloudTranscriptionProvider.Groq
        }
    };

    // =========================================================================
    // DEEPGRAM MODELS
    // Deepgram Nova models offer best-in-class accuracy for speech-to-text.
    // Also includes Whisper variants for compatibility.
    // =========================================================================

    /// <summary>
    /// Deepgram transcription models.
    /// Mirrors macOS domain-specific model IDs so modes and backups round-trip cleanly.
    /// </summary>
    public static readonly CloudTranscriptionModel[] Deepgram = new[]
    {
        new CloudTranscriptionModel
        {
            Id = "nova-3-general",
            Description = "The leading model for general transcription from Deepgram",
            Provider = CloudTranscriptionProvider.Deepgram,
            PricePerMinute = 0.0043m,
            IsPopular = true
        },
        new CloudTranscriptionModel
        {
            Id = "nova-3-medical",
            Description = "Optimized audio with medical oriented vocabulary",
            Provider = CloudTranscriptionProvider.Deepgram,
            PricePerMinute = 0.0043m
        },
        new CloudTranscriptionModel
        {
            Id = "nova-2-general",
            Description = "General-purpose transcription with high accuracy for diverse audio sources",
            Provider = CloudTranscriptionProvider.Deepgram,
            PricePerMinute = 0.0043m
        },
        new CloudTranscriptionModel
        {
            Id = "nova-2-medical",
            Description = "Medical domain vocabulary for clinical conversations and healthcare settings",
            Provider = CloudTranscriptionProvider.Deepgram,
            PricePerMinute = 0.0043m,
            IsPopular = true
        }
    };

    // =========================================================================
    // ASSEMBLYAI MODELS
    // AssemblyAI offers high-accuracy transcription with async processing.
    // =========================================================================

    /// <summary>
    /// AssemblyAI transcription models.
    /// - universal-2: Multi-language model supporting 99 languages (default, keyterms_prompt ≤ 200 terms)
    /// - universal-3-5-pro: Highest-accuracy model, 18 languages, keyterms_prompt ≤ 1000 terms
    /// - assemblyai-stt-3-7 (+ -medical): STT-3.7, 32 languages, keyterms_prompt ≤ 1000 terms (BYOK only)
    /// Legacy IDs "universal" and "slam-1" are resolved to these via GetById for backward compatibility.
    /// </summary>
    public static readonly CloudTranscriptionModel[] AssemblyAI = new[]
    {
        new CloudTranscriptionModel
        {
            Id = "universal-2",
            Description = "Multi-language model supporting 99 languages with automatic detection. Keyterms prompting up to 200 terms.",
            Provider = CloudTranscriptionProvider.AssemblyAI,
            PricePerMinute = 0.0025m,  // $0.15/hour
            IsPopular = true
        },
        new CloudTranscriptionModel
        {
            Id = "universal-3-5-pro",
            Description = "AssemblyAI's most accurate model. Natively covers 18 languages. Keyterms prompting up to 1000 terms.",
            Provider = CloudTranscriptionProvider.AssemblyAI,
            PricePerMinute = 0.0035m,  // $0.21/hour - same as Universal-3 Pro
            IsPopular = true
        },
        new CloudTranscriptionModel
        {
            Id = "universal-2-medical",
            Description = "Universal-2 with Medical Mode add-on for clinical vocabulary. EN/ES/DE/FR only. Medical Mode is billed as a separate add-on on top of Universal-2 pricing.",
            Provider = CloudTranscriptionProvider.AssemblyAI,
            IsPopular = true,
            PricePerMinute = 0.0025m  // $0.15/hour base — medical add-on billed separately
        },
        new CloudTranscriptionModel
        {
            Id = "universal-3-5-pro-medical",
            Description = "Universal-3.5 Pro with Medical Mode add-on for clinical vocabulary. EN/ES/DE/FR only. Medical Mode is billed as a separate add-on on top of Universal-3.5 Pro pricing.",
            Provider = CloudTranscriptionProvider.AssemblyAI,
            IsPopular = true,
            PricePerMinute = 0.0035m  // $0.21/hour base — medical add-on billed separately
        },
        // STT-3.7 (released 2026-11-18, #3106): successor to universal-3-5-pro.
        // BYOK only — not Cloud-tier eligible until HyperWhisper Cloud prices it.
        // Price copied from universal-3-5-pro pending AssemblyAI's published rate.
        new CloudTranscriptionModel
        {
            Id = "assemblyai-stt-3-7",
            Description = "AssemblyAI's newest flagship model. Covers 32 languages. Keyterms prompting up to 1000 terms.",
            Provider = CloudTranscriptionProvider.AssemblyAI,
            PricePerMinute = 0.0035m
        },
        new CloudTranscriptionModel
        {
            Id = "assemblyai-stt-3-7-medical",
            Description = "STT-3.7 with Medical Mode add-on for clinical vocabulary. EN/ES/DE/FR only. Medical Mode is billed as a separate add-on on top of STT-3.7 pricing.",
            Provider = CloudTranscriptionProvider.AssemblyAI,
            PricePerMinute = 0.0035m
        },
        new CloudTranscriptionModel
        {
            Id = "dictation",
            Description = "",
            Provider = CloudTranscriptionProvider.AssemblyAI,
            IsPopular = true,
            PricePerMinute = 0.62m / 60m
        }
    };

    // =========================================================================
    // ELEVENLABS MODELS
    // ElevenLabs Scribe for speech-to-text.
    // Scribe V2 supports custom vocabulary via keyterms (up to 100 terms).
    // Scribe V1 does NOT support custom vocabulary.
    // =========================================================================

    /// <summary>
    /// ElevenLabs transcription models.
    /// - scribe_v2: Model with keyterm prompting support (default)
    /// - scribe_v2_medical: Scribe v2 tuned for clinical audio, keyterms too
    /// - scribe_v3: Newest batch model, keyterms too (BYOK only)
    /// - scribe_v1: Original flagship model (no vocabulary support)
    /// </summary>
    public static readonly CloudTranscriptionModel[] ElevenLabs = new[]
    {
        new CloudTranscriptionModel
        {
            Id = "scribe_v1",
            Description = "Original flagship model (no vocabulary support)",
            Provider = CloudTranscriptionProvider.ElevenLabs,
            IsAvailable = false  // Retired by ElevenLabs 2026-07-09 — resolved to scribe_v2 via LegacyElevenLabsAliases
        },
        new CloudTranscriptionModel
        {
            Id = "scribe_v2",
            Description = "Latest model with keyterm prompting (up to 100 terms)",
            Provider = CloudTranscriptionProvider.ElevenLabs,
            IsPopular = true
        },
        new CloudTranscriptionModel
        {
            Id = "scribe_v2_medical",
            Description = "Scribe v2 tuned for clinical audio. Keyterm prompting (up to 100 terms) highlights drug names and medical phrases. Same rate as Scribe v2.",
            Provider = CloudTranscriptionProvider.ElevenLabs
        },
        // Scribe v3 (2026-11-09, #3049): ElevenLabs' successor batch model on the same
        // endpoint and request shape. BYOK only (no HyperWhisper Cloud row), and not the
        // default: scribe_v2 stays IsPopular.
        new CloudTranscriptionModel
        {
            Id = "scribe_v3",
            Description = "Newest Scribe model with keyterm prompting (up to 100 terms)",
            Provider = CloudTranscriptionProvider.ElevenLabs
        }
    };

    // =========================================================================
    // MISTRAL MODELS
    // Mistral Voxtral for audio transcription.
    // NOTE: Vocabulary is sent as a `context_bias` list (max 100 terms).
    // =========================================================================

    /// <summary>
    /// Mistral transcription models.
    /// - voxtral-mini-latest: Latest Voxtral Mini model
    /// - voxtral-small-transcribe-3: Voxtral 3 Small (BYOK only)
    /// NOTE: Custom vocabulary is sent as `context_bias`.
    /// </summary>
    public static readonly CloudTranscriptionModel[] Mistral = new[]
    {
        new CloudTranscriptionModel
        {
            Id = "voxtral-mini-latest",
            Description = "Audio transcription with context-bias vocabulary",
            Provider = CloudTranscriptionProvider.Mistral,
            IsPopular = true
        },
        // Voxtral Small Transcribe 3 (2026-11): same endpoint and request shape as
        // Voxtral Mini. BYOK only (no HyperWhisper Cloud row), and not the default:
        // voxtral-mini-latest stays IsPopular.
        new CloudTranscriptionModel
        {
            Id = "voxtral-small-transcribe-3",
            Description = "Larger Voxtral 3 model, 53 languages, context-bias vocabulary",
            Provider = CloudTranscriptionProvider.Mistral
        }
    };

    // =========================================================================
    // SONIOX MODELS
    // Async/file transcription only.
    // =========================================================================

    /// <summary>
    /// Soniox transcription models.
    /// - stt-async-v6: Current default async transcription model. Soniox removes
    ///   stt-async-v5 on 2026-12-15 (#3030); saved v4/v5 ids resolve to v6 through
    ///   ResolveModelAlias (hw-catalog SONIOX_ALIASES).
    /// </summary>
    public static readonly CloudTranscriptionModel[] Soniox = new[]
    {
        new CloudTranscriptionModel
        {
            Id = "stt-async-v6",
            Description = "Soniox's latest async batch transcription model with 60+ supported languages",
            Provider = CloudTranscriptionProvider.Soniox,
            IsPopular = true
        }
    };

    // =========================================================================
    // GEMINI MODELS
    // Google Gemini multimodal models with native audio understanding.
    // Uses inline generateContent for small requests and Files API for larger audio.
    // NOTE: Pricing is token-based, not per-minute.
    // =========================================================================

    /// <summary>
    /// Google Gemini transcription models.
    /// - gemini-3.8-flash: Current Flash model (default since #1019 — Google limits
    ///   the 2.5 models to accounts that used them before 2026-09-18)
    /// - gemini-2.5-flash-lite: Cheapest option
    /// - gemini-3.x: Current and preview models
    /// The default itself is read from cloud-stt-catalog.json (see GetDefault).
    /// </summary>
    public static readonly CloudTranscriptionModel[] Gemini = new[]
    {
        new CloudTranscriptionModel
        {
            Id = "gemini-3.8-flash",
            Description = "Current Flash model - the default for new keys",
            Provider = CloudTranscriptionProvider.Gemini,
            IsPopular = true
        },
        // gemini-2.5-flash row removed (#3009): Google deprecated it 2026-11-02. A saved
        // id resolves to gemini-3.8-flash through ResolveModelAlias (hw-catalog GEMINI_ALIASES).
        new CloudTranscriptionModel
        {
            Id = "gemini-2.5-flash-lite",
            Description = "Cheapest option - good for high-volume use",
            Provider = CloudTranscriptionProvider.Gemini,
            IsPopular = true
        },
        // gemini-2.5-pro row removed (#3009): Google deprecated it 2026-11-02 and
        // auto-routes it to 3.8 Flash from 2026-12-01. A saved id resolves to
        // gemini-3.8-flash through ResolveModelAlias (hw-catalog GEMINI_ALIASES).
        new CloudTranscriptionModel
        {
            Id = "gemini-3.1-flash-lite",
            Description = "Lightweight, fast and cost-efficient",
            Provider = CloudTranscriptionProvider.Gemini
        },
        new CloudTranscriptionModel
        {
            Id = "gemini-3.6-flash",
            Description = "Current general-purpose Gemini Flash model",
            Provider = CloudTranscriptionProvider.Gemini
        },
        new CloudTranscriptionModel
        {
            Id = "gemini-3.1-pro-preview",
            Description = "Next-gen pro model - highest quality (preview)",
            Provider = CloudTranscriptionProvider.Gemini
        }
    };

    // =========================================================================
    // HYPERWHISPER CLOUD
    // No model rows in the library — HyperWhisper Cloud is a routing service,
    // not a model. The sentinel below keeps GetById / GetDefault stable for
    // call sites that still resolve `(HyperWhisperCloud, "default")` from
    // persisted modes (see Mode.CloudTranscriptionModel).
    // =========================================================================

    private static readonly CloudTranscriptionModel HyperWhisperCloudSentinel = new()
    {
        Id = string.Empty,
        DisplayNameOverride = "Default",
        Description = "HyperWhisper Cloud (Deepgram Nova-3 default tier)",
        Provider = CloudTranscriptionProvider.HyperWhisperCloud,
        IsPopular = true
    };

    // =========================================================================
    // GROK MODELS
    // xAI Grok speech-to-text, sent as the `model` field — the endpoint took no
    // such parameter before 2026-09-19, which is why this entry carried an
    // empty id until then.
    // =========================================================================

    /// <summary>
    /// xAI Grok transcription.
    /// </summary>
    /// <remarks>
    /// xAI ended <c>grok-voice-transcribe-1.0</c> on 2026-10-02 and routes it to
    /// 2.0 at the same price, so its row is gone (#1908). A stored 1.0 id
    /// resolves to 2.0 through <c>ResolveModelAlias</c> (hw-catalog
    /// <c>GROK_ALIASES</c>).
    /// </remarks>
    public static readonly CloudTranscriptionModel[] Grok = new[]
    {
        new CloudTranscriptionModel
        {
            Id = "grok-voice-transcribe-2.0",
            Description = "SpaceXAI's speech-to-text model — auto-detects the language and follows a mid-recording switch.",
            Provider = CloudTranscriptionProvider.Grok,
            PricePerMinute = 0.0016667m,
            IsPopular = true
        }
    };

    // =========================================================================
    // MICROSOFT AZURE SPEECH (HyperWhisper Cloud only)
    // =========================================================================

    /// <summary>
    /// Microsoft MAI-Transcribe 2 and 1.5 via Azure Speech / Foundry. Routed
    /// through the Fly /transcribe service with X-STT-Provider: azure-mai and
    /// X-STT-Model set to the id below. The two models do NOT share a language
    /// set — v2 documents 60 codes to 1.5's 42 — so the Mode editor's language
    /// picker narrows per model, not per tier; see ModeEditorWindow.xaml.cs.
    /// </summary>
    public static readonly CloudTranscriptionModel[] MicrosoftAzureSpeech = new[]
    {
        new CloudTranscriptionModel
        {
            Id = "mai-transcribe-2",
            Description = "Microsoft's 60-language transcription model with contextual biasing.",
            Provider = CloudTranscriptionProvider.MicrosoftAzureSpeech,
            // $0.10 per hour of audio — a limited-time offer Microsoft has
            // announced through the end of the year. Revisit alongside
            // AZURE_MAI_COST_PER_AUDIO_MINUTE in the Cloud backend.
            PricePerMinute = 0.10m / 60m,
            IsPopular = true
        },
        new CloudTranscriptionModel
        {
            Id = "mai-transcribe-1.5",
            Description = "Microsoft's 42-language transcription model with contextual biasing.",
            Provider = CloudTranscriptionProvider.MicrosoftAzureSpeech,
            PricePerMinute = 0.006m,
            IsPopular = true
        }
    };

    // =========================================================================
    // GOOGLE CLOUD SPEECH (HyperWhisper Cloud only)
    // =========================================================================

    /// <summary>
    /// Google Cloud Speech-to-Text V2 Chirp 3. Routed through the Fly
    /// /transcribe service with X-STT-Provider: google-chirp.
    /// </summary>
    public static readonly CloudTranscriptionModel[] GoogleSpeech = new[]
    {
        new CloudTranscriptionModel
        {
            Id = "chirp_3",
            Description = "Google's latest multilingual speech model with phrase adaptation.",
            Provider = CloudTranscriptionProvider.GoogleSpeech,
            PricePerMinute = 0.016m,
            IsPopular = true
        }
    };

    // =========================================================================
    // GEMINI 3.5 TRANSCRIBE MODELS
    // Google's dedicated STT endpoint (/v1beta/interactions). Distinct from the
    // Gemini multimodal models above — different API, different key.
    // =========================================================================

    /// <summary>
    /// Google Gemini 3.5 Transcribe models (pre-recorded only).
    /// - gemini-3.5-transcribe: the one batch model.
    /// The live/streaming sibling (gemini-3.5-transcribe-live) is deliberately
    /// NOT listed here — it belongs to the streaming provider list, and the Rust
    /// builder rejects it on the pre-recorded path.
    /// </summary>
    public static readonly CloudTranscriptionModel[] GeminiTranscribe = new[]
    {
        new CloudTranscriptionModel
        {
            Id = "gemini-3.5-transcribe",
            Description = "Google's dedicated speech-to-text model with custom vocabulary support",
            Provider = CloudTranscriptionProvider.GeminiTranscribe,
            IsPopular = true
        }
    };

    public static readonly CloudTranscriptionModel[] Meta = new[]
    {
        new CloudTranscriptionModel
        {
            Id = "muse-voice-transcribe-1.0",
            Description = "Meta's batch speech-to-text model with language and vocabulary biasing",
            Provider = CloudTranscriptionProvider.Meta,
            IsPopular = true
        }
    };

    // =========================================================================
    // ALL MODELS
    // =========================================================================

    /// <summary>
    /// All available cloud transcription models across all providers.
    /// </summary>
    public static readonly CloudTranscriptionModel[] All =
        OpenAI
            .Concat(Groq)
            .Concat(Deepgram)
            .Concat(AssemblyAI)
            .Concat(ElevenLabs)
            .Concat(Mistral)
            .Concat(Soniox)
            .Concat(Gemini)
            .Concat(GeminiTranscribe)
            .Concat(Meta)
            .Concat(Grok)
            .Concat(MicrosoftAzureSpeech)
            .Concat(GoogleSpeech)
            .ToArray();

    /// <summary>
    /// Gets models for a specific provider.
    /// </summary>
    public static CloudTranscriptionModel[] GetModelsForProvider(CloudTranscriptionProvider provider) =>
        provider switch
        {
            CloudTranscriptionProvider.OpenAI => OpenAI,
            CloudTranscriptionProvider.Groq => Groq,
            CloudTranscriptionProvider.Deepgram => Deepgram,
            CloudTranscriptionProvider.AssemblyAI => AssemblyAI,
            CloudTranscriptionProvider.ElevenLabs => ElevenLabs,
            CloudTranscriptionProvider.Mistral => Mistral,
            CloudTranscriptionProvider.Soniox => Soniox,
            CloudTranscriptionProvider.Gemini => Gemini,
            CloudTranscriptionProvider.GeminiTranscribe => GeminiTranscribe,
            CloudTranscriptionProvider.Meta => Meta,
            CloudTranscriptionProvider.HyperWhisperCloud => new[] { HyperWhisperCloudSentinel },
            CloudTranscriptionProvider.Grok => Grok,
            CloudTranscriptionProvider.MicrosoftAzureSpeech => MicrosoftAzureSpeech,
            CloudTranscriptionProvider.GoogleSpeech => GoogleSpeech,
            _ => Array.Empty<CloudTranscriptionModel>()
        };

    /// <summary>
    /// Gets the curated default model list for a provider. Falls back to all provider models
    /// when no popular metadata exists so every provider remains selectable.
    /// </summary>
    public static CloudTranscriptionModel[] GetPopularModelsForProvider(CloudTranscriptionProvider provider)
    {
        var models = GetModelsForProvider(provider);
        var popular = models.Where(m => m.IsPopular).ToArray();
        return popular.Length > 0 ? popular : models;
    }

    // =========================================================================
    // LEGACY MODEL-ID ALIASES — owned by the Rust shared core
    // =========================================================================
    // The five per-provider alias tables used to live here as C# dictionaries.
    // They now live in hw-catalog (shared-core-rs/crates/hw-catalog/src/model_alias.rs)
    // and are exported as cloud_stt_resolve_model_alias, so the Windows UI, the
    // Windows backup importer and the Linux backup importer all resolve a legacy
    // model ID identically. The wrappers below keep every existing call site
    // textually unchanged.

    /// <summary>
    /// Shared guard + core call for the provider-scoped resolvers. A null/empty
    /// model ID is returned untouched, exactly as the old dictionary lookups did.
    /// </summary>
    private static string ResolveScopedModelAlias(string modelId, string providerIdentifier)
        => string.IsNullOrEmpty(modelId)
            ? modelId
            : HyperwhisperCoreMethods.CloudSttResolveModelAlias(modelId, providerIdentifier);

    /// <summary>
    /// Resolve a legacy AssemblyAI model ID to its current equivalent. Non-AssemblyAI
    /// and already-current IDs pass through unchanged. AssemblyAI-scoped by design —
    /// do not add aliases for other providers here; give them their own resolver.
    /// </summary>
    public static string ResolveAssemblyAIModelAlias(string modelId)
        => ResolveScopedModelAlias(modelId, "assemblyai");

    /// <summary>
    /// Resolve a legacy Deepgram model ID to its current macOS-compatible equivalent.
    /// </summary>
    public static string ResolveDeepgramModelAlias(string modelId)
        => ResolveScopedModelAlias(modelId, "deepgram");

    /// <summary>
    /// Resolve a legacy ElevenLabs model ID to its current equivalent. Non-ElevenLabs
    /// and already-current IDs pass through unchanged. ElevenLabs-scoped by design —
    /// do not add aliases for other providers here; give them their own resolver.
    /// </summary>
    public static string ResolveElevenLabsModelAlias(string modelId)
        => ResolveScopedModelAlias(modelId, "elevenlabs");

    /// <summary>Resolve a legacy Soniox model ID to its current equivalent.</summary>
    public static string ResolveSonioxModelAlias(string modelId)
        => ResolveScopedModelAlias(modelId, "soniox");

    /// <summary>Resolve a legacy Gemini model ID to its current equivalent.</summary>
    /// <remarks>
    /// The table is hw-catalog GEMINI_ALIASES (model_alias.rs); Windows keeps no copy.
    /// PARITY: gemini-2.5-pro and gemini-2.5-flash → gemini-3.8-flash (#3009) live there.
    /// </remarks>
    public static string ResolveGeminiModelAlias(string modelId)
        => ResolveScopedModelAlias(modelId, "gemini");

    /// <summary>
    /// Resolve provider-specific model aliases before display, import, or request configuration.
    /// </summary>
    /// <remarks>
    /// Delegates to the shared core. A C# null provider and
    /// CloudTranscriptionProvider.None both mean "provider unknown, chain every
    /// table" — None is what FromIdentifier(...) returns for a missing or
    /// unrecognized provider string, so real call sites land there rather than on
    /// a literal null. GetIdentifier(None) is the empty string, which the core
    /// treats identically to an absent provider, so both collapse onto one call.
    /// </remarks>
    public static string ResolveModelAlias(string modelId, CloudTranscriptionProvider? provider = null)
    {
        if (string.IsNullOrEmpty(modelId)) return modelId;
        return HyperwhisperCoreMethods.CloudSttResolveModelAlias(modelId, provider?.GetIdentifier());
    }

    /// <summary>
    /// Splits a (possibly medical) AssemblyAI model ID into the canonical
    /// <c>speech_model</c> value and a flag indicating whether Medical Mode
    /// is enabled. Medical Mode is encoded as a <c>-medical</c> suffix in
    /// the model ID — the suffix never goes over the wire; instead the
    /// caller adds <c>"domain": "medical-v1"</c> to the request body.
    /// Legacy aliases are resolved first.
    /// </summary>
    public static (string SpeechModel, bool Medical) GetAssemblyAIRequestParams(string modelId)
    {
        var resolved = ResolveAssemblyAIModelAlias(modelId);
        if (!string.IsNullOrEmpty(resolved) && resolved.EndsWith("-medical", StringComparison.Ordinal))
            return (resolved[..^"-medical".Length], true);
        return (resolved, false);
    }

    /// <summary>
    /// Gets a model by its ID, optionally scoped to a provider.
    /// </summary>
    /// <remarks>
    /// An empty id means "no model recorded", which is what every Grok mode
    /// saved before xAI exposed a <c>model</c> parameter (2026-09-19) carries,
    /// and what any mode carries before the user opens the Model row. Scoped to
    /// a provider it resolves to that provider's default — the model the request
    /// will actually use — rather than to null, which would render the Model row
    /// blank. Grok used to answer it with an empty-id registry entry instead.
    /// An unscoped lookup still returns null: "" names no provider, so there is
    /// nothing to default to. Mirrors the macOS <c>model(withId:provider:)</c>
    /// overload.
    /// </remarks>
    public static CloudTranscriptionModel? GetById(string? modelId, CloudTranscriptionProvider? provider = null)
    {
        // Older Windows modes stored "default" for this tier-routed provider.
        if (provider == CloudTranscriptionProvider.HyperWhisperCloud
            && (string.IsNullOrEmpty(modelId) || string.Equals(modelId, "default", StringComparison.OrdinalIgnoreCase)))
            return HyperWhisperCloudSentinel;

        if (string.IsNullOrEmpty(modelId))
        {
            if (!provider.HasValue)
            {
                return null;
            }

            var defaultId = DefaultModelIdFor(provider.Value);
            return string.IsNullOrEmpty(defaultId)
                ? null
                : GetModelsForProvider(provider.Value)
                    .FirstOrDefault(m => m.Id.Equals(defaultId, StringComparison.OrdinalIgnoreCase));
        }

        var canonical = ResolveModelAlias(modelId, provider);

        var searchSet = provider.HasValue
            ? GetModelsForProvider(provider.Value)
            : All;

        return searchSet.FirstOrDefault(m => m.Id.Equals(canonical, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The <c>cloud-stt-catalog.json</c> entry a provider's models live under —
    /// the key the shared core answers <see cref="GetDefault"/> from.
    /// </summary>
    /// <remarks>
    /// Two providers deliberately have no entry. <c>googleChirp3</c> was retired
    /// in catalog v8 (geminiTranscribe took Google's tier slot) while the
    /// standalone provider stayed, and HyperWhisper Cloud is a routing service
    /// rather than a catalog vendor — it chooses by accuracy tier, and
    /// <see cref="HyperWhisperCloudSentinel"/> is what persisted modes carry.
    /// Both keep a pinned id in <see cref="GetDefault"/>. Mirrors the portable
    /// head's <c>ModeAwareTranscriptionRouter.CatalogTier</c> and macOS
    /// <c>CloudTranscriptionModels.catalogEntryId(for:)</c>.
    /// </remarks>
    private static string? CatalogEntryId(CloudTranscriptionProvider provider) => provider switch
    {
        CloudTranscriptionProvider.OpenAI => "openaiWhisper",
        CloudTranscriptionProvider.Groq => "groqWhisper",
        CloudTranscriptionProvider.Deepgram => "deepgramNova3",
        CloudTranscriptionProvider.AssemblyAI => "assemblyAI",
        CloudTranscriptionProvider.ElevenLabs => "elevenLabsScribeV2",
        CloudTranscriptionProvider.Mistral => "mistralVoxtral",
        CloudTranscriptionProvider.Soniox => "soniox",
        CloudTranscriptionProvider.Gemini => "gemini",
        CloudTranscriptionProvider.GeminiTranscribe => "geminiTranscribe",
        CloudTranscriptionProvider.Meta => "metaMuse",
        CloudTranscriptionProvider.Grok => "grokStt",
        CloudTranscriptionProvider.MicrosoftAzureSpeech => "azureMaiTranscribe",
        _ => null
    };

    /// <summary>
    /// Gets the default model for a provider.
    /// </summary>
    /// <remarks>
    /// The default model id comes from <c>cloud-stt-catalog.json</c> through the
    /// shared core, not from a switch here. This method used to carry its own
    /// table and it disagreed with the catalog for OpenAI — the catalog said
    /// <c>gpt-4o-transcribe</c>, this said <c>whisper-1</c>, and after PR #597
    /// moved this table (but not the catalog) off the deprecated ids, this said
    /// <c>gpt-transcribe</c> — so the same blank model column transcribed on a
    /// different model, at a different capability set and a different price,
    /// depending on which head served the request (issue #580).
    /// <c>shared-conformance/default-model-vectors.json</c> pins the answer and
    /// every head replays it through its own resolver.
    ///
    /// A provider with no catalog entry keeps a pinned id; see
    /// <see cref="CatalogEntryId"/> for why those two exist. The trailing
    /// <c>FirstOrDefault</c> is unchanged: it keeps the method total for a
    /// provider whose catalog default is not a row of this registry.
    /// </remarks>
    public static CloudTranscriptionModel? GetDefault(CloudTranscriptionProvider provider)
    {
        return GetById(DefaultModelIdFor(provider), provider)
            ?? GetModelsForProvider(provider).FirstOrDefault();
    }

    /// <summary>
    /// The default model id for a provider, with no registry lookup.
    /// </summary>
    /// <remarks>
    /// Split out of <see cref="GetDefault"/> so <see cref="GetById"/> can answer
    /// an empty id without calling back into <see cref="GetDefault"/>, which
    /// would recurse.
    /// </remarks>
    private static string? DefaultModelIdFor(CloudTranscriptionProvider provider)
    {
        var catalogEntryId = CatalogEntryId(provider);
        return catalogEntryId is not null
            ? HyperwhisperCoreMethods.CloudSttDefaultModelId(catalogEntryId)
            : provider switch
            {
                CloudTranscriptionProvider.HyperWhisperCloud => HyperWhisperCloudSentinel.Id,
                CloudTranscriptionProvider.GoogleSpeech => "chirp_3",
                _ => null
            };
    }
}
