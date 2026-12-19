import Foundation

extension CloudTranscriptionModels {
    /// Legacy AssemblyAI model IDs that have been retired. Resolved transparently to their
    /// modern replacements so existing Modes and backups keep working. Every target is a
    /// live row, one hop: the 15 Dec 2026 lineup review removed universal-3-5-pro and its
    /// medical variant, so they and the older Pro ids land on STT-3.7 (medical keeps
    /// medical). PARITY: hw-catalog ASSEMBLYAI_ALIASES.
    private static let legacyAssemblyAIAliases: [String: String] = [
        "universal": "universal-2",
        "slam-1": "assemblyai-stt-3-7",
        "universal-3-pro": "assemblyai-stt-3-7",
        "universal-3-5-pro": "assemblyai-stt-3-7",
        "universal-3-pro-medical": "assemblyai-stt-3-7-medical",
        "universal-3-5-pro-medical": "assemblyai-stt-3-7-medical",
    ]

    /// Resolve a legacy AssemblyAI model ID to its current equivalent. Non-AssemblyAI
    /// and already-current IDs pass through unchanged. AssemblyAI-scoped by design —
    /// do not add aliases for other providers here; give them their own resolver.
    static func resolveAssemblyAIModelAlias(_ id: String) -> String {
        legacyAssemblyAIAliases[id] ?? id
    }

    /// Legacy ElevenLabs model IDs that have been retired. Resolved transparently to
    /// their modern replacements so existing Modes and backups keep working after the
    /// 2026-07-09 retirement of `scribe_v1`.
    private static let legacyElevenLabsAliases: [String: String] = [
        "scribe_v1": "scribe_v2"
    ]

    /// Resolve a legacy ElevenLabs model ID to its current equivalent. Non-ElevenLabs
    /// and already-current IDs pass through unchanged. ElevenLabs-scoped by design —
    /// do not add aliases for other providers here; give them their own resolver.
    static func resolveElevenLabsModelAlias(_ id: String) -> String {
        legacyElevenLabsAliases[id] ?? id
    }

    /// Soniox removes `stt-async-v5` on 2026-12-15 and routes it to `stt-async-v6`,
    /// "fully compatible" at the same price (#3030). Both retired ids land on v6 in
    /// one hop. PARITY: hw-catalog SONIOX_ALIASES, hyperwhisper-cloud stt-models.ts.
    private static let legacySonioxAliases: [String: String] = [
        "stt-async-v4": "stt-async-v6",
        "stt-async-v5": "stt-async-v6",
    ]

    static func resolveSonioxModelAlias(_ id: String) -> String {
        legacySonioxAliases[id] ?? id
    }

    /// Every target must be a model the Cloud catalog's `gemini` entry sells, or the
    /// membership guard judges a migrated mode foreign and swaps its model (#796).
    private static let legacyGeminiAliases: [String: String] = [
        // Repointed from 2.5 Flash Lite when that row left the lineup (Ray's model
        // review, 2026-12-15): no alias may land on a removed id.
        // PARITY: hw-catalog GEMINI_ALIASES.
        "gemini-3.1-flash-lite-preview": "gemini-3.5-flash-lite",
        // Ray's model review (2026-12-15, agreed 2026-12-17) retired both older
        // lite voice rows; 3.5 Flash Lite is the new lite row in every picker and
        // on Cloud. PARITY: hw-catalog GEMINI_ALIASES.
        "gemini-3.1-flash-lite": "gemini-3.5-flash-lite",
        "gemini-2.5-flash-lite": "gemini-3.5-flash-lite",
        // Same price as 3.8 Flash. PARITY: hw-catalog GEMINI_ALIASES.
        "gemini-3.6-flash": "gemini-3.8-flash",
        // The preview Pro row. NOT moved to `gemini-transcribe-1`: a saved mode
        // names the `gemini` provider beside this id, and a model-only alias
        // cannot move it to `geminiTranscribe` (a different endpoint, key slot
        // and eligibility). Under `gemini` a transcribe id goes to
        // :generateContent, which bills the audio and returns empty text.
        // PARITY: hw-catalog GEMINI_ALIASES.
        "gemini-3.1-pro-preview": "gemini-3.8-flash",
        "gemini-2.0-flash": "gemini-3.8-flash",
        // Left the picker 2026-10 for the GA model. PARITY: hw-catalog GEMINI_ALIASES.
        "gemini-3-flash-preview": "gemini-3.8-flash",
        // Google deprecated 2.5 Pro on 2026-11-02 and auto-routes it to 3.8 Flash
        // from 2026-12-01 (#3009); the 2.5 Pro voice row left the picker.
        // PARITY: hw-catalog GEMINI_ALIASES.
        "gemini-2.5-pro": "gemini-3.8-flash",
        // 2.5 Flash goes the same way (#3009): saved ids move to 3.8 Flash at its
        // existing price; the 2.5 Flash voice row left the picker.
        // PARITY: hw-catalog GEMINI_ALIASES.
        "gemini-2.5-flash": "gemini-3.8-flash",
    ]

    static func resolveGeminiModelAlias(_ id: String) -> String {
        legacyGeminiAliases[id] ?? id
    }

    /// OpenAI deprecated these STT ids on 2026-08-26 (shutdown 2027-02-26), and
    /// Ray's model review (2026-12-15, agreed 2026-12-17) removed all four rows,
    /// the dated mini snapshot included, so every one lands on `gpt-transcribe`.
    /// PARITY: hw-catalog OPENAI_ALIASES.
    private static let legacyOpenAIAliases: [String: String] = [
        "whisper-1": "gpt-transcribe",
        "gpt-4o-transcribe": "gpt-transcribe",
        "gpt-4o-mini-transcribe": "gpt-transcribe",
        "gpt-4o-mini-transcribe-2025-12-15": "gpt-transcribe",
    ]

    static func resolveOpenAIModelAlias(_ id: String) -> String {
        legacyOpenAIAliases[id] ?? id
    }

    /// Google released `gemini-transcribe-1` on 2026-12-10 as a drop-in upgrade
    /// of `gemini-3.5-transcribe` (same `/v1beta/interactions` request shape), and
    /// Ray's model review retired the 3.5 row. The live model
    /// `gemini-3.5-transcribe-live` is not touched. PARITY: hw-catalog
    /// GEMINI_TRANSCRIBE_ALIASES, hyperwhisper-cloud stt-models.ts.
    private static let legacyGeminiTranscribeAliases: [String: String] = [
        "gemini-3.5-transcribe": "gemini-transcribe-1",
    ]

    static func resolveGeminiTranscribeModelAlias(_ id: String) -> String {
        legacyGeminiTranscribeAliases[id] ?? id
    }

    /// xAI ended `grok-voice-transcribe-1.0` on 2026-10-02 and routes it to 2.0
    /// at the same price. PARITY: hw-catalog GROK_ALIASES, hyperwhisper-cloud
    /// stt-models.ts `grok.aliases`.
    private static let legacyGrokAliases: [String: String] = [
        "grok-voice-transcribe-1.0": "grok-voice-transcribe-2.0",
    ]

    static func resolveGrokModelAlias(_ id: String) -> String {
        legacyGrokAliases[id] ?? id
    }

    /// Removed Deepgram model IDs and the live row each one lands on. The 25 ids
    /// removed in the 2026-05 catalog cleanup all go to `nova-3-general`; the
    /// 15 Dec 2026 lineup review removed `nova-2-general` and `nova-2-medical`
    /// (and the bare `nova-2`), and a medical id keeps its medical vocabulary.
    /// Matched on the WHOLE id: `nova-2` is not a prefix rule for `nova-2-medical`.
    /// PARITY: hw-catalog DEEPGRAM_ALIASES.
    static let removedDeepgramModelAliases: [String: String] = {
        var map: [String: String] = [:]
        for id in [
            "nova-2-meeting", "nova-2-phonecall", "nova-2-voicemail",
            "nova-2-finance", "nova-2-conversationalai", "nova-2-automotive",
            "nova-2-video", "nova", "nova-phonecall",
            "enhanced-general", "enhanced-meeting", "enhanced-phonecall", "enhanced-finance",
            "base-general", "base-meeting", "base-phonecall", "base-voicemail",
            "base-finance", "base-conversationalai", "base-video",
            "whisper-tiny", "whisper-base", "whisper-small", "whisper-medium", "whisper-large",
            "nova-2", "nova-2-general",
        ] {
            map[id] = "nova-3-general"
        }
        map["nova-2-medical"] = "nova-3-medical"
        return map
    }()

    /// Every removed Deepgram id (the keys of `removedDeepgramModelAliases`).
    static var removedDeepgramModelIds: Set<String> { Set(removedDeepgramModelAliases.keys) }

    /// Resolve a removed Deepgram model ID to its successor. Non-removed IDs
    /// (and `nil`) pass through unchanged. Deepgram-scoped — do not add aliases
    /// for other providers here.
    static func resolveDeepgramModelAlias(_ id: String?) -> String? {
        guard let id else { return nil }
        return removedDeepgramModelAliases[id] ?? id
    }

    /// Mistral retired-row ids. `voxtral-mini-latest` left the lineup in the
    /// 15 Dec 2026 review; Voxtral Mini Transcribe 3 replaced it as the default.
    /// PARITY: hw-catalog MISTRAL_ALIASES.
    private static let legacyMistralAliases: [String: String] = [
        "voxtral-mini-latest": "voxtral-mini-transcribe-3-0",
    ]

    static func resolveMistralModelAlias(_ id: String) -> String {
        legacyMistralAliases[id] ?? id
    }

    /// Azure MAI-Transcribe ids sold through HyperWhisper Cloud (provider
    /// `.microsoftAzureSpeech`, and `.hyperwhisper` modes, which carry the tier's
    /// model id). `mai-transcribe-1.5` left the lineup in the 15 Dec 2026 review.
    /// PARITY: hw-catalog MAI_ALIASES.
    private static let legacyAzureMAIAliases: [String: String] = [
        "mai-transcribe-1.5": "mai-transcribe-2",
    ]

    static func resolveAzureMAIModelAlias(_ id: String) -> String {
        legacyAzureMAIAliases[id] ?? id
    }

    /// Single dispatcher for resolving a (possibly legacy) model ID to its current
    /// equivalent, scoped by provider. PARITY: Windows `ResolveModelAlias(modelId:provider:)`
    /// (`CloudTranscriptionModel.cs`). Every call site that reads a Mode's stored model ID
    /// — not just request-build time — should go through this so a Mode still holding a
    /// retired ID (e.g. ElevenLabs `scribe_v1`) gets migrated wherever it's loaded, not
    /// only where the wire request happens to be built.
    ///
    /// When `provider` is `nil` (the caller doesn't have it handy), every per-provider
    /// resolver runs in sequence — safe because each one's aliases are keyed by IDs scoped
    /// to that provider and don't collide with another provider's model IDs.
    static func resolveModelAlias(_ id: String, provider: CloudProvider?) -> String {
        switch provider {
        case .assemblyAI:
            return resolveAssemblyAIModelAlias(id)
        case .elevenLabs:
            return resolveElevenLabsModelAlias(id)
        case .deepgram:
            return resolveDeepgramModelAlias(id) ?? id
        case .soniox:
            return resolveSonioxModelAlias(id)
        case .gemini:
            return resolveGeminiModelAlias(id)
        case .grok:
            return resolveGrokModelAlias(id)
        case .mistral:
            return resolveMistralModelAlias(id)
        case .openai:
            return resolveOpenAIModelAlias(id)
        case .geminiTranscribe:
            return resolveGeminiTranscribeModelAlias(id)
        case .microsoftAzureSpeech, .hyperwhisper:
            // A HyperWhisper Cloud mode stores the routed tier's model id. Only the
            // MAI table applies: Cloud sells no other retired id under its own
            // provider (same scoping as hw-catalog `model_alias`).
            return resolveAzureMAIModelAlias(id)
        case nil:
            // The OpenAI and Gemini Transcribe keys (`whisper-1`, the
            // `gpt-4o-*transcribe*` ids, `gemini-3.5-transcribe`) appear in no
            // other table and are no other table's target, so their place in the
            // chain cannot collide with another rewrite. PARITY: hw-catalog
            // `resolve_model_alias(_, None)`.
            return resolveDeepgramModelAlias(
                resolveGeminiTranscribeModelAlias(
                    resolveAzureMAIModelAlias(
                        resolveMistralModelAlias(
                            resolveOpenAIModelAlias(
                                resolveGrokModelAlias(
                                    resolveGeminiModelAlias(
                                        resolveSonioxModelAlias(
                                            resolveElevenLabsModelAlias(resolveAssemblyAIModelAlias(id))
                                        )
                                    )
                                )
                            )
                        )
                    )
                )
            ) ?? id
        default:
            return id
        }
    }

    /// The model a HyperWhisper Cloud mode's editor should show for a saved id,
    /// SCOPED TO THE SAVED TIER: the id itself when the tier lists it, else its alias
    /// successor (every table) when the SAME tier lists that, else `nil` and the
    /// caller falls back to the tier default exactly as before. An alias never moves
    /// a mode to a sibling tier: `gemini-2.0-flash` saved under `geminiTranscribe`
    /// aliases to `gemini-3.8-flash`, a row of tier `gemini`, so it is rejected and
    /// the editor shows what the send path runs (the tier default). A removed id
    /// whose successor is in the saved tier opens on it, so `nova-2-medical` under
    /// `deepgramNova3` keeps medical (Codex review rounds 1-2, #3217). Same rule as
    /// the send path (`HyperWhisperCloudProvider`) and Windows / shared .NET.
    static func cloudTierModelId(forSaved savedId: String, tierId: String) -> String? {
        let catalog = CloudSTTCatalog.shared
        let trimmed = savedId.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return nil }
        if catalog.model(forEntryId: tierId, modelId: trimmed) != nil { return trimmed }
        let successor = resolveModelAlias(trimmed, provider: nil)
        return catalog.model(forEntryId: tierId, modelId: successor) != nil ? successor : nil
    }

    /// The model an OWN-KEY request for `provider` puts on the wire for the id a macOS
    /// provider hands the Rust core (the mode's raw `cloudTranscriptionModel`), so the
    /// History label and the Local API `model` field report the id actually sent: a mode
    /// on the removed `nova-2-general` reports `nova-3-general` (#3217 verify).
    ///
    /// Each arm copies its request path's matching rule EXACTLY (case and trimming),
    /// because they differ (#3217 review):
    /// - Deepgram, Mistral (`resolve_model`), and OpenAI, Gemini, Gemini Transcribe
    ///   (#3216; their Swift providers also fold the id first): trim, then the shared
    ///   alias table, whole key, case-insensitive.
    /// - AssemblyAI (`request_params`): the alias table on the id AS PASSED, not trimmed,
    ///   case-insensitive. A `-medical` id is reported whole, as labels name it.
    /// - Soniox (`soniox::resolve_model`): trim, then only the EXACT lowercase
    ///   `stt-async-v4` / `stt-async-v5` become the default; `STT-ASYNC-V5` is sent as is.
    /// - Grok: `GrokSTTProvider` passes no model, so the core sends the catalog default
    ///   whatever the mode stores.
    /// Every other provider's id is returned unchanged. For these eight a blank or
    /// whitespace-only id is the provider default, as their builders treat it. Shared .NET `SharedCoreBridge.ByokWireModelId`
    /// has the same arms (its Grok arm resolves, because the .NET heads send the model).
    static func byokWireModelId(_ builderModelId: String, provider: CloudProvider?) -> String {
        let trimmed = builderModelId.trimmingCharacters(in: .whitespacesAndNewlines)
        guard let provider else { return builderModelId }
        switch provider {
        case .deepgram, .mistral, .assemblyAI, .soniox, .grok, .openai, .gemini, .geminiTranscribe:
            // Each of these builders treats a blank or whitespace-only id as "use the default".
            if trimmed.isEmpty { return defaultModel(for: provider) }
        default:
            return builderModelId
        }
        switch provider {
        case .deepgram, .mistral, .openai, .gemini, .geminiTranscribe:
            return cloudSttResolveModelAlias(modelId: trimmed, provider: provider.rawValue)
        case .assemblyAI:
            return cloudSttResolveModelAlias(modelId: builderModelId, provider: provider.rawValue)
        case .soniox:
            // For a lowercase id the table's case-insensitive match is the builder's exact one.
            return trimmed == trimmed.lowercased()
                ? cloudSttResolveModelAlias(modelId: trimmed, provider: provider.rawValue)
                : trimmed
        case .grok:
            return defaultModel(for: .grok)
        default:
            return builderModelId
        }
    }

    /// Splits a (possibly medical) model ID into the canonical AssemblyAI
    /// `speech_model` value and whether Medical Mode is enabled. Medical Mode
    /// is encoded as a `-medical` suffix on the model ID; the suffix never goes
    /// over the wire — instead `domain: "medical-v1"` is added to the request
    /// body. Legacy aliases are resolved first.
    static func assemblyAIRequestParams(for id: String) -> (speechModel: String, medical: Bool) {
        let resolved = resolveAssemblyAIModelAlias(id)
        if resolved.hasSuffix("-medical") {
            return (String(resolved.dropLast("-medical".count)), true)
        }
        return (resolved, false)
    }
}
