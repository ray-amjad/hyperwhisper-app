//! UniFFI surface for the shared settings contract (`hw-settings`,
//! Rust-unification piece 4).
//!
//! Same shape as `ffi_stats` / `ffi_vocabulary_transfer`: the leaf crate's
//! types are mirrored here as owned `Hw`-prefixed records, so `hw-settings`
//! stays a plain crate with no UniFFI in it.
//!
//! Contract only. The apps keep their own settings stores; these functions
//! describe the settings and check or translate a value. Nothing here reads or
//! writes a store, and nothing here decides who may change a setting.

use hw_settings as hs;

/// The three desktop apps.
#[derive(uniffi::Enum, Clone, Copy, Debug, PartialEq, Eq)]
pub enum HwSettingPlatform {
    Macos,
    Windows,
    Linux,
}

impl From<HwSettingPlatform> for hs::Platform {
    fn from(p: HwSettingPlatform) -> Self {
        match p {
            HwSettingPlatform::Macos => hs::Platform::Macos,
            HwSettingPlatform::Windows => hs::Platform::Windows,
            HwSettingPlatform::Linux => hs::Platform::Linux,
        }
    }
}

impl From<hs::Platform> for HwSettingPlatform {
    fn from(p: hs::Platform) -> Self {
        match p {
            hs::Platform::Macos => HwSettingPlatform::Macos,
            hs::Platform::Windows => HwSettingPlatform::Windows,
            hs::Platform::Linux => HwSettingPlatform::Linux,
        }
    }
}

/// A setting's value type in canonical form.
#[derive(uniffi::Enum, Clone, Copy, Debug, PartialEq, Eq)]
pub enum HwSettingType {
    Bool,
    Int,
    Float,
    Enum,
    String,
    List,
}

impl From<hs::SettingType> for HwSettingType {
    fn from(t: hs::SettingType) -> Self {
        match t {
            hs::SettingType::Bool => HwSettingType::Bool,
            hs::SettingType::Int => HwSettingType::Int,
            hs::SettingType::Float => HwSettingType::Float,
            hs::SettingType::Enum => HwSettingType::Enum,
            hs::SettingType::String => HwSettingType::String,
            hs::SettingType::List => HwSettingType::List,
        }
    }
}

/// What kind of thing a setting is (`hw_settings::Access`).
#[derive(uniffi::Enum, Clone, Copy, Debug, PartialEq, Eq)]
pub enum HwSettingAccess {
    Setting,
    Secret,
    OsPermission,
    NotSettable,
}

impl From<hs::Access> for HwSettingAccess {
    fn from(a: hs::Access) -> Self {
        match a {
            hs::Access::Setting => HwSettingAccess::Setting,
            hs::Access::Secret => HwSettingAccess::Secret,
            hs::Access::OsPermission => HwSettingAccess::OsPermission,
            hs::Access::NotSettable => HwSettingAccess::NotSettable,
        }
    }
}

/// A setting value. `Null` means "not set".
#[derive(uniffi::Enum, Clone, Debug, PartialEq)]
pub enum HwSettingValue {
    Bool { v: bool },
    Int { v: i64 },
    Float { v: f64 },
    Text { v: String },
    Null,
}

impl From<&HwSettingValue> for hs::Value {
    fn from(v: &HwSettingValue) -> Self {
        match v {
            HwSettingValue::Bool { v } => hs::Value::Bool(*v),
            HwSettingValue::Int { v } => hs::Value::Int(*v),
            HwSettingValue::Float { v } => hs::Value::Float(*v),
            HwSettingValue::Text { v } => hs::Value::Text(v.clone()),
            HwSettingValue::Null => hs::Value::Null,
        }
    }
}

impl From<hs::Value> for HwSettingValue {
    fn from(v: hs::Value) -> Self {
        match v {
            hs::Value::Bool(v) => HwSettingValue::Bool { v },
            hs::Value::Int(v) => HwSettingValue::Int { v },
            hs::Value::Float(v) => HwSettingValue::Float { v },
            hs::Value::Text(v) => HwSettingValue::Text { v },
            hs::Value::Null => HwSettingValue::Null,
        }
    }
}

/// One value of an enum setting and each platform's spelling of it. `None`
/// means the platform does not offer the value.
#[derive(uniffi::Record, Clone, Debug, PartialEq)]
pub struct HwSettingSpelling {
    pub canonical: String,
    pub macos: Option<String>,
    pub windows: Option<String>,
    pub linux: Option<String>,
}

/// A value a platform's reader accepts from its store beyond its own spelling
/// (`hw_settings::ReadAlias`).
#[derive(uniffi::Record, Clone, Debug, PartialEq)]
pub struct HwSettingReadAlias {
    pub platform: HwSettingPlatform,
    pub stored: String,
    pub canonical: String,
}

/// One row of the settings registry (`hw_settings::SettingSpec`).
#[derive(uniffi::Record, Clone, Debug, PartialEq)]
pub struct HwSettingSpec {
    pub key: String,
    /// `hw_settings::SettingGroup::as_str`: `general`, `shortcuts`, ...
    pub group: String,
    pub kind: HwSettingType,
    pub access: HwSettingAccess,
    pub nullable: bool,
    pub min: Option<f64>,
    pub max: Option<f64>,
    pub allowed: Vec<HwSettingSpelling>,
    /// Platforms that store this enum as its integer (Windows `ThemeMode`).
    pub int_enum_platforms: Vec<HwSettingPlatform>,
    /// Platforms whose reader ignores case when it reads an enum value.
    pub case_insensitive_read_platforms: Vec<HwSettingPlatform>,
    /// Platforms whose reader trims an enum value before matching it.
    pub trimmed_read_platforms: Vec<HwSettingPlatform>,
    pub read_aliases: Vec<HwSettingReadAlias>,
    /// Platforms that store "not set" as `false` (a cleared macOS shortcut).
    pub null_as_false_platforms: Vec<HwSettingPlatform>,
    pub macos_key: Option<String>,
    pub windows_key: Option<String>,
    pub linux_key: Option<String>,
    pub macos_default: Option<HwSettingValue>,
    pub windows_default: Option<HwSettingValue>,
    pub linux_default: Option<HwSettingValue>,
    pub backup_category: Option<String>,
    pub backup_key: Option<String>,
    pub default_drift: bool,
    pub spelling_drift: bool,
    pub note: String,
}

fn owned(s: Option<&'static str>) -> Option<String> {
    s.map(str::to_string)
}

fn platforms(ps: &[hs::Platform]) -> Vec<HwSettingPlatform> {
    ps.iter().map(|p| (*p).into()).collect()
}

impl From<&hs::SettingSpec> for HwSettingSpec {
    fn from(s: &hs::SettingSpec) -> Self {
        HwSettingSpec {
            key: s.key.to_string(),
            group: s.group.as_str().to_string(),
            kind: s.kind.into(),
            access: s.access.into(),
            nullable: s.nullable,
            min: s.min,
            max: s.max,
            allowed: s
                .allowed
                .iter()
                .map(|a| HwSettingSpelling {
                    canonical: a.canonical.to_string(),
                    macos: owned(a.macos),
                    windows: owned(a.windows),
                    linux: owned(a.linux),
                })
                .collect(),
            int_enum_platforms: platforms(s.int_enum_platforms),
            case_insensitive_read_platforms: platforms(s.case_insensitive_read),
            trimmed_read_platforms: platforms(s.trimmed_read),
            read_aliases: s
                .read_aliases
                .iter()
                .map(|r| HwSettingReadAlias {
                    platform: r.platform.into(),
                    stored: r.stored.to_string(),
                    canonical: r.canonical.to_string(),
                })
                .collect(),
            null_as_false_platforms: platforms(s.null_as_false),
            macos_key: owned(s.native_keys.macos),
            windows_key: owned(s.native_keys.windows),
            linux_key: owned(s.native_keys.linux),
            macos_default: s.defaults.macos.map(|d| d.to_value().into()),
            windows_default: s.defaults.windows.map(|d| d.to_value().into()),
            linux_default: s.defaults.linux.map(|d| d.to_value().into()),
            backup_category: s.backup.map(|(c, _)| c.to_string()),
            backup_key: s.backup.map(|(_, k)| k.to_string()),
            default_drift: s.default_drift(),
            spelling_drift: s.spelling_drift(),
            note: s.note.to_string(),
        }
    }
}

/// Why a setting value was refused (`hw_settings::SettingError`).
#[derive(uniffi::Error, Debug, PartialEq)]
pub enum HwSettingError {
    UnknownKey {
        key: String,
    },
    NotOnPlatform {
        key: String,
        platform: HwSettingPlatform,
    },
    WrongType {
        key: String,
        expected: HwSettingType,
    },
    OutOfRange {
        key: String,
        min: Option<f64>,
        max: Option<f64>,
    },
    NotAllowed {
        key: String,
        allowed: Vec<String>,
    },
    NullNotAllowed {
        key: String,
    },
}

impl std::fmt::Display for HwSettingError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        let inner: hs::SettingError = match self {
            HwSettingError::UnknownKey { key } => hs::SettingError::UnknownKey { key: key.clone() },
            HwSettingError::NotOnPlatform { key, platform } => hs::SettingError::NotOnPlatform {
                key: key.clone(),
                platform: (*platform).into(),
            },
            HwSettingError::WrongType { key, expected } => hs::SettingError::WrongType {
                key: key.clone(),
                expected: match expected {
                    HwSettingType::Bool => hs::SettingType::Bool,
                    HwSettingType::Int => hs::SettingType::Int,
                    HwSettingType::Float => hs::SettingType::Float,
                    HwSettingType::Enum => hs::SettingType::Enum,
                    HwSettingType::String => hs::SettingType::String,
                    HwSettingType::List => hs::SettingType::List,
                },
            },
            HwSettingError::OutOfRange { key, min, max } => hs::SettingError::OutOfRange {
                key: key.clone(),
                min: *min,
                max: *max,
            },
            HwSettingError::NotAllowed { key, allowed } => hs::SettingError::NotAllowed {
                key: key.clone(),
                allowed: allowed.clone(),
            },
            HwSettingError::NullNotAllowed { key } => {
                hs::SettingError::NullNotAllowed { key: key.clone() }
            }
        };
        write!(f, "{inner}")
    }
}

impl From<hs::SettingError> for HwSettingError {
    fn from(e: hs::SettingError) -> Self {
        match e {
            hs::SettingError::UnknownKey { key } => HwSettingError::UnknownKey { key },
            hs::SettingError::NotOnPlatform { key, platform } => HwSettingError::NotOnPlatform {
                key,
                platform: platform.into(),
            },
            hs::SettingError::WrongType { key, expected } => HwSettingError::WrongType {
                key,
                expected: expected.into(),
            },
            hs::SettingError::OutOfRange { key, min, max } => {
                HwSettingError::OutOfRange { key, min, max }
            }
            hs::SettingError::NotAllowed { key, allowed } => {
                HwSettingError::NotAllowed { key, allowed }
            }
            hs::SettingError::NullNotAllowed { key } => HwSettingError::NullNotAllowed { key },
        }
    }
}

/// Every shared setting, in registry order.
#[uniffi::export]
pub fn settings_registry() -> Vec<HwSettingSpec> {
    hs::registry().iter().map(Into::into).collect()
}

/// The registry row for a canonical key.
#[uniffi::export]
pub fn settings_find(key: String) -> Option<HwSettingSpec> {
    hs::find(&key).map(Into::into)
}

/// The canonical key a platform's native key name belongs to.
#[uniffi::export]
pub fn settings_key_for_native(platform: HwSettingPlatform, native_key: String) -> Option<String> {
    hs::find_native(platform.into(), &native_key).map(|s| s.key.to_string())
}

/// A canonical value for `key`, accepted and normalised, or the reason it is
/// refused. Ranges are checked, never clamped.
#[uniffi::export]
pub fn settings_validate(key: String, value: HwSettingValue) -> Result<HwSettingValue, HwSettingError> {
    hs::validate(&key, &(&value).into())
        .map(Into::into)
        .map_err(Into::into)
}

/// A canonical value for `key`, validated, in `platform`'s own spelling.
#[uniffi::export]
pub fn settings_to_native(
    platform: HwSettingPlatform,
    key: String,
    value: HwSettingValue,
) -> Result<HwSettingValue, HwSettingError> {
    hs::to_native(platform.into(), &key, &(&value).into())
        .map(Into::into)
        .map_err(Into::into)
}

/// A value as `platform` stores it for `key`, in canonical form, validated.
#[uniffi::export]
pub fn settings_to_canonical(
    platform: HwSettingPlatform,
    key: String,
    value: HwSettingValue,
) -> Result<HwSettingValue, HwSettingError> {
    hs::to_canonical(platform.into(), &key, &(&value).into())
        .map(Into::into)
        .map_err(Into::into)
}
