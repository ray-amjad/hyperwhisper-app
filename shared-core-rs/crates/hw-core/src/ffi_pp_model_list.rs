//! UniFFI surface for the BYOK post-processing model picker rows
//! (`hw_catalog::pp_model_list`, read from
//! `shared-conformance/pp-model-list.json`).
//!
//! Rust decides which rows a head shows, in which order, and each provider's
//! default. Each head keeps its picker UI, its localisation and its store
//! writes.

use hw_catalog as catalog;

use crate::ffi_model_redirect::HwPpPlatform;

/// One post-processing model picker row, as the asking head shows it.
#[derive(uniffi::Record, Clone, Debug, PartialEq, Eq)]
pub struct HwPpModelRow {
    /// The macOS `PostProcessingProvider` raw value (`openai`, `local_llm`, ...).
    pub provider: String,
    /// The model id sent to the provider API.
    pub id: String,
    pub display_name: String,
    /// The head's description text, or (when `description_is_localization_key`)
    /// a macOS `Localizable.strings` key. Empty on Linux.
    pub description: String,
    pub description_is_localization_key: bool,
}

impl From<&catalog::PpModelRow> for HwPpModelRow {
    fn from(row: &catalog::PpModelRow) -> Self {
        Self {
            provider: row.provider.clone(),
            id: row.id.clone(),
            display_name: row.display_name.clone(),
            description: row.description.clone(),
            description_is_localization_key: row.description_is_localization_key,
        }
    }
}

/// Every post-processing model row `platform` shows, in its picker order.
#[uniffi::export]
pub fn pp_model_rows(platform: HwPpPlatform) -> Vec<HwPpModelRow> {
    catalog::pp_model_rows(platform.into())
        .iter()
        .map(HwPpModelRow::from)
        .collect()
}

/// The default model of `provider` (the macOS raw value) on `platform`, or
/// `None` when that head shows no row of the provider.
#[uniffi::export]
pub fn pp_default_model_id(platform: HwPpPlatform, provider: String) -> Option<String> {
    catalog::pp_default_model_id(platform.into(), &provider)
}
