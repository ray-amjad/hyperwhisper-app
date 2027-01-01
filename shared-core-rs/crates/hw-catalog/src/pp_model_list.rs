//! The BYOK post-processing (LLM) model picker rows of every head.
//!
//! Each head used to keep its own hand copy (macOS
//! `PostProcessingModels.availableModels`, Windows
//! `LanguageModelInfo.AvailableModels`, shared-dotnet
//! `PostProcessingModelCatalog`). They now read
//! `shared-conformance/pp-model-list.json` through this module: `rows` holds
//! each model once, and `order.<head>` lists the `provider:id` keys a head
//! shows, in its own order. The heads still differ where they always did
//! (macOS alone lists HyperWhisper Cloud, Linux has no local LLM rows, macOS
//! orders Gemini differently), so every head's picker stays as it was.
//!
//! Rust answers which rows a head shows and its provider default. Each head
//! keeps its own picker UI, localisation and store writes.

use std::sync::OnceLock;

use serde::Deserialize;

use crate::PpPlatform;

/// `shared-conformance/pp-model-list.json`: the picker rows.
pub const PP_MODEL_LIST: &str = include_str!("../../../../shared-conformance/pp-model-list.json");

/// One picker row as a head shows it.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct PpModelRow {
    /// The macOS `PostProcessingProvider` raw value (`openai`, `local_llm`, ...).
    pub provider: String,
    /// The model id sent to the provider API.
    pub id: String,
    pub display_name: String,
    /// The head's description text, or (when
    /// [`PpModelRow::description_is_localization_key`]) a macOS
    /// `Localizable.strings` key. Empty on Linux, which shows none.
    pub description: String,
    pub description_is_localization_key: bool,
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct FileRow {
    provider: String,
    id: String,
    display_name: String,
    #[serde(default)]
    description: Option<String>,
    #[serde(default)]
    macos_description: Option<String>,
    #[serde(default)]
    macos_description_key: Option<String>,
}

impl FileRow {
    fn key(&self) -> String {
        format!("{}:{}", self.provider, self.id)
    }

    fn for_platform(&self, platform: PpPlatform) -> PpModelRow {
        let (description, is_key) = match platform {
            PpPlatform::Macos => match (&self.macos_description_key, &self.macos_description) {
                (Some(key), _) => (key.clone(), true),
                (None, Some(text)) => (text.clone(), false),
                (None, None) => (self.description.clone().unwrap_or_default(), false),
            },
            PpPlatform::Windows => (self.description.clone().unwrap_or_default(), false),
            PpPlatform::Linux => (String::new(), false),
        };
        PpModelRow {
            provider: self.provider.clone(),
            id: self.id.clone(),
            display_name: self.display_name.clone(),
            description,
            description_is_localization_key: is_key,
        }
    }
}

#[derive(Debug, Deserialize)]
struct Order {
    macos: Vec<String>,
    windows: Vec<String>,
    linux: Vec<String>,
}

#[derive(Debug, Deserialize)]
struct ListFile {
    rows: Vec<FileRow>,
    order: Order,
}

struct Lists {
    macos: Vec<PpModelRow>,
    windows: Vec<PpModelRow>,
    linux: Vec<PpModelRow>,
    /// `(provider, id)` of each provider's first row in file order, per head.
    defaults: Vec<(PpPlatform, String, String)>,
}

fn build(file: &ListFile) -> Result<Lists, String> {
    let find = |key: &String| {
        file.rows
            .iter()
            .find(|row| row.key() == *key)
            .ok_or_else(|| format!("order names `{key}`, which no row has"))
    };
    let mut lists = Lists {
        macos: Vec::new(),
        windows: Vec::new(),
        linux: Vec::new(),
        defaults: Vec::new(),
    };
    for (platform, keys) in [
        (PpPlatform::Macos, &file.order.macos),
        (PpPlatform::Windows, &file.order.windows),
        (PpPlatform::Linux, &file.order.linux),
    ] {
        let mut rows = Vec::with_capacity(keys.len());
        for key in keys {
            rows.push(find(key)?.for_platform(platform));
        }
        for row in &file.rows {
            if keys.contains(&row.key())
                && !lists
                    .defaults
                    .iter()
                    .any(|(p, provider, _)| *p == platform && *provider == row.provider)
            {
                lists.defaults.push((platform, row.provider.clone(), row.id.clone()));
            }
        }
        match platform {
            PpPlatform::Macos => lists.macos = rows,
            PpPlatform::Windows => lists.windows = rows,
            PpPlatform::Linux => lists.linux = rows,
        }
    }
    Ok(lists)
}

fn lists() -> &'static Lists {
    static LISTS: OnceLock<Lists> = OnceLock::new();
    LISTS.get_or_init(|| {
        serde_json::from_str::<ListFile>(PP_MODEL_LIST)
            .map_err(|e| e.to_string())
            .and_then(|file| build(&file))
            .unwrap_or(Lists {
                macos: Vec::new(),
                windows: Vec::new(),
                linux: Vec::new(),
                defaults: Vec::new(),
            })
    })
}

/// Every picker row `platform` shows, in the order it shows them. Empty only
/// if the embedded JSON stopped parsing, which `tests::list_parses` turns into
/// a build failure.
pub fn pp_model_rows(platform: PpPlatform) -> &'static [PpModelRow] {
    let lists = lists();
    match platform {
        PpPlatform::Macos => &lists.macos,
        PpPlatform::Windows => &lists.windows,
        PpPlatform::Linux => &lists.linux,
    }
}

/// The rows of one provider (the macOS raw value, exact match) on `platform`.
pub fn pp_models_for_provider(platform: PpPlatform, provider: &str) -> Vec<PpModelRow> {
    pp_model_rows(platform)
        .iter()
        .filter(|row| row.provider == provider)
        .cloned()
        .collect()
}

/// The provider's default model on `platform`: its first row in the file's
/// `rows`, among the rows that head shows. `None` when the head shows no row
/// of that provider.
///
/// This is the shared answer; each head still picks its own default
/// (macOS `PostProcessingProvider.defaultModel`, Windows and Linux the first
/// picker row), and every head's suite asserts the two agree.
pub fn pp_default_model_id(platform: PpPlatform, provider: &str) -> Option<String> {
    lists()
        .defaults
        .iter()
        .find(|(p, prov, _)| *p == platform && prov == provider)
        .map(|(_, _, id)| id.clone())
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::collections::HashSet;

    fn file() -> ListFile {
        serde_json::from_str(PP_MODEL_LIST).expect("pp-model-list.json parses")
    }

    #[test]
    fn list_parses() {
        build(&file()).expect("every order key names a row");
        assert!(pp_model_rows(PpPlatform::Macos).len() >= 15);
        assert!(pp_model_rows(PpPlatform::Windows).len() >= 15);
        assert!(pp_model_rows(PpPlatform::Linux).len() >= 10);
    }

    #[test]
    fn keys_are_unique_and_every_row_is_shown() {
        let file = file();
        let keys: HashSet<String> = file.rows.iter().map(FileRow::key).collect();
        assert_eq!(keys.len(), file.rows.len(), "a row appears twice");
        let mut shown = HashSet::new();
        for order in [&file.order.macos, &file.order.windows, &file.order.linux] {
            let unique: HashSet<&String> = order.iter().collect();
            assert_eq!(unique.len(), order.len(), "a head lists a row twice");
            shown.extend(order.iter().cloned());
        }
        assert_eq!(shown, keys, "a row no head shows");
    }

    #[test]
    fn no_live_row_is_a_retired_id() {
        for platform in [PpPlatform::Macos, PpPlatform::Windows, PpPlatform::Linux] {
            for row in pp_model_rows(platform) {
                assert_eq!(
                    crate::pp_migrate_model_id(platform, Some(&row.provider), &row.id),
                    row.id,
                    "{} is retired but still a picker row",
                    row.id
                );
            }
        }
    }

    #[test]
    fn head_differences_are_kept() {
        let has = |p, provider: &str| pp_model_rows(p).iter().any(|r| r.provider == provider);
        assert!(has(PpPlatform::Macos, "hyperwhisper"));
        assert!(!has(PpPlatform::Windows, "hyperwhisper"));
        assert!(has(PpPlatform::Windows, "local_llm"));
        assert!(!has(PpPlatform::Linux, "local_llm"));
        assert!(pp_model_rows(PpPlatform::Linux).iter().all(|r| r.description.is_empty()));
        // Since the 2026-12 lineup review every head lists the two live Gemini
        // rows in the same order (macOS used to lead with gemini-2.5-flash-lite).
        for platform in [PpPlatform::Macos, PpPlatform::Windows, PpPlatform::Linux] {
            let gemini: Vec<String> = pp_models_for_provider(platform, "gemini")
                .into_iter()
                .map(|r| r.id)
                .collect();
            assert_eq!(gemini, ["gemini-3.8-flash", "gemini-3.5-flash-lite"], "{platform:?}");
        }
    }

    /// Every redirect lands on a LIVE picker row of the same provider on every
    /// head that carries the redirect, so no saved Mode resolves to a removed id.
    #[test]
    fn every_redirect_target_is_a_live_row() {
        for platform in [PpPlatform::Macos, PpPlatform::Windows, PpPlatform::Linux] {
            for redirect in crate::pp_model_redirects() {
                if !redirect.applies_to(platform) {
                    continue;
                }
                // Linux carries no local LLM rows, so a local redirect has no
                // live target there; it never fires because Linux has no such Mode.
                if platform == PpPlatform::Linux && redirect.provider == "local_llm" {
                    continue;
                }
                assert!(
                    pp_model_rows(platform)
                        .iter()
                        .any(|r| r.provider == redirect.provider && r.id == redirect.to),
                    "{platform:?}: {} -> {} ({}) is not a live picker row",
                    redirect.from,
                    redirect.to,
                    redirect.provider
                );
            }
        }
    }

    /// The 2026-12 lineup review (agreed 2026-12-17): each removed text model
    /// redirects to its named successor, exact id, on every head.
    #[test]
    fn lineup_2026_12_removed_ids_redirect_to_their_successors() {
        let cases = [
            ("anthropic", "claude-sonnet-5", "claude-sonnet-5-5"),
            ("anthropic", "claude-sonnet-4-6", "claude-sonnet-5-5"),
            ("anthropic", "claude-sonnet-4-6-latest", "claude-sonnet-5-5"),
            ("grok", "grok-4.5", "grok-4.7"),
            ("grok", "grok-4.6", "grok-4.7"),
            ("gemini", "gemini-3.6-flash", "gemini-3.8-flash"),
            ("gemini", "gemini-2.5-flash-lite", "gemini-3.5-flash-lite"),
            ("gemini", "gemini-3.1-pro-preview", "gemini-3.8-flash"),
            ("gemini", "gemini-3-pro-preview", "gemini-3.8-flash"),
            ("groq", "qwen/qwen3.8-27b", "openai/gpt-oss-120b"),
            ("groq", "qwen/qwen3.6-27b", "openai/gpt-oss-120b"),
            ("cerebras", "qwen-3.8-27b", "gpt-oss-120b"),
            ("cerebras", "llama3.1-8b", "gpt-oss-120b"),
            ("mistral", "mistral-medium-3-5", "mistral-small-latest"),
            ("mistral", "mistral-medium-3.5", "mistral-small-latest"),
            ("mistral", "open-mistral-nemo", "mistral-small-latest"),
            ("openai", "gpt-5.6-luna", "gpt-6-luna"),
            ("openai", "gpt-5", "gpt-6-luna"),
            ("openai", "gpt-5-mini", "gpt-6-luna"),
            ("openai", "gpt-5-nano", "gpt-6-luna"),
            ("openai", "gpt-4.1-nano", "gpt-6-luna"),
            ("openai", "gpt-5.2", "gpt-6.1-terra"),
            ("openai", "gpt-5.4", "gpt-6.1-terra"),
            ("openai", "gpt-5.4-mini", "gpt-6.1-terra"),
        ];
        for platform in [PpPlatform::Macos, PpPlatform::Windows, PpPlatform::Linux] {
            for (provider, from, to) in cases {
                assert_eq!(crate::pp_migrate_model_id(platform, Some(provider), from), to);
                assert_eq!(crate::pp_migrate_model_id(platform, None, from), to);
            }
            // Prefix trap: the live neighbours of removed ids are untouched.
            for (provider, live) in [
                ("gemini", "gemini-3.5-flash-lite"),
                ("gemini", "gemini-3.8-flash"),
                ("anthropic", "claude-sonnet-5-5"),
                ("grok", "grok-4.3"),
                ("grok", "grok-4.7"),
                ("openai", "gpt-6-luna"),
                ("openai", "gpt-6.1-terra"),
            ] {
                assert_eq!(crate::pp_migrate_model_id(platform, Some(provider), live), live);
            }
        }
    }

    /// The list is both source and expectation for the head suites, so pin
    /// each head's size and provider set here: dropping a provider or a row
    /// from one head's `order` must be a deliberate edit of this test too.
    #[test]
    fn head_sizes_and_providers_are_pinned() {
        let providers = |p| {
            let mut v: Vec<String> = pp_model_rows(p).iter().map(|r| r.provider.clone()).collect();
            v.dedup();
            v
        };
        assert_eq!(pp_model_rows(PpPlatform::Macos).len(), 18);
        assert_eq!(pp_model_rows(PpPlatform::Windows).len(), 17);
        assert_eq!(pp_model_rows(PpPlatform::Linux).len(), 12);
        assert_eq!(
            providers(PpPlatform::Macos),
            ["hyperwhisper", "openai", "anthropic", "gemini", "groq", "grok", "cerebras", "mistral", "local_llm"]
        );
        assert_eq!(
            providers(PpPlatform::Windows),
            ["openai", "anthropic", "groq", "grok", "gemini", "mistral", "cerebras", "local_llm"]
        );
        assert_eq!(
            providers(PpPlatform::Linux),
            ["openai", "anthropic", "groq", "grok", "gemini", "cerebras", "mistral"]
        );
    }

    #[test]
    fn defaults_are_the_first_file_row() {
        for (provider, id) in [
            ("openai", "gpt-6-luna"),
            ("anthropic", "claude-haiku-5-5"),
            ("gemini", "gemini-3.8-flash"),
            ("groq", "openai/gpt-oss-120b"),
            ("grok", "grok-4.3"),
            ("cerebras", "gpt-oss-120b"),
            ("mistral", "mistral-small-latest"),
        ] {
            for platform in [PpPlatform::Macos, PpPlatform::Windows, PpPlatform::Linux] {
                assert_eq!(pp_default_model_id(platform, provider).as_deref(), Some(id));
            }
        }
        assert_eq!(
            pp_default_model_id(PpPlatform::Macos, "hyperwhisper").as_deref(),
            Some("hyperwhisper-cloud")
        );
        assert_eq!(pp_default_model_id(PpPlatform::Linux, "local_llm"), None);
        assert_eq!(pp_default_model_id(PpPlatform::Macos, "nope"), None);
    }
}
