//! UniFFI surface for the canonical settings document (`hw_settings::document`,
//! Rust-unification piece 5).
//!
//! Rust decides; the app does the I/O. A .NET head reads its legacy
//! `settings.json`, its previous-good backup and the canonical document file,
//! passes their text to [`settings_storage_load`], and gets back which source
//! won, the settings in its own native shape and what to write. On every save
//! it writes the legacy file as before, passes that text to
//! [`settings_storage_save`] and writes the document it gets back next to it.
//!
//! Documents cross the boundary as JSON text, so the bindings carry no
//! per-setting types and a newer document schema needs no binding change.

use hw_settings::document as doc;
use hw_settings::Platform;

use crate::ffi_settings::{HwSettingError, HwSettingPlatform, HwSettingType, HwSettingValue};

/// Where the settings were read from (`hw_settings::document::LoadSource`).
#[derive(uniffi::Enum, Clone, Copy, Debug, PartialEq, Eq)]
pub enum HwSettingsLoadSource {
    /// No file: a fresh install.
    Fresh,
    /// The canonical document.
    Canonical,
    /// The legacy file, first launch of this build.
    LegacyMigrated,
    /// The legacy file, changed by an older build after the document was written.
    LegacyChanged,
    /// The previous-good legacy backup (the legacy file was damaged or missing).
    LegacyBackup,
    /// The readable entries of a damaged legacy file.
    LegacySalvaged,
    /// A legacy file exists but nothing in it could be read.
    Unreadable,
}

impl From<doc::LoadSource> for HwSettingsLoadSource {
    fn from(s: doc::LoadSource) -> Self {
        match s {
            doc::LoadSource::Fresh => HwSettingsLoadSource::Fresh,
            doc::LoadSource::Canonical => HwSettingsLoadSource::Canonical,
            doc::LoadSource::LegacyMigrated => HwSettingsLoadSource::LegacyMigrated,
            doc::LoadSource::LegacyChanged => HwSettingsLoadSource::LegacyChanged,
            doc::LoadSource::LegacyBackup => HwSettingsLoadSource::LegacyBackup,
            doc::LoadSource::LegacySalvaged => HwSettingsLoadSource::LegacySalvaged,
            doc::LoadSource::Unreadable => HwSettingsLoadSource::Unreadable,
        }
    }
}

/// Something worth logging that did not stop a load or save.
#[derive(uniffi::Record, Clone, Debug, PartialEq)]
pub struct HwSettingsDocumentIssue {
    /// The native key, or "" for the file as a whole.
    pub key: String,
    pub message: String,
}

impl From<doc::Issue> for HwSettingsDocumentIssue {
    fn from(i: doc::Issue) -> Self {
        HwSettingsDocumentIssue {
            key: i.key,
            message: i.message,
        }
    }
}

/// The answer of [`settings_storage_load`].
#[derive(uniffi::Record, Clone, Debug, PartialEq)]
pub struct HwSettingsStorageLoad {
    pub source: HwSettingsLoadSource,
    /// The settings as a JSON object in the platform's own native shape
    /// (Windows `SettingsData`, the Linux `PortableSettingsService` map).
    pub native_json: String,
    /// The canonical document, as JSON text.
    pub document_json: String,
    /// Write `document_json` to the canonical document file.
    pub write_canonical: bool,
    /// The legacy file is missing or damaged: save normally (legacy file,
    /// then the document from [`settings_storage_save`]) so an older build
    /// finds the settings.
    pub rewrite_legacy: bool,
    pub issues: Vec<HwSettingsDocumentIssue>,
}

/// The answer of [`settings_storage_save`].
#[derive(uniffi::Record, Clone, Debug, PartialEq)]
pub struct HwSettingsStorageSave {
    /// The canonical document to write, as JSON text.
    pub document_json: String,
    pub issues: Vec<HwSettingsDocumentIssue>,
}

/// Why a document call failed.
#[derive(uniffi::Error, Debug, PartialEq)]
pub enum HwSettingsDocumentError {
    /// Not a settings document, or a legacy text that is not a JSON object.
    Invalid { message: String },
    /// Written by a newer build with a schema this build does not read.
    NewerSchema { found: u32, supported: u32 },
    UnknownKey { key: String },
    NotOnPlatform { key: String, platform: HwSettingPlatform },
    WrongType { key: String, expected: HwSettingType },
    OutOfRange { key: String, min: Option<f64>, max: Option<f64> },
    NotAllowed { key: String, allowed: Vec<String> },
    NullNotAllowed { key: String },
}

impl std::fmt::Display for HwSettingsDocumentError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        let setting = |e: HwSettingError| e.to_string();
        let text = match self {
            HwSettingsDocumentError::Invalid { message } => format!("invalid settings document: {message}"),
            HwSettingsDocumentError::NewerSchema { found, supported } => {
                format!("settings document schema {found} is newer than this build reads ({supported})")
            }
            HwSettingsDocumentError::UnknownKey { key } => setting(HwSettingError::UnknownKey { key: key.clone() }),
            HwSettingsDocumentError::NotOnPlatform { key, platform } => setting(HwSettingError::NotOnPlatform {
                key: key.clone(),
                platform: *platform,
            }),
            HwSettingsDocumentError::WrongType { key, expected } => setting(HwSettingError::WrongType {
                key: key.clone(),
                expected: *expected,
            }),
            HwSettingsDocumentError::OutOfRange { key, min, max } => setting(HwSettingError::OutOfRange {
                key: key.clone(),
                min: *min,
                max: *max,
            }),
            HwSettingsDocumentError::NotAllowed { key, allowed } => setting(HwSettingError::NotAllowed {
                key: key.clone(),
                allowed: allowed.clone(),
            }),
            HwSettingsDocumentError::NullNotAllowed { key } => {
                setting(HwSettingError::NullNotAllowed { key: key.clone() })
            }
        };
        f.write_str(&text)
    }
}

impl std::error::Error for HwSettingsDocumentError {}

impl From<hw_settings::SettingError> for HwSettingsDocumentError {
    fn from(e: hw_settings::SettingError) -> Self {
        match HwSettingError::from(e) {
            HwSettingError::UnknownKey { key } => HwSettingsDocumentError::UnknownKey { key },
            HwSettingError::NotOnPlatform { key, platform } => HwSettingsDocumentError::NotOnPlatform { key, platform },
            HwSettingError::WrongType { key, expected } => HwSettingsDocumentError::WrongType { key, expected },
            HwSettingError::OutOfRange { key, min, max } => HwSettingsDocumentError::OutOfRange { key, min, max },
            HwSettingError::NotAllowed { key, allowed } => HwSettingsDocumentError::NotAllowed { key, allowed },
            HwSettingError::NullNotAllowed { key } => HwSettingsDocumentError::NullNotAllowed { key },
        }
    }
}

impl From<doc::DocumentError> for HwSettingsDocumentError {
    fn from(e: doc::DocumentError) -> Self {
        match e {
            doc::DocumentError::Invalid { message } => HwSettingsDocumentError::Invalid { message },
            doc::DocumentError::NewerSchema { found, supported } => {
                HwSettingsDocumentError::NewerSchema { found, supported }
            }
            doc::DocumentError::Setting(s) => s.into(),
        }
    }
}

fn issues(list: Vec<doc::Issue>) -> Vec<HwSettingsDocumentIssue> {
    list.into_iter().map(Into::into).collect()
}

fn object_text(map: &serde_json::Map<String, serde_json::Value>) -> String {
    serde_json::to_string(map).unwrap_or_else(|_| "{}".to_string())
}

/// The newest canonical document schema this build reads and writes.
#[uniffi::export]
pub fn settings_document_schema_version() -> u32 {
    doc::SCHEMA_VERSION
}

/// Decide where the settings come from and return them in both forms. Never
/// fails: a damaged file is reported in `issues` and the next source is read.
#[uniffi::export]
pub fn settings_storage_load(
    platform: HwSettingPlatform,
    canonical_text: Option<String>,
    legacy_text: Option<String>,
    legacy_backup_text: Option<String>,
) -> HwSettingsStorageLoad {
    let out = doc::load(
        Platform::from(platform),
        canonical_text.as_deref(),
        legacy_text.as_deref(),
        legacy_backup_text.as_deref(),
    );
    HwSettingsStorageLoad {
        source: out.source.into(),
        native_json: object_text(&out.native),
        document_json: doc::to_json(&out.document),
        write_canonical: out.write_canonical,
        rewrite_legacy: out.rewrite_legacy,
        issues: issues(out.issues),
    }
}

/// The canonical document to write next to the legacy file the app has just
/// written (`legacy_text` is exactly that file's text). `previous_document_json`
/// is the document from the last load or save; with `carry_unknown` (a typed
/// store such as Windows `SettingsData`), its entries for keys the legacy text
/// no longer holds are kept.
#[uniffi::export]
pub fn settings_storage_save(
    platform: HwSettingPlatform,
    legacy_text: String,
    previous_document_json: Option<String>,
    carry_unknown: bool,
) -> Result<HwSettingsStorageSave, HwSettingsDocumentError> {
    let previous = previous_document_json.as_deref().and_then(|t| doc::parse(t).ok());
    let (document, list) = doc::for_save(Platform::from(platform), &legacy_text, previous.as_ref(), carry_unknown)?;
    Ok(HwSettingsStorageSave {
        document_json: doc::to_json(&document),
        issues: issues(list),
    })
}

/// The native settings object (JSON text) a document stands for.
#[uniffi::export]
pub fn settings_document_to_native(document_json: String) -> Result<String, HwSettingsDocumentError> {
    let d = doc::parse(&document_json)?;
    Ok(object_text(&doc::to_native(&d).0))
}

/// Validate-on-write: the document with `key` set to `value` (canonical
/// form), or the registry's refusal. A refusal leaves the document as it was.
#[uniffi::export]
pub fn settings_document_patch(
    document_json: String,
    key: String,
    value: HwSettingValue,
) -> Result<String, HwSettingsDocumentError> {
    let d = doc::parse(&document_json)?;
    let patched = doc::patch(&d, &key, &hw_settings::Value::from(&value))?;
    Ok(doc::to_json(&patched))
}

/// The effective value of `key`: the stored canonical value, else the
/// registry's default on the document's platform.
#[uniffi::export]
pub fn settings_document_get(document_json: String, key: String) -> Result<HwSettingValue, HwSettingsDocumentError> {
    let d = doc::parse(&document_json)?;
    Ok(doc::get(&d, &key)?.into())
}
