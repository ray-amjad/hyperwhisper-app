//! Retired BYOK post-processing model ids, and the cloud-STT model ids that
//! only the live WebSocket route can serve.
//!
//! Both tables used to be hand copies on every head (macOS
//! `PostProcessingModels.deprecatedModelMappings`, Windows
//! `LanguageModelInfo.MigrateModelId`, shared-dotnet
//! `PostProcessingModelCatalog.Migrate`; the live-only literals in macOS
//! `CloudSTTCatalog`, Windows `CloudSttCatalog` and `SharedCoreBridge`). They
//! are now read from the shared JSON files that already pinned them, so there
//! is one table and every head asks this module.
//!
//! Each head still owns what it does with the answer: macOS only applies a
//! redirect whose target is one of its live picker rows, and every head falls
//! back to its own provider default.

use std::sync::OnceLock;

use serde::Deserialize;

/// `shared-conformance/pp-model-redirect-vectors.json`: the redirect table.
pub const PP_MODEL_REDIRECTS: &str =
    include_str!("../../../../shared-conformance/pp-model-redirect-vectors.json");

/// `shared-conformance/live-only-models.json`: the live-only id set.
pub const LIVE_ONLY_MODELS: &str =
    include_str!("../../../../shared-conformance/live-only-models.json");

/// The head asking. A redirect row can be limited to some heads (local
/// `.gguf` models exist on macOS and Windows only, and macOS rewrites one
/// uppercase id at launch instead of redirecting it).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum PpPlatform {
    Macos,
    Windows,
    Linux,
}

impl PpPlatform {
    fn key(self) -> &'static str {
        match self {
            PpPlatform::Macos => "macos",
            PpPlatform::Windows => "windows",
            PpPlatform::Linux => "linux",
        }
    }
}

/// One retired id and the live model it now runs.
#[derive(Debug, Clone, PartialEq, Eq, Deserialize)]
pub struct PpModelRedirect {
    /// The macOS `PostProcessingProvider` raw value (`openai`, `local_llm`, ...).
    pub provider: String,
    pub from: String,
    pub to: String,
    /// The heads that carry the row. Absent in the JSON means every head.
    #[serde(default = "all_platforms")]
    pub platforms: Vec<String>,
}

impl PpModelRedirect {
    /// Whether `platform` carries this row.
    pub fn applies_to(&self, platform: PpPlatform) -> bool {
        self.platforms.iter().any(|p| p == platform.key())
    }
}

fn all_platforms() -> Vec<String> {
    ["macos", "windows", "linux"]
        .iter()
        .map(|p| (*p).to_string())
        .collect()
}

#[derive(Deserialize)]
struct RedirectFile {
    vectors: Vec<PpModelRedirect>,
}

#[derive(Deserialize)]
struct LiveOnlyFile {
    #[serde(rename = "liveOnlyModelIds")]
    live_only_model_ids: Vec<String>,
}

/// Every redirect row, in file order. Empty only if the embedded JSON stopped
/// parsing, which `tests::tables_parse` turns into a build failure.
pub fn pp_model_redirects() -> &'static [PpModelRedirect] {
    static TABLE: OnceLock<Vec<PpModelRedirect>> = OnceLock::new();
    TABLE.get_or_init(|| {
        serde_json::from_str::<RedirectFile>(PP_MODEL_REDIRECTS)
            .map(|file| file.vectors)
            .unwrap_or_default()
    })
}

/// The live model a retired post-processing model id now runs, or `model_id`
/// unchanged when it is not retired.
///
/// One hop: every `to` is a live model, never another retired id. The match is
/// exact (no trimming, case-sensitive), as every head's table was. `provider`
/// (the macOS raw value) narrows the lookup to that provider's rows; `None`
/// matches any provider, which is how Windows and shared-dotnet looked ids up.
/// A `from` id is unique across the whole file, so both lookups agree.
pub fn pp_migrate_model_id(platform: PpPlatform, provider: Option<&str>, model_id: &str) -> String {
    pp_model_redirects()
        .iter()
        .find(|row| {
            row.from == model_id
                && row.applies_to(platform)
                && provider.is_none_or(|p| row.provider == p)
        })
        .map_or_else(|| model_id.to_string(), |row| row.to.clone())
}

/// Cloud-STT model ids HyperWhisper Cloud serves ONLY over its live WebSocket
/// route; a pre-recorded request carrying one is an HTTP 400 upstream. NOT the
/// per-model `streaming` flag (see the JSON's `whyNotTheStreamingFlag`).
/// Lower-case, in file order.
pub fn live_only_model_ids() -> &'static [String] {
    static IDS: OnceLock<Vec<String>> = OnceLock::new();
    IDS.get_or_init(|| {
        serde_json::from_str::<LiveOnlyFile>(LIVE_ONLY_MODELS)
            .map(|file| {
                file.live_only_model_ids
                    .into_iter()
                    .map(|id| id.trim().to_lowercase())
                    .collect()
            })
            .unwrap_or_default()
    })
}

/// Whether `model_id` is live-only: trimmed and case-insensitive, like every
/// other catalog model lookup. `None` or blank is false, because "no model
/// chosen" resolves to the tier default, which is never live-only.
pub fn is_live_only_model(model_id: Option<&str>) -> bool {
    let Some(id) = model_id.map(str::trim).filter(|id| !id.is_empty()) else {
        return false;
    };
    let id = id.to_lowercase();
    live_only_model_ids().iter().any(|live| *live == id)
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::collections::HashSet;

    #[test]
    fn tables_parse() {
        assert!(pp_model_redirects().len() >= 40, "redirect table did not parse");
        assert!(!live_only_model_ids().is_empty(), "live-only table did not parse");
    }

    #[test]
    fn from_ids_are_unique_and_never_chain() {
        let rows = pp_model_redirects();
        let froms: HashSet<&str> = rows.iter().map(|r| r.from.as_str()).collect();
        assert_eq!(froms.len(), rows.len(), "a retired id appears twice");
        for row in rows {
            assert!(
                !froms.contains(row.to.as_str()),
                "{} -> {} points at another retired id",
                row.from,
                row.to
            );
            assert!(!row.platforms.is_empty(), "{} names no platform", row.from);
            for p in &row.platforms {
                assert!(
                    ["macos", "windows", "linux"].contains(&p.as_str()),
                    "{}: unknown platform {p}",
                    row.from
                );
            }
        }
    }

    #[test]
    fn platform_filter_and_provider_filter() {
        // Windows-only row.
        let upper = "gemma-4-12B-it-Q4_K_M.gguf";
        assert_eq!(
            pp_migrate_model_id(PpPlatform::Windows, None, upper),
            "gemma-4-12b-it-Q4_K_M.gguf"
        );
        assert_eq!(pp_migrate_model_id(PpPlatform::Macos, Some("local_llm"), upper), upper);
        assert_eq!(pp_migrate_model_id(PpPlatform::Linux, None, upper), upper);
        // A row for every head, asked under the wrong provider.
        assert_eq!(pp_migrate_model_id(PpPlatform::Macos, Some("groq"), "gpt-5"), "gpt-5");
        assert_eq!(
            pp_migrate_model_id(PpPlatform::Macos, Some("openai"), "gpt-5"),
            "gpt-5.6-luna"
        );
        // Exact match only.
        assert_eq!(pp_migrate_model_id(PpPlatform::Linux, None, " gpt-5"), " gpt-5");
        assert_eq!(pp_migrate_model_id(PpPlatform::Linux, None, "GPT-5"), "GPT-5");
    }

    #[test]
    fn live_only_is_trimmed_and_case_insensitive() {
        assert!(is_live_only_model(Some("  GEMINI-3.5-TRANSCRIBE-LIVE  ")));
        for id in [None, Some(""), Some("   "), Some("gemini-3.5-transcribe")] {
            assert!(!is_live_only_model(id), "{id:?}");
        }
    }
}
