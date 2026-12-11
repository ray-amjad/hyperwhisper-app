//! UniFFI surface for the local model registry (`hw_catalog::local_models`,
//! `shared-models/local-models.json`).
//!
//! Follows the `ffi_stats` / `ffi_vocabulary_transfer` shape: the leaf crate's
//! types are mirrored here as owned `uniffi::Record`s / `uniffi::Enum`s with
//! `From` impls, so `hw-catalog` stays plain Rust.
//!
//! Rust answers what a model's files, URLs, exact sizes and hashes are; each
//! head still downloads, hashes and stores them itself.
//!
//! # The `Hw` prefix is not cosmetic
//!
//! `LocalModel` is the macOS struct for a GGUF row, and the heads have their own
//! `*ModelInfo` types. The FFI functions are `local_model_download*` for the same
//! reason: a free Swift function named `localModel` would be shadowed by members.

use hw_catalog::{LocalEngine, LocalLayout, LocalModel, LocalModelFile, LocalPlatform};

/// The platform a head downloads for.
#[derive(uniffi::Enum, Clone, Copy, Debug, PartialEq, Eq)]
pub enum HwLocalPlatform {
    Macos,
    Windows,
    Linux,
}

impl From<HwLocalPlatform> for LocalPlatform {
    fn from(p: HwLocalPlatform) -> Self {
        match p {
            HwLocalPlatform::Macos => LocalPlatform::Macos,
            HwLocalPlatform::Windows => LocalPlatform::Windows,
            HwLocalPlatform::Linux => LocalPlatform::Linux,
        }
    }
}

/// The runtime that loads a model.
#[derive(uniffi::Enum, Clone, Copy, Debug, PartialEq, Eq)]
pub enum HwLocalEngine {
    WhisperCpp,
    SherpaTransducer,
    SherpaQwen3,
    SherpaNemotron,
    FluidAudio,
    LlamaGguf,
    /// Appended, never inserted: a UniFFI enum crosses the FFI by ordinal.
    SherpaCohere,
}

impl From<LocalEngine> for HwLocalEngine {
    fn from(e: LocalEngine) -> Self {
        match e {
            LocalEngine::WhisperCpp => HwLocalEngine::WhisperCpp,
            LocalEngine::SherpaTransducer => HwLocalEngine::SherpaTransducer,
            LocalEngine::SherpaQwen3 => HwLocalEngine::SherpaQwen3,
            LocalEngine::SherpaNemotron => HwLocalEngine::SherpaNemotron,
            LocalEngine::FluidAudio => HwLocalEngine::FluidAudio,
            LocalEngine::LlamaGguf => HwLocalEngine::LlamaGguf,
            LocalEngine::SherpaCohere => HwLocalEngine::SherpaCohere,
        }
    }
}

/// How a model's files are laid out for download.
#[derive(uniffi::Enum, Clone, Copy, Debug, PartialEq, Eq)]
pub enum HwLocalLayout {
    SingleFile,
    FixedFiles,
    /// The head lists the repo at the revision; `files` is empty.
    HuggingFaceTree,
}

impl From<LocalLayout> for HwLocalLayout {
    fn from(l: LocalLayout) -> Self {
        match l {
            LocalLayout::SingleFile => HwLocalLayout::SingleFile,
            LocalLayout::FixedFiles => HwLocalLayout::FixedFiles,
            LocalLayout::HuggingFaceTree => HwLocalLayout::HuggingFaceTree,
        }
    }
}

/// One file a head downloads.
#[derive(uniffi::Record, Clone, Debug, PartialEq, Eq)]
pub struct HwLocalModelFile {
    /// Path inside the repo, and the name the file is stored under.
    pub path: String,
    pub url: String,
    /// The exact size the install check demands, when the platform pins one.
    pub exact_bytes: Option<u64>,
    /// Lower-case hex SHA-256, when the platform verifies one.
    pub sha256: Option<String>,
}

impl From<LocalModelFile> for HwLocalModelFile {
    fn from(f: LocalModelFile) -> Self {
        HwLocalModelFile {
            path: f.path,
            url: f.url,
            exact_bytes: f.exact_bytes,
            sha256: f.sha256,
        }
    }
}

/// A model as one platform downloads it.
#[derive(uniffi::Record, Clone, Debug, PartialEq, Eq)]
pub struct HwLocalModelDownload {
    pub id: String,
    pub engine: HwLocalEngine,
    pub layout: HwLocalLayout,
    pub repo: String,
    pub revision: String,
    /// The download size for progress and disk-space checks.
    pub total_bytes: u64,
    /// True when `total_bytes` is the exact sum of the pinned file sizes.
    pub total_bytes_exact: bool,
    pub files: Vec<HwLocalModelFile>,
}

impl From<LocalModel> for HwLocalModelDownload {
    fn from(m: LocalModel) -> Self {
        HwLocalModelDownload {
            id: m.id,
            engine: m.engine.into(),
            layout: m.layout.into(),
            repo: m.repo,
            revision: m.revision,
            total_bytes: m.total_bytes,
            total_bytes_exact: m.total_bytes_exact,
            files: m.files.into_iter().map(Into::into).collect(),
        }
    }
}

/// Every model `platform` can download, in registry order.
#[uniffi::export]
pub fn local_model_downloads(platform: HwLocalPlatform) -> Vec<HwLocalModelDownload> {
    hw_catalog::local_models(platform.into())
        .into_iter()
        .map(Into::into)
        .collect()
}

/// The model `id` (or an alias of it) as `platform` downloads it; `None` when
/// that platform does not offer it. Ids are case-sensitive.
#[uniffi::export]
pub fn local_model_download(platform: HwLocalPlatform, id: String) -> Option<HwLocalModelDownload> {
    hw_catalog::local_model(platform.into(), &id).map(Into::into)
}
