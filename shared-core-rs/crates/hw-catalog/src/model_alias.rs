//! Legacy cloud-STT **model id** aliases.
//!
//! Parity source: `CloudTranscriptionModels.ResolveModelAlias` and its five
//! per-provider dictionaries in
//! `app/windows/HyperWhisper/Models/CloudTranscriptionModel.cs` — which now
//! delegate here, so this file is the only copy.
//!
//! Unlike the tier/provider `migrateFrom` data, these tables have **no catalog
//! backing**: `cloud-stt-catalog.json` carries no per-model alias list, so the
//! Windows dictionaries were the sole source of truth. They are ported verbatim
//! (including the case-insensitive lookup and the exact fallthrough order) so a
//! backup written by any shipping build keeps resolving onto current model ids.
//!
//! Matching is case-insensitive on the WHOLE trimmed-free key: the C# tables use
//! `StringComparer.OrdinalIgnoreCase` and do no trimming, so neither do we.

/// Legacy AssemblyAI model ids. `"universal"` → `"universal-2"` (same
/// multilingual behavior). The Universal-3 ids and `"slam-1"` were retired on
/// 2026-05-11 and moved to Universal-3.5 Pro; AssemblyAI then deprecated
/// Universal-3.5 Pro in favour of STT-3.7 (`assemblyai-stt-3-7`, 2026-11-18,
/// same $0.21/hr and add-on prices), and the 15 Dec 2026 lineup review removed
/// its rows. Every Pro-tier id now lands on STT-3.7 in ONE hop (no alias targets
/// another alias key; `alias_targets_are_never_alias_keys` pins it), and each
/// `-medical` id on `assemblyai-stt-3-7-medical`. Whole-key match: the plain and
/// `-medical` keys are distinct rows, never a prefix of each other.
const ASSEMBLYAI_ALIASES: &[(&str, &str)] = &[
    ("universal", "universal-2"),
    ("slam-1", "assemblyai-stt-3-7"),
    ("universal-3-pro", "assemblyai-stt-3-7"),
    ("universal-3-pro-medical", "assemblyai-stt-3-7-medical"),
    ("universal-3-5-pro", "assemblyai-stt-3-7"),
    ("universal-3-5-pro-medical", "assemblyai-stt-3-7-medical"),
];

/// Legacy ElevenLabs model ids retired by ElevenLabs. `scribe_v1` was retired
/// 2026-07-09; `scribe_v2` is the direct successor.
const ELEVENLABS_ALIASES: &[(&str, &str)] = &[("scribe_v1", "scribe_v2")];

/// Legacy Windows Deepgram ids used before the catalog mirrored the macOS
/// domain-specific ids, plus the 25 ids removed in the 2026-05 catalog cleanup
/// and the two Nova 2 rows removed in the 15 Dec 2026 lineup review. Removed ids
/// collapse to `nova-3-general`, except `nova-2-medical`, which keeps its domain
/// on `nova-3-medical` (same $0.0055/min Cloud rate), so existing modes,
/// settings and backups continue to resolve.
const DEEPGRAM_ALIASES: &[(&str, &str)] = &[
    // Pre-cleanup short aliases. `enhanced` and `base` previously resolved to
    // their `-general` siblings, but those were removed in the cleanup, so they
    // now collapse straight to Nova 3 General.
    ("nova-3", "nova-3-general"),
    // `nova-2` pointed at `nova-2-general` until that row was removed; it now
    // goes straight to the successor so no alias lands on a removed id.
    ("nova-2", "nova-3-general"),
    // 15 Dec 2026 lineup review: the last two Nova 2 rows.
    ("nova-2-general", "nova-3-general"),
    ("nova-2-medical", "nova-3-medical"),
    ("enhanced", "nova-3-general"),
    ("base", "nova-3-general"),
    // 2026-05 cleanup — every removed id maps to Nova 3 General.
    ("nova-2-meeting", "nova-3-general"),
    ("nova-2-phonecall", "nova-3-general"),
    ("nova-2-voicemail", "nova-3-general"),
    ("nova-2-finance", "nova-3-general"),
    ("nova-2-conversationalai", "nova-3-general"),
    ("nova-2-automotive", "nova-3-general"),
    ("nova-2-video", "nova-3-general"),
    ("nova", "nova-3-general"),
    ("nova-phonecall", "nova-3-general"),
    ("enhanced-general", "nova-3-general"),
    ("enhanced-meeting", "nova-3-general"),
    ("enhanced-phonecall", "nova-3-general"),
    ("enhanced-finance", "nova-3-general"),
    ("base-general", "nova-3-general"),
    ("base-meeting", "nova-3-general"),
    ("base-phonecall", "nova-3-general"),
    ("base-voicemail", "nova-3-general"),
    ("base-finance", "nova-3-general"),
    ("base-conversationalai", "nova-3-general"),
    ("base-video", "nova-3-general"),
    ("whisper-tiny", "nova-3-general"),
    ("whisper-base", "nova-3-general"),
    ("whisper-small", "nova-3-general"),
    ("whisper-medium", "nova-3-general"),
    ("whisper-large", "nova-3-general"),
];

/// Soniox removes `stt-async-v5` on 2026-12-15 and routes it to `stt-async-v6`,
/// "fully compatible" at the same price (#3030). Both retired ids land on v6 in
/// one hop. PARITY: macOS `legacySonioxAliases`, hyperwhisper-cloud stt-models.ts.
const SONIOX_ALIASES: &[(&str, &str)] = &[
    ("stt-async-v4", "stt-async-v6"),
    ("stt-async-v5", "stt-async-v6"),
];

/// Every target must be a model the `gemini` catalog entry sells: a mapping onto
/// an id the catalog lacks is judged foreign by the membership guard, which then
/// swaps in a different model (#796). `alias_targets_are_catalogued` pins it.
const GEMINI_ALIASES: &[(&str, &str)] = &[
    // The sold lite model. #1580 moves this to 3.5 Flash Lite once that is sold.
    ("gemini-3.1-flash-lite-preview", "gemini-2.5-flash-lite"),
    // The Gemini default since #1430; Google now limits 2.5 Flash to past users.
    ("gemini-2.0-flash", "gemini-3.8-flash"),
    // The preview left the pickers in 2026-10. ONE target on every route:
    // HyperWhisper Cloud serves 3.8 Flash but not 3.6 (an unknown model there is a
    // 400), and a head that resolves with no provider lands here too. 3.8 Flash is
    // also a row in every BYOK picker. PARITY: macOS legacyGeminiAliases and the
    // post-processing tables, Windows MigrateModelId, shared-dotnet Migrate, and
    // hyperwhisper-cloud stt-models.ts.
    ("gemini-3-flash-preview", "gemini-3.8-flash"),
    // Google deprecated 2.5 Pro on 2026-11-02 and auto-routes it to 3.8 Flash from
    // 2026-12-01 (#3009). The 2.5 Pro voice row is gone from every picker; 3.8
    // Flash is cheaper on Cloud ($0.0030/min reserved vs $0.0075). Same PARITY
    // list as the entry above.
    ("gemini-2.5-pro", "gemini-3.8-flash"),
    // Google deprecated 2.5 Flash on the same date. Its named successor (3.5
    // Flash Lite) is not a Gemini STT row anywhere, so Ray chose 3.8 Flash at its
    // existing price (#3009, 2026-11-25); the 2.5 Flash voice row is gone too.
    ("gemini-2.5-flash", "gemini-3.8-flash"),
];

/// OpenAI STT ids deprecated 2026-08-26, shutdown 2027-02-26
/// (developers.openai.com/api/docs/deprecations). OpenAI names `gpt-transcribe`
/// and `gpt-4o-mini-transcribe-2025-12-15` as the replacements, and both are
/// already picker rows on macOS and Windows.
///
/// `openai` was a KNOWN provider with NO table, so all three ids passed through
/// unchanged and nothing migrated a saved mode off them. This table is the
/// alias half of the retirement; the three picker rows stay for now and come out
/// a release later, once a shipped build has had the chance to rewrite settings.
///
/// The targets keep each id in its own price tier, so a migrated mode does not
/// silently get more expensive: the two $0.006/min ids go to `gpt-transcribe`
/// ($0.0045/min, flat per-audio-minute like `whisper-1` was), and the
/// $0.003/min mini id goes to its own dated snapshot at the same rate.
const OPENAI_ALIASES: &[(&str, &str)] = &[
    ("whisper-1", "gpt-transcribe"),
    ("gpt-4o-transcribe", "gpt-transcribe"),
    ("gpt-4o-mini-transcribe", "gpt-4o-mini-transcribe-2025-12-15"),
];

/// xAI Grok STT ids. xAI ended `grok-voice-transcribe-1.0` on 2026-10-02 and
/// routes every request for it to `grok-voice-transcribe-2.0` at the same price
/// (docs.x.ai release notes), so the 1.0 picker row is gone and a saved mode or
/// backup still naming it moves to 2.0 instead of falling to the first row.
/// The target is no dearer: both rows were $0.00167/min.
const GROK_ALIASES: &[(&str, &str)] = &[("grok-voice-transcribe-1.0", "grok-voice-transcribe-2.0")];

/// Mistral Voxtral STT ids. `voxtral-mini-latest` (Voxtral Mini Transcribe 2)
/// left every picker in the 15 Dec 2026 lineup review; its successor is
/// Voxtral Mini Transcribe 3 (`voxtral-mini-transcribe-3-0`, Public Preview,
/// docs.mistral.ai/models/voxtral-mini-transcribe-3-0), the new Mistral default
/// on BYOK and Cloud. PARITY: macOS / Windows Mistral alias tables and the
/// `aliases` map on the mistral provider in hyperwhisper-cloud stt-models.ts.
const MISTRAL_ALIASES: &[(&str, &str)] = &[("voxtral-mini-latest", "voxtral-mini-transcribe-3-0")];

/// Microsoft MAI-Transcribe ids (HyperWhisper Cloud only, no BYOK).
/// `mai-transcribe-1.5` left the Cloud picker in the 15 Dec 2026 lineup review;
/// `mai-transcribe-2` is its successor and the `azureMaiTranscribe` default. A
/// saved MAI id sits on a mode whose provider is `hyperwhisper` (or, before the
/// fold, the legacy standalone `microsoftAzureSpeech`), so this table is
/// consulted for both of those providers as well as in the chain arm.
const MAI_ALIASES: &[(&str, &str)] = &[("mai-transcribe-1.5", "mai-transcribe-2")];

/// Resolve a legacy AssemblyAI model id to its current equivalent. Non-AssemblyAI
/// and already-current ids pass through unchanged.
pub fn resolve_assemblyai_model_alias(model_id: &str) -> String {
    resolve_in(ASSEMBLYAI_ALIASES, model_id)
}

/// Resolve a legacy ElevenLabs model id to its current equivalent.
pub fn resolve_elevenlabs_model_alias(model_id: &str) -> String {
    resolve_in(ELEVENLABS_ALIASES, model_id)
}

/// Resolve a legacy Deepgram model id to its current equivalent.
pub fn resolve_deepgram_model_alias(model_id: &str) -> String {
    resolve_in(DEEPGRAM_ALIASES, model_id)
}

/// Resolve a legacy Soniox model id to its current equivalent.
pub fn resolve_soniox_model_alias(model_id: &str) -> String {
    resolve_in(SONIOX_ALIASES, model_id)
}

/// Resolve a legacy Gemini model id to its current equivalent.
pub fn resolve_gemini_model_alias(model_id: &str) -> String {
    resolve_in(GEMINI_ALIASES, model_id)
}

/// Resolve a deprecated OpenAI STT model id to its current equivalent.
pub fn resolve_openai_model_alias(model_id: &str) -> String {
    resolve_in(OPENAI_ALIASES, model_id)
}

/// Resolve a retired xAI Grok STT model id to its current equivalent.
pub fn resolve_grok_model_alias(model_id: &str) -> String {
    resolve_in(GROK_ALIASES, model_id)
}

/// Resolve a retired Mistral Voxtral STT model id to its current equivalent.
pub fn resolve_mistral_model_alias(model_id: &str) -> String {
    resolve_in(MISTRAL_ALIASES, model_id)
}

/// Resolve a retired Microsoft MAI-Transcribe model id to its current
/// equivalent.
pub fn resolve_mai_model_alias(model_id: &str) -> String {
    resolve_in(MAI_ALIASES, model_id)
}

fn resolve_in(table: &[(&str, &str)], model_id: &str) -> String {
    if model_id.is_empty() {
        return String::new();
    }
    table
        .iter()
        .find(|(alias, _)| alias.eq_ignore_ascii_case(model_id))
        .map(|(_, canonical)| (*canonical).to_string())
        .unwrap_or_else(|| model_id.to_string())
}

/// Cloud-STT provider identifiers that the Windows `CloudTranscriptionProvider`
/// enum knows. Anything outside this list parses to `CloudTranscriptionProvider
/// .None` on Windows, which shares the chain-everything arm with a C# `null`
/// provider — so an unknown identifier must behave like "provider unknown", NOT
/// like a known provider without an alias table.
const KNOWN_PROVIDER_IDS: &[&str] = &[
    "openai",
    "groq",
    "deepgram",
    "assemblyai",
    "elevenlabs",
    "mistral",
    "soniox",
    "hyperwhisper",
    "gemini",
    "grok",
    "microsoftazurespeech",
    "googlespeech",
    "meta",
];

/// The alias pass for a HyperWhisper Cloud mode's saved model id: every table
/// except OpenAI, in the chain order. Each table's keys are ids no other table
/// names, so the order cannot change a result. OpenAI is left out because its
/// keys are still live Cloud rows (`whisper-1` is the Cloud `openaiWhisper`
/// tier's own model); the Cloud server serves its own OpenAI aliases.
pub fn resolve_cloud_mode_model_alias(model_id: &str) -> String {
    resolve_mai_model_alias(&resolve_mistral_model_alias(&resolve_grok_model_alias(
        &resolve_gemini_model_alias(&resolve_soniox_model_alias(&resolve_deepgram_model_alias(
            &resolve_assemblyai_model_alias(&resolve_elevenlabs_model_alias(model_id)),
        ))),
    )))
}

/// Resolve provider-specific model aliases before display, import or request
/// configuration. Mirrors `CloudTranscriptionModels.ResolveModelAlias` exactly:
///
/// - an empty `model_id` is returned unchanged (no table is consulted);
/// - a provider with its own table uses only that table;
/// - a KNOWN provider without a table passes the id through unchanged;
/// - `None`, an empty provider, or an UNKNOWN provider identifier chains every
///   table in the C# nesting order — ElevenLabs, AssemblyAI, Deepgram, Soniox,
///   Gemini, then OpenAI — because `CloudTranscriptionProviderExtensions
///   .FromIdentifier` returns the concrete `None` enum value for an unrecognized
///   string and the C# `null or CloudTranscriptionProvider.None` arm chains
///   everything.
///
/// OpenAI is the one table added after the C# dictionaries were folded into this
/// file, so it has no C# nesting position to mirror. It goes outermost. That is
/// safe because its three keys (`whisper-1`, `gpt-4o-transcribe`,
/// `gpt-4o-mini-transcribe`) appear in no other table and are no other table's
/// target, so the pass cannot collide with an earlier rewrite in either
/// direction. It is in the chain at all because a restored backup is exactly the
/// case this module exists for, and a backup can carry a model id with no
/// provider beside it.
///
/// Grok was added after OpenAI on the same terms and goes outside it: its one
/// key and target are `grok-voice-transcribe-*` ids no other table names
/// (`added_keys_collide_with_no_other_table` pins it). Mistral and MAI followed
/// (15 Dec 2026 lineup review) on the same terms, outermost.
///
/// `microsoftazurespeech` consults ONLY the MAI table (MAI models are
/// Cloud-only, so a legacy standalone Azure mode can hold nothing else).
///
/// `hyperwhisper` (a HyperWhisper Cloud mode, whose model id is a Cloud catalog
/// id of ANY routed vendor) chains every table EXCEPT OpenAI — see
/// [`resolve_cloud_mode_model_alias`]. Cloud sold `nova-2-medical`,
/// `universal-3-5-pro`, `voxtral-mini-latest` and `mai-transcribe-1.5`, so a
/// Cloud mode can hold any of them; OpenAI stays out because its alias keys
/// (`whisper-1`, `gpt-4o-transcribe`, `gpt-4o-mini-transcribe`) are still live
/// Cloud rows that must not be rewritten.
pub fn resolve_model_alias(model_id: &str, provider: Option<&str>) -> String {
    if model_id.is_empty() {
        return String::new();
    }

    let provider_key = provider.map(|p| p.to_ascii_lowercase());
    match provider_key.as_deref() {
        Some("assemblyai") => resolve_assemblyai_model_alias(model_id),
        Some("deepgram") => resolve_deepgram_model_alias(model_id),
        Some("elevenlabs") => resolve_elevenlabs_model_alias(model_id),
        Some("soniox") => resolve_soniox_model_alias(model_id),
        Some("gemini") => resolve_gemini_model_alias(model_id),
        Some("openai") => resolve_openai_model_alias(model_id),
        Some("grok") => resolve_grok_model_alias(model_id),
        Some("mistral") => resolve_mistral_model_alias(model_id),
        Some("microsoftazurespeech") => resolve_mai_model_alias(model_id),
        Some("hyperwhisper") => resolve_cloud_mode_model_alias(model_id),
        // Known provider with no alias table → pass through.
        Some(p) if KNOWN_PROVIDER_IDS.contains(&p) => model_id.to_string(),
        // `null` / `None` / unrecognized → chain everything, innermost first.
        _ => resolve_mai_model_alias(&resolve_mistral_model_alias(&resolve_grok_model_alias(
            &resolve_openai_model_alias(&resolve_gemini_model_alias(&resolve_soniox_model_alias(
                &resolve_deepgram_model_alias(&resolve_assemblyai_model_alias(
                    &resolve_elevenlabs_model_alias(model_id),
                )),
            ))),
        ))),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn empty_model_id_passes_through() {
        assert_eq!(resolve_model_alias("", Some("deepgram")), "");
        assert_eq!(resolve_model_alias("", None), "");
    }

    #[test]
    fn provider_scoped_tables() {
        assert_eq!(
            resolve_model_alias("universal-3-pro", Some("assemblyai")),
            "assemblyai-stt-3-7"
        );
        assert_eq!(resolve_model_alias("nova-2", Some("deepgram")), "nova-3-general");
        assert_eq!(resolve_model_alias("scribe_v1", Some("elevenlabs")), "scribe_v2");
        assert_eq!(
            resolve_model_alias("stt-async-v4", Some("soniox")),
            "stt-async-v6"
        );
        assert_eq!(
            resolve_model_alias("stt-async-v5", Some("soniox")),
            "stt-async-v6"
        );
        assert_eq!(
            resolve_model_alias("gemini-2.5-pro", Some("gemini")),
            "gemini-3.8-flash"
        );
        assert_eq!(resolve_model_alias("gemini-2.5-pro", None), "gemini-3.8-flash");
        assert_eq!(
            resolve_model_alias("gemini-2.5-flash", Some("gemini")),
            "gemini-3.8-flash"
        );
        assert_eq!(resolve_model_alias("gemini-2.5-flash", None), "gemini-3.8-flash");
        // 2.5 Flash Lite is not deprecated and must not move.
        assert_eq!(
            resolve_model_alias("gemini-2.5-flash-lite", Some("gemini")),
            "gemini-2.5-flash-lite"
        );
        assert_eq!(
            resolve_model_alias("gemini-2.0-flash", Some("gemini")),
            "gemini-3.8-flash"
        );
        assert_eq!(
            resolve_model_alias("gemini-3.1-flash-lite-preview", Some("gemini")),
            "gemini-2.5-flash-lite"
        );
        assert_eq!(
            resolve_model_alias("gemini-3-flash-preview", Some("gemini")),
            "gemini-3.8-flash"
        );
        assert_eq!(
            resolve_model_alias("gemini-3-flash-preview", None),
            "gemini-3.8-flash"
        );
    }

    #[test]
    fn case_insensitive_like_the_csharp_dictionaries() {
        assert_eq!(resolve_model_alias("NOVA-2", Some("deepgram")), "nova-3-general");
        assert_eq!(resolve_model_alias("Scribe_V1", Some("ElevenLabs")), "scribe_v2");
    }

    #[test]
    fn openai_stt_deprecations_resolve() {
        // Deprecated 2026-08-26, shutdown 2027-02-26. Before this table `openai`
        // was a known provider with no table, so all three passed through and no
        // saved mode ever migrated off them.
        assert_eq!(resolve_model_alias("whisper-1", Some("openai")), "gpt-transcribe");
        assert_eq!(
            resolve_model_alias("gpt-4o-transcribe", Some("openai")),
            "gpt-transcribe"
        );
        assert_eq!(
            resolve_model_alias("gpt-4o-mini-transcribe", Some("openai")),
            "gpt-4o-mini-transcribe-2025-12-15"
        );
        // Case-insensitive like every other table.
        assert_eq!(resolve_model_alias("Whisper-1", Some("OpenAI")), "gpt-transcribe");
        // The replacements are already current and must not rewrite again — a
        // second hop would be a loop.
        assert_eq!(resolve_model_alias("gpt-transcribe", Some("openai")), "gpt-transcribe");
        assert_eq!(
            resolve_model_alias("gpt-4o-mini-transcribe-2025-12-15", Some("openai")),
            "gpt-4o-mini-transcribe-2025-12-15"
        );
        // A backup can carry the id with no provider beside it.
        assert_eq!(resolve_model_alias("whisper-1", None), "gpt-transcribe");
        // An unrelated openai id still passes through.
        assert_eq!(resolve_model_alias("nova-2", Some("openai")), "nova-2");
    }

    #[test]
    fn added_keys_collide_with_no_other_table() {
        // The chain arm applies OPENAI_ALIASES and then GROK_ALIASES outermost.
        // That is only safe while their keys are absent from every other table
        // and are no other table's target, so pin it rather than trusting a
        // future edit to remember.
        let all: &[(&str, &[(&str, &str)])] = &[
            ("assemblyai", ASSEMBLYAI_ALIASES),
            ("elevenlabs", ELEVENLABS_ALIASES),
            ("deepgram", DEEPGRAM_ALIASES),
            ("soniox", SONIOX_ALIASES),
            ("gemini", GEMINI_ALIASES),
            ("openai", OPENAI_ALIASES),
            ("grok", GROK_ALIASES),
            ("mistral", MISTRAL_ALIASES),
            ("mai", MAI_ALIASES),
        ];
        for (name, outer) in [
            ("openai", OPENAI_ALIASES),
            ("grok", GROK_ALIASES),
            ("mistral", MISTRAL_ALIASES),
            ("mai", MAI_ALIASES),
        ] {
            for (key, target) in outer {
                for (other_name, table) in all {
                    if *other_name == name {
                        continue;
                    }
                    for (other_key, other_target) in *table {
                        assert_ne!(key, other_key, "{key} is also a key in {other_name}");
                        assert_ne!(key, other_target, "{key} is {other_name}'s target");
                        assert_ne!(target, other_key, "{target} is {other_name}'s key");
                    }
                }
            }
        }
    }

    #[test]
    fn retired_grok_stt_resolves_to_2_0() {
        // xAI ended 1.0 on 2026-10-02 and reroutes it to 2.0 at the same price.
        assert_eq!(
            resolve_model_alias("grok-voice-transcribe-1.0", Some("grok")),
            "grok-voice-transcribe-2.0"
        );
        // A backup can carry the id with no provider beside it.
        assert_eq!(
            resolve_model_alias("grok-voice-transcribe-1.0", None),
            "grok-voice-transcribe-2.0"
        );
        assert_eq!(
            resolve_model_alias("Grok-Voice-Transcribe-1.0", Some("Grok")),
            "grok-voice-transcribe-2.0"
        );
        // 2.0 is current and must not hop again; the pre-2026-09-19 empty id
        // stays empty (the catalog's legacy-blank rule owns it).
        assert_eq!(
            resolve_model_alias("grok-voice-transcribe-2.0", Some("grok")),
            "grok-voice-transcribe-2.0"
        );
        assert_eq!(resolve_model_alias("", Some("grok")), "");
        // Grok's table is scoped: another provider's id passes through.
        assert_eq!(resolve_model_alias("nova-2", Some("grok")), "nova-2");
    }

    /// Every alias target, keyed by the catalog entry that sells that
    /// provider's models. An alias onto an id the entry lacks is a dead end: the
    /// membership guard judges the migrated mode foreign and swaps its model
    /// (#796).
    fn tables_by_catalog_entry() -> Vec<(&'static str, &'static [(&'static str, &'static str)])> {
        vec![
            ("assemblyAI", ASSEMBLYAI_ALIASES),
            ("elevenLabsScribeV2", ELEVENLABS_ALIASES),
            ("deepgramNova3", DEEPGRAM_ALIASES),
            ("soniox", SONIOX_ALIASES),
            ("gemini", GEMINI_ALIASES),
            ("openaiWhisper", OPENAI_ALIASES),
            ("grokStt", GROK_ALIASES),
            ("mistralVoxtral", MISTRAL_ALIASES),
            ("azureMaiTranscribe", MAI_ALIASES),
        ]
    }

    /// BYOK-only targets with no cloud-stt-catalog row. The Cloud tier sells
    /// AssemblyAI medical as an add-on on `assemblyai-stt-3-7`, not as its own
    /// model, while both BYOK pickers carry `assemblyai-stt-3-7-medical` as a
    /// row. `byok_only_targets_are_models_catalog_rows` pins that they ARE live
    /// rows in shared-models/models-catalog.json.
    const BYOK_ONLY_TARGETS: &[&str] = &["assemblyai-stt-3-7-medical"];

    fn uncatalogued_targets(catalog: &crate::cloud_stt::CloudSttCatalog) -> Vec<String> {
        let mut missing = Vec::new();
        for (entry_id, table) in tables_by_catalog_entry() {
            let models = catalog.models(entry_id);
            assert!(!models.is_empty(), "catalog entry {entry_id} has no models");
            for (alias, target) in table {
                if BYOK_ONLY_TARGETS.contains(target) {
                    continue;
                }
                if !models.iter().any(|m| m.id == *target) {
                    missing.push(format!("{entry_id}: {alias} -> {target}"));
                }
            }
        }
        missing
    }

    #[test]
    fn alias_targets_are_catalogued() {
        let catalog = crate::cloud_stt::CloudSttCatalog::embedded()
            .expect("embedded cloud-stt-catalog.json must parse");
        let missing = uncatalogued_targets(&catalog);
        assert!(
            missing.is_empty(),
            "alias targets missing from cloud-stt-catalog.json: {missing:?}"
        );
    }

    #[test]
    fn alias_target_guard_fails_when_a_target_leaves_the_catalog() {
        // Prove the guard is not vacuous: drop each Gemini target from the
        // catalog JSON and the guard must name it.
        for (_, target) in GEMINI_ALIASES {
            let mut json: serde_json::Value =
                serde_json::from_str(crate::CLOUD_STT_CATALOG).expect("catalog JSON");
            let gemini = json["providers"]
                .as_array_mut()
                .expect("providers")
                .iter_mut()
                .find(|p| p["id"] == "gemini")
                .expect("gemini entry");
            gemini["models"]
                .as_array_mut()
                .expect("models")
                .retain(|m| m["id"] != *target);
            let catalog = crate::cloud_stt::CloudSttCatalog::parse(&json.to_string())
                .expect("trimmed catalog must parse");
            let missing = uncatalogued_targets(&catalog);
            assert!(
                missing.iter().any(|m| m.ends_with(&format!("-> {target}"))),
                "removing {target} went unnoticed: {missing:?}"
            );
        }
    }

    #[test]
    fn known_provider_without_a_table_passes_through() {
        // Windows' `_ => modelId` arm.
        assert_eq!(resolve_model_alias("nova-2", Some("groq")), "nova-2");
        assert_eq!(resolve_model_alias("scribe_v1", Some("googlespeech")), "scribe_v1");
        assert_eq!(
            resolve_model_alias("nova-2", Some("meta")),
            "nova-2",
            "canonical Meta is recognized without exposing a picker row"
        );
        assert_eq!(
            resolve_model_alias("nova-2", Some("microsoftAzureSpeech")),
            "nova-2",
            "the Azure arm consults only the MAI table"
        );
    }

    #[test]
    fn unknown_and_absent_provider_chain_everything() {
        // `FromIdentifier` maps an unrecognized string to the `None` enum value,
        // which shares the chain-everything arm with a C# `null` provider.
        assert_eq!(resolve_model_alias("nova-2", None), "nova-3-general");
        assert_eq!(resolve_model_alias("nova-2", Some("notaprovider")), "nova-3-general");
        assert_eq!(resolve_model_alias("scribe_v1", None), "scribe_v2");
        assert_eq!(resolve_model_alias("stt-async-v4", None), "stt-async-v6");
        assert_eq!(resolve_model_alias("stt-async-v5", None), "stt-async-v6");
        assert_eq!(resolve_model_alias("universal", None), "universal-2");
    }

    #[test]
    fn unknown_model_id_passes_through() {
        assert_eq!(resolve_model_alias("nova-9-imaginary", Some("deepgram")), "nova-9-imaginary");
        assert_eq!(resolve_model_alias("nova-9-imaginary", None), "nova-9-imaginary");
    }

    #[test]
    fn chain_order_matches_the_csharp_nesting() {
        // "universal" is an AssemblyAI alias only; the ElevenLabs pass runs first
        // and leaves it alone, then AssemblyAI rewrites it, and the remaining
        // passes leave "universal-2" alone.
        assert_eq!(resolve_model_alias("universal", None), "universal-2");
    }
    /// Every table, keyed by a name, for the cross-table guards below.
    fn all_tables() -> Vec<(&'static str, &'static [(&'static str, &'static str)])> {
        vec![
            ("assemblyai", ASSEMBLYAI_ALIASES),
            ("elevenlabs", ELEVENLABS_ALIASES),
            ("deepgram", DEEPGRAM_ALIASES),
            ("soniox", SONIOX_ALIASES),
            ("gemini", GEMINI_ALIASES),
            ("openai", OPENAI_ALIASES),
            ("grok", GROK_ALIASES),
            ("mistral", MISTRAL_ALIASES),
            ("mai", MAI_ALIASES),
        ]
    }

    #[test]
    fn lineup_review_2026_12_removed_ids_resolve_to_their_successors() {
        // Ray's 15 Dec 2026 lineup review. Each removed id is an alias key onto
        // its successor, scoped to its provider AND through the chain arm (a
        // backup can carry the id with no provider beside it).
        let cases: &[(&str, &str, &str)] = &[
            ("assemblyai", "universal-3-5-pro", "assemblyai-stt-3-7"),
            ("assemblyai", "universal-3-5-pro-medical", "assemblyai-stt-3-7-medical"),
            ("assemblyai", "slam-1", "assemblyai-stt-3-7"),
            ("assemblyai", "universal-3-pro", "assemblyai-stt-3-7"),
            ("assemblyai", "universal-3-pro-medical", "assemblyai-stt-3-7-medical"),
            ("deepgram", "nova-2-general", "nova-3-general"),
            ("deepgram", "nova-2-medical", "nova-3-medical"),
            ("deepgram", "nova-2", "nova-3-general"),
            ("mistral", "voxtral-mini-latest", "voxtral-mini-transcribe-3-0"),
            ("microsoftAzureSpeech", "mai-transcribe-1.5", "mai-transcribe-2"),
            ("hyperwhisper", "mai-transcribe-1.5", "mai-transcribe-2"),
            ("elevenlabs", "scribe_v1", "scribe_v2"),
        ];
        for (provider, from, to) in cases {
            assert_eq!(resolve_model_alias(from, Some(provider)), *to, "{provider}/{from}");
            assert_eq!(resolve_model_alias(from, None), *to, "chain arm: {from}");
        }
    }

    #[test]
    fn exact_ids_are_not_prefix_matched() {
        // Prefix traps: a removed id that is a prefix of a live one (or the
        // reverse) must not drag the live one along. Matching is whole-key.
        // `nova-2` and `nova-2-general` are separate keys onto the same target;
        // a live `nova-2-*` id that is in no table passes through untouched.
        assert_eq!(resolve_model_alias("nova-2-general", Some("deepgram")), "nova-3-general");
        assert_eq!(resolve_model_alias("nova-2-medical", Some("deepgram")), "nova-3-medical");
        assert_eq!(resolve_model_alias("nova-2-drivethru", Some("deepgram")), "nova-2-drivethru");
        assert_eq!(resolve_model_alias("nova-3-general", Some("deepgram")), "nova-3-general");
        assert_eq!(resolve_model_alias("nova-3-medical", Some("deepgram")), "nova-3-medical");
        // The medical key keeps the medical domain; the plain key does not.
        assert_eq!(
            resolve_model_alias("universal-3-5-pro-medical", Some("assemblyai")),
            "assemblyai-stt-3-7-medical"
        );
        assert_eq!(
            resolve_model_alias("universal-3-5-pro", Some("assemblyai")),
            "assemblyai-stt-3-7"
        );
        // The successors are current and never hop again (that would be a loop).
        for live in ["assemblyai-stt-3-7", "assemblyai-stt-3-7-medical", "universal-2", "universal-2-medical"] {
            assert_eq!(resolve_model_alias(live, Some("assemblyai")), live);
            assert_eq!(resolve_model_alias(live, None), live);
        }
        assert_eq!(
            resolve_model_alias("voxtral-mini-transcribe-3-0", Some("mistral")),
            "voxtral-mini-transcribe-3-0"
        );
        assert_eq!(
            resolve_model_alias("voxtral-small-transcribe-3", Some("mistral")),
            "voxtral-small-transcribe-3"
        );
        // `mai-transcribe-2` is a prefix of the new `mai-transcribe-2.5`; neither moves.
        for live in ["mai-transcribe-2", "mai-transcribe-2.5"] {
            assert_eq!(resolve_model_alias(live, Some("hyperwhisper")), live);
            assert_eq!(resolve_model_alias(live, None), live);
        }
        // Case-insensitive like every table, still whole-key.
        assert_eq!(
            resolve_model_alias("Universal-3-5-Pro", Some("AssemblyAI")),
            "assemblyai-stt-3-7"
        );
    }

    #[test]
    fn hyperwhisper_arm_skips_only_the_openai_table() {
        // `whisper-1` is an OpenAI BYOK alias key but still a live Cloud row, so
        // a Cloud mode carrying it must not move. Every other table applies: a
        // Cloud mode can hold any retired Cloud id (Codex review, #3217).
        assert_eq!(resolve_model_alias("whisper-1", Some("hyperwhisper")), "whisper-1");
        assert_eq!(resolve_model_alias("nova-2-general", Some("hyperwhisper")), "nova-3-general");
        for (alias, _) in OPENAI_ALIASES {
            assert_eq!(resolve_model_alias(alias, Some("hyperwhisper")), *alias);
        }
    }

    /// A HyperWhisper Cloud mode saved with any id the 15 Dec 2026 review removed
    /// lands on its successor (medical stays medical); ids that are still live
    /// Cloud rows are never rewritten.
    #[test]
    fn hyperwhisper_provider_resolves_every_removed_cloud_id() {
        for (saved, expected) in [
            ("nova-2-medical", "nova-3-medical"),
            ("nova-2-general", "nova-3-general"),
            ("nova-2", "nova-3-general"),
            ("universal-3-5-pro", "assemblyai-stt-3-7"),
            ("universal-3-pro", "assemblyai-stt-3-7"),
            ("universal-3-5-pro-medical", "assemblyai-stt-3-7-medical"),
            ("voxtral-mini-latest", "voxtral-mini-transcribe-3-0"),
            ("mai-transcribe-1.5", "mai-transcribe-2"),
            ("scribe_v1", "scribe_v2"),
        ] {
            assert_eq!(resolve_model_alias(saved, Some("hyperwhisper")), expected, "{saved}");
        }
        for live in [
            "whisper-1",
            "gpt-4o-transcribe",
            "gpt-4o-mini-transcribe",
            "nova-3-medical",
            "mai-transcribe-2",
            "mai-transcribe-2.5",
            "universal-2",
        ] {
            assert_eq!(resolve_model_alias(live, Some("hyperwhisper")), live, "{live}");
        }
        // The standalone Azure provider still consults only the MAI table.
        assert_eq!(
            resolve_model_alias("nova-2-medical", Some("microsoftazurespeech")),
            "nova-2-medical"
        );
    }

    #[test]
    fn alias_targets_are_never_alias_keys() {
        // One hop everywhere: a target that is itself a key (in any table) means
        // a chain that a provider-scoped lookup would stop half way along, onto
        // a retired id.
        let tables = all_tables();
        for (name, table) in &tables {
            for (alias, target) in *table {
                for (other, other_table) in &tables {
                    for (key, _) in *other_table {
                        assert!(
                            !key.eq_ignore_ascii_case(target),
                            "{name}: {alias} -> {target}, but {target} is a key in {other}"
                        );
                    }
                }
            }
        }
    }

    #[test]
    fn byok_only_targets_are_models_catalog_rows() {
        let catalog = crate::ModelsCatalog::embedded().expect("embedded models-catalog.json");
        for target in BYOK_ONLY_TARGETS {
            assert!(
                catalog
                    .entry("assemblyAI", crate::Kind::Voice, target)
                    .is_some_and(|e| e.id == *target),
                "{target} is not a live assemblyAI row in models-catalog.json"
            );
        }
    }

    #[test]
    fn retired_alias_keys_are_not_live_catalog_rows() {
        // A key that is still a row would silently move users off a model the
        // picker still offers. OpenAI's three keys are the one deliberate
        // exception: their picker rows stay for a release (see OPENAI_ALIASES).
        let cloud = crate::cloud_stt::CloudSttCatalog::embedded().expect("cloud-stt-catalog");
        let models = crate::ModelsCatalog::embedded().expect("models-catalog");
        let models_provider = |entry: &str| match entry {
            "assemblyAI" => "assemblyAI",
            "elevenLabsScribeV2" => "elevenLabs",
            "deepgramNova3" => "deepgram",
            "soniox" => "soniox",
            "gemini" => "gemini",
            "openaiWhisper" => "openai",
            "grokStt" => "grok",
            "mistralVoxtral" => "mistral",
            "azureMaiTranscribe" => "microsoftAzureSpeech",
            other => panic!("no models-catalog provider for {other}"),
        };
        for (entry_id, table) in tables_by_catalog_entry() {
            if entry_id == "openaiWhisper" {
                continue;
            }
            let provider = models_provider(entry_id);
            for (alias, _) in table {
                assert!(
                    cloud.model(entry_id, alias).is_none(),
                    "{entry_id}: alias key {alias} is still a cloud-stt-catalog row"
                );
                assert!(
                    !models.all_entries().any(|e| e.provider == provider && e.id == *alias),
                    "{provider}: alias key {alias} is still a models-catalog row"
                );
            }
        }
    }
}
