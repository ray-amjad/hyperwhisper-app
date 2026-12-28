//! UniFFI surface for the retired post-processing model redirects and the
//! live-only cloud-STT model ids (`hw_catalog::model_redirect`).
//!
//! Rust decides which id a saved Mode now runs and which cloud-STT ids a
//! pre-recorded request must never carry. Each head keeps its own picker rows,
//! its own provider fallback and its own store writes.

use hw_catalog::{self as catalog, PpPlatform};

/// The head asking for a redirect. A row of
/// `shared-conformance/pp-model-redirect-vectors.json` can be limited to some
/// heads by its `platforms` field.
#[derive(uniffi::Enum, Clone, Copy, Debug, PartialEq, Eq)]
pub enum HwPpPlatform {
    Macos,
    Windows,
    Linux,
}

impl From<HwPpPlatform> for PpPlatform {
    fn from(platform: HwPpPlatform) -> Self {
        match platform {
            HwPpPlatform::Macos => PpPlatform::Macos,
            HwPpPlatform::Windows => PpPlatform::Windows,
            HwPpPlatform::Linux => PpPlatform::Linux,
        }
    }
}

/// The live model a retired post-processing model id now runs on `platform`,
/// or `model_id` unchanged. Exact match; one hop. `provider` is the macOS
/// `PostProcessingProvider` raw value; `None` matches any provider.
#[uniffi::export]
pub fn pp_migrate_model_id(
    platform: HwPpPlatform,
    provider: Option<String>,
    model_id: String,
) -> String {
    catalog::pp_migrate_model_id(platform.into(), provider.as_deref(), &model_id)
}

/// The cloud-STT model ids only the live WebSocket route can serve
/// (lower-case, from `shared-conformance/live-only-models.json`).
#[uniffi::export]
pub fn cloud_stt_live_only_model_ids() -> Vec<String> {
    catalog::live_only_model_ids().to_vec()
}

/// Whether `model_id` is live-only (trimmed, case-insensitive; `None` or blank
/// is false).
#[uniffi::export]
pub fn cloud_stt_is_live_only_model(model_id: Option<String>) -> bool {
    catalog::is_live_only_model(model_id.as_deref())
}
