//! The local model registry: where every on-device model is downloaded from.
//!
//! `shared-models/local-models.json` holds, per model, the Hugging Face repo and
//! revision, the files with their exact sizes where a platform pins them, and the
//! SHA-256 where a platform verifies one. Before it, the same values were written
//! three times: macOS (`WhisperModelManager`, `LocalModelManager`,
//! `Qwen3AsrModelManager`), the Windows head (`Models/*ModelInfo.cs`) and
//! shared-dotnet (`PortableModelCatalog`).
//!
//! Where the platforms download different things today (the GGUF models: macOS
//! pins a commit and checks a hash, Windows and Linux fetch `main`), the
//! difference is kept as a per-platform override rather than resolved, so no
//! user downloads anything new. [`local_model`] and [`local_models`] apply it.
//!
//! Sans-I/O: the hosts download, hash and store. This module only answers what
//! the expected values are. Names, size labels and descriptions stay in each
//! head's registry (see `shared-models/CLAUDE.md`).

use std::collections::BTreeMap;
use std::sync::OnceLock;

use serde::Deserialize;

/// The registry JSON, embedded at build time.
pub const LOCAL_MODELS: &str = include_str!("../../../../shared-models/local-models.json");

const HUGGING_FACE: &str = "https://huggingface.co";

/// The platform a head downloads for.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum LocalPlatform {
    Macos,
    Windows,
    Linux,
}

/// The runtime that loads a model, which also decides how a head fetches it.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "camelCase")]
pub enum LocalEngine {
    /// whisper.cpp, one GGML `.bin`.
    WhisperCpp,
    /// sherpa-onnx offline transducer (Parakeet TDT): four flat files.
    SherpaTransducer,
    /// sherpa-onnx Qwen3-ASR: a repo tree with a tokenizer directory.
    SherpaQwen3,
    /// sherpa-onnx online transducer (Nemotron streaming): four flat files.
    SherpaNemotron,
    /// FluidAudio's CoreML exports (macOS). FluidAudio fetches the files.
    FluidAudio,
    /// llama.cpp GGUF for local post-processing.
    LlamaGguf,
    /// sherpa-onnx offline Cohere Transcribe (`cohere_transcribe`): an encoder
    /// and a decoder, each with an external `.onnx.data` weights file, plus
    /// `tokens.txt`. Last so the FFI ordinals of the older engines never move.
    SherpaCohere,
}

/// How the files of a model are laid out for download.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "camelCase")]
pub enum LocalLayout {
    /// One file.
    SingleFile,
    /// A fixed list of files, all in [`LocalModel::files`].
    FixedFiles,
    /// The head lists the repo at the revision; [`LocalModel::files`] is empty.
    HuggingFaceTree,
}

/// One file a head downloads.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct LocalModelFile {
    /// Path inside the repo, and the name the file is stored under.
    pub path: String,
    /// `https://huggingface.co/{repo}/resolve/{revision}/{path}`.
    pub url: String,
    /// The exact size the install check demands, when the platform pins one.
    pub exact_bytes: Option<u64>,
    /// Lower-case hex SHA-256, when the platform verifies one.
    pub sha256: Option<String>,
}

/// A model as one platform downloads it, overrides applied.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct LocalModel {
    pub id: String,
    pub engine: LocalEngine,
    pub layout: LocalLayout,
    pub repo: String,
    pub revision: String,
    /// The download size for progress and disk-space checks.
    pub total_bytes: u64,
    /// True when `total_bytes` is the exact sum of the pinned file sizes.
    pub total_bytes_exact: bool,
    pub files: Vec<LocalModelFile>,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct RegistryFile {
    #[serde(rename = "$schema")]
    _schema: Option<String>,
    version: u32,
    models: Vec<RawModel>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct RawModel {
    id: String,
    #[serde(default)]
    aliases: Vec<String>,
    engine: LocalEngine,
    layout: LocalLayout,
    platforms: Vec<LocalPlatform>,
    repo: String,
    revision: String,
    total_bytes: u64,
    total_bytes_exact: bool,
    files: Vec<RawFile>,
    #[serde(default)]
    platform_overrides: RawOverrides,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct RawFile {
    path: String,
    bytes: Option<u64>,
}

#[derive(Deserialize, Default)]
#[serde(deny_unknown_fields)]
struct RawOverrides {
    macos: Option<RawOverride>,
    windows: Option<RawOverride>,
    linux: Option<RawOverride>,
}

#[derive(Deserialize, Default)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct RawOverride {
    engine: Option<LocalEngine>,
    /// Only `huggingFaceTree` is meaningful here: a platform that lists a
    /// different repo's tree (macOS FluidAudio) instead of the base file list.
    /// The base `files` are then dropped for that platform, as a tree row has none.
    layout: Option<LocalLayout>,
    repo: Option<String>,
    revision: Option<String>,
    total_bytes: Option<u64>,
    #[serde(default)]
    sha256: BTreeMap<String, String>,
}

impl RawModel {
    fn resolve(&self, platform: LocalPlatform) -> LocalModel {
        let empty = RawOverride::default();
        let o = match platform {
            LocalPlatform::Macos => self.platform_overrides.macos.as_ref(),
            LocalPlatform::Windows => self.platform_overrides.windows.as_ref(),
            LocalPlatform::Linux => self.platform_overrides.linux.as_ref(),
        }
        .unwrap_or(&empty);
        let repo = o.repo.clone().unwrap_or_else(|| self.repo.clone());
        let revision = o.revision.clone().unwrap_or_else(|| self.revision.clone());
        let layout = o.layout.unwrap_or(self.layout);
        // A tree layout lists the repo at the revision and has no file list, so
        // an override to it drops the base files (they belong to the base repo).
        let files = if layout == LocalLayout::HuggingFaceTree {
            Vec::new()
        } else {
            self.files
                .iter()
                .map(|f| LocalModelFile {
                    url: download_url(&repo, &revision, &f.path),
                    path: f.path.clone(),
                    exact_bytes: f.bytes,
                    sha256: o.sha256.get(&f.path).cloned(),
                })
                .collect()
        };
        LocalModel {
            id: self.id.clone(),
            engine: o.engine.unwrap_or(self.engine),
            layout,
            total_bytes: o.total_bytes.unwrap_or(self.total_bytes),
            total_bytes_exact: o.total_bytes.is_none() && o.layout.is_none() && self.total_bytes_exact,
            repo,
            revision,
            files,
        }
    }
}

/// `https://huggingface.co/{repo}/resolve/{revision}/{path}`. Every registry
/// value is plain ASCII with no character that needs escaping (a test holds it).
pub fn download_url(repo: &str, revision: &str, path: &str) -> String {
    format!("{HUGGING_FACE}/{repo}/resolve/{revision}/{path}")
}

fn registry() -> &'static [RawModel] {
    static REGISTRY: OnceLock<Vec<RawModel>> = OnceLock::new();
    REGISTRY.get_or_init(|| {
        // A registry that fails to parse, or has a version this code does not
        // know, lists nothing rather than aborting the app; `the_registry_parses`
        // fails the build first.
        serde_json::from_str::<RegistryFile>(LOCAL_MODELS)
            .ok()
            .filter(|f| f.version == 1)
            .map(|f| f.models)
            .unwrap_or_default()
    })
}

/// Every model `platform` can download, in registry order, overrides applied.
pub fn local_models(platform: LocalPlatform) -> Vec<LocalModel> {
    registry()
        .iter()
        .filter(|m| m.platforms.contains(&platform))
        .map(|m| m.resolve(platform))
        .collect()
}

/// The model `id` (or one of its aliases) as `platform` downloads it. `None`
/// when no such model is offered on that platform. Ids are case-sensitive.
pub fn local_model(platform: LocalPlatform, id: &str) -> Option<LocalModel> {
    registry()
        .iter()
        .filter(|m| m.platforms.contains(&platform))
        .find(|m| m.id == id || m.aliases.iter().any(|a| a == id))
        .map(|m| m.resolve(platform))
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::collections::HashSet;

    const ALL: [LocalPlatform; 3] = [
        LocalPlatform::Macos,
        LocalPlatform::Windows,
        LocalPlatform::Linux,
    ];

    #[test]
    fn the_registry_parses() {
        let file: RegistryFile = serde_json::from_str(LOCAL_MODELS).expect("local-models.json");
        assert_eq!(file.version, 1);
        assert!(file.models.len() >= 20);
        assert_eq!(registry().len(), file.models.len());
    }

    #[test]
    fn ids_and_aliases_are_unique() {
        let mut seen = HashSet::new();
        for m in registry() {
            assert!(seen.insert(m.id.as_str()), "duplicate id {}", m.id);
            for a in &m.aliases {
                assert!(seen.insert(a.as_str()), "duplicate alias {a}");
            }
        }
    }

    #[test]
    fn every_resolved_model_is_well_formed() {
        for platform in ALL {
            for m in local_models(platform) {
                match m.layout {
                    LocalLayout::SingleFile => assert_eq!(m.files.len(), 1, "{}", m.id),
                    LocalLayout::FixedFiles => assert!(m.files.len() > 1, "{}", m.id),
                    LocalLayout::HuggingFaceTree => assert!(m.files.is_empty(), "{}", m.id),
                }
                if m.total_bytes_exact {
                    let sum: u64 = m.files.iter().map(|f| f.exact_bytes.unwrap_or(0)).sum();
                    assert_eq!(sum, m.total_bytes, "{} total", m.id);
                    assert!(m.files.iter().all(|f| f.exact_bytes.is_some()), "{}", m.id);
                }
                for f in &m.files {
                    if let Some(sha) = &f.sha256 {
                        assert!(
                            sha.len() == 64 && sha.bytes().all(|b| b.is_ascii_hexdigit() && !b.is_ascii_uppercase()),
                            "{} {}",
                            m.id,
                            f.path
                        );
                    }
                    // The URL is built without escaping, so nothing may need it.
                    for part in [&m.repo, &m.revision, &f.path] {
                        assert!(
                            part.bytes().all(|b| b.is_ascii_alphanumeric() || b"-_./".contains(&b)),
                            "{part} needs escaping"
                        );
                    }
                }
            }
        }
    }

    #[test]
    fn every_sha256_override_names_a_file() {
        for m in registry() {
            let paths: HashSet<_> = m.files.iter().map(|f| f.path.as_str()).collect();
            for o in [
                &m.platform_overrides.macos,
                &m.platform_overrides.windows,
                &m.platform_overrides.linux,
            ]
            .into_iter()
            .flatten()
            {
                for path in o.sha256.keys() {
                    assert!(paths.contains(path.as_str()), "{}: {path}", m.id);
                }
            }
        }
    }

    #[test]
    fn lookup_applies_overrides_and_aliases() {
        let mac = local_model(LocalPlatform::Macos, "large-v3_turbo").expect("alias");
        assert_eq!(mac.id, "large-v3-turbo");
        assert!(mac.files[0].sha256.is_some());
        let win = local_model(LocalPlatform::Windows, "large-v3-turbo").expect("id");
        assert_eq!(win.files[0].sha256, None);
        assert_eq!(win.files[0].url, mac.files[0].url);
        assert!(local_model(LocalPlatform::Macos, "parakeet-v2").is_none());
        assert!(local_model(LocalPlatform::Linux, "nope").is_none());
    }

    /// Cohere Transcribe 2.0 runs through the sherpa-onnx daemon on Windows and
    /// Linux. Lookups are exact, so the Nano id can never answer for the 2B id
    /// or the other way round, whichever of them the registry holds.
    #[test]
    fn cohere_transcribe_is_sherpa_on_windows_and_linux() {
        for platform in [LocalPlatform::Windows, LocalPlatform::Linux] {
            let nano = local_model(platform, "cohere-transcribe-2.0-nano").expect("nano");
            assert_eq!(nano.engine, LocalEngine::SherpaCohere);
            assert_eq!(nano.layout, LocalLayout::FixedFiles);
            assert!(nano.total_bytes_exact);
            assert_eq!(nano.revision.len(), 40, "pinned to a commit");
            let paths: Vec<_> = nano.files.iter().map(|f| f.path.as_str()).collect();
            assert_eq!(
                paths,
                ["encoder.onnx", "encoder.onnx.data", "decoder.onnx", "decoder.onnx.data", "tokens.txt"]
            );
            assert!(local_model(platform, "cohere-transcribe-2.0-nan").is_none());
            assert!(local_model(platform, "cohere-transcribe-2.0-nano ").is_none());
            if let Some(big) = local_model(platform, "cohere-transcribe-2.0") {
                assert_eq!(big.id, "cohere-transcribe-2.0");
                assert_eq!(big.engine, LocalEngine::SherpaCohere);
                assert_ne!(big.repo, nano.repo);
            }
        }
    }

    /// On macOS both Cohere models run through FluidAudio's CoreML exports. The
    /// macOS override carries everything macOS needs (engine, tree layout, repo,
    /// revision, size), so a Windows/Linux 2B row only adds platforms and its
    /// sherpa repo and files to the base, and macOS does not change.
    #[test]
    fn cohere_transcribe_is_fluid_audio_on_macos() {
        for (id, repo) in [
            ("cohere-transcribe-2.0-nano", "FluidInference/cohere-transcribe-2.0-nano-coreml"),
            ("cohere-transcribe-2.0", "FluidInference/cohere-transcribe-2.0-coreml"),
        ] {
            let mac = local_model(LocalPlatform::Macos, id).expect(id);
            assert_eq!(mac.id, id);
            assert_eq!(mac.engine, LocalEngine::FluidAudio, "{id}");
            assert_eq!(mac.layout, LocalLayout::HuggingFaceTree, "{id}");
            assert_eq!(mac.repo, repo);
            assert_eq!(mac.revision, "main", "FluidAudio fetches the repo's main");
            assert!(mac.files.is_empty(), "{id}: the sherpa files are not a macOS download");
            assert!(!mac.total_bytes_exact, "{id}");
        }
        assert!(local_model(LocalPlatform::Macos, "cohere-transcribe-2.0-nan").is_none());
        let nano = local_model(LocalPlatform::Macos, "cohere-transcribe-2.0-nano").unwrap();
        let big = local_model(LocalPlatform::Macos, "cohere-transcribe-2.0").unwrap();
        assert!(big.total_bytes > nano.total_bytes);
    }

    /// An override to the tree layout drops the base files for that platform
    /// only; the other platforms keep them.
    #[test]
    fn a_tree_layout_override_drops_the_base_files() {
        let nano: &RawModel = registry()
            .iter()
            .find(|m| m.id == "cohere-transcribe-2.0-nano")
            .expect("nano");
        assert_eq!(nano.layout, LocalLayout::FixedFiles);
        assert!(!nano.files.is_empty());
        let mac = nano.resolve(LocalPlatform::Macos);
        assert_eq!(mac.layout, LocalLayout::HuggingFaceTree);
        assert!(mac.files.is_empty());
        let win = nano.resolve(LocalPlatform::Windows);
        assert_eq!(win.layout, LocalLayout::FixedFiles);
        assert_eq!(win.files.len(), nano.files.len());
    }
}
