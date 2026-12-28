//! `hw-settings` — the shared settings contract (Rust-unification piece 4).
//!
//! One registry ([`registry`]) of the user settings the three desktop apps
//! share. Each row says:
//!
//! * the **canonical key** (`textOutput.pasteResultText`). Where a setting is
//!   already in the universal backup format, the canonical key is its
//!   `<category>.<key>` there, which is also the Linux store key;
//! * the **type** ([`SettingType`]) and its **range** or **allowed values**;
//! * the **group** ([`SettingGroup`]) a settings screen shows it under;
//! * the **native key name** on each platform: the macOS `UserDefaults` /
//!   `@AppStorage` key, the Windows `SettingsData` property (the PascalCase key
//!   in `settings.json`), the Linux `PortableSettingsService` key. `None` means
//!   the platform does not have the setting;
//! * the **default on each platform**, in canonical form. Where the apps
//!   disagree today the row records each platform's own default and
//!   [`SettingSpec::default_drift`] is true. Nothing here changes an app's
//!   default: that is a decision for later;
//! * the **value spellings** on each platform for an enum setting (the
//!   streaming provider is `xai` on macOS and Windows but `grok` on Linux);
//! * an **access** marker ([`Access`]): API keys and the licence are
//!   [`Access::Secret`], OS permissions [`Access::OsPermission`], and settings
//!   only the user may flip by hand (the Local API switch itself)
//!   [`Access::NotSettable`]. The marker is data. This crate does not decide
//!   who may write what.
//!
//! Three functions use the registry: [`validate`] (a value for a key, in
//! canonical form, is accepted and normalised or refused with a typed
//! [`SettingError`]), [`to_native`] and [`to_canonical`] (one platform's
//! spelling and back).
//!
//! # What this crate does not do
//!
//! No I/O and no storage: each app keeps reading and writing its own store
//! (UserDefaults, `settings.json`, the portable store). No HTTP shapes, no
//! Local API routes, no rule about which settings an agent may change, no
//! change history. Those build on this contract later.
//!
//! # hw-backup overlap
//!
//! The 24 settings in the universal backup format are mapped per platform by
//! `hw-backup` (`WINDOWS_*_PAIRS`, `LINUX_*_PAIRS`). The registry does not keep
//! a second copy of those names: [`backup_overlap`] reads hw-backup's tables,
//! and the crate's tests assert every row with a backup location agrees with
//! them (native names on Windows and Linux, and the Linux backup default).

#![cfg_attr(test, allow(clippy::unwrap_used, clippy::expect_used, clippy::indexing_slicing))]

pub mod document;
mod registry;

pub use registry::REGISTRY;

/// The three desktop apps.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum Platform {
    Macos,
    Windows,
    Linux,
}

impl Platform {
    pub const ALL: [Platform; 3] = [Platform::Macos, Platform::Windows, Platform::Linux];

    pub fn as_str(self) -> &'static str {
        match self {
            Platform::Macos => "macos",
            Platform::Windows => "windows",
            Platform::Linux => "linux",
        }
    }
}

/// The value type of a setting, in canonical form.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum SettingType {
    Bool,
    Int,
    Float,
    /// A string from a closed list ([`SettingSpec::allowed`]).
    Enum,
    /// Free text (a model id, a URL, a shortcut's persisted form).
    String,
    /// A structured list (custom endpoints). The registry names its keys on
    /// each platform; the shape is per-platform, so [`validate`] refuses every
    /// value with [`SettingError::WrongType`].
    List,
}

impl SettingType {
    pub fn as_str(self) -> &'static str {
        match self {
            SettingType::Bool => "bool",
            SettingType::Int => "int",
            SettingType::Float => "float",
            SettingType::Enum => "enum",
            SettingType::String => "string",
            SettingType::List => "list",
        }
    }
}

/// Where a settings screen shows the setting.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum SettingGroup {
    General,
    Shortcuts,
    Microphone,
    Sound,
    Output,
    Streaming,
    Storage,
    Models,
    CustomEndpoints,
    Advanced,
    Appearance,
    LocalApi,
    Account,
    Permissions,
}

impl SettingGroup {
    pub fn as_str(self) -> &'static str {
        match self {
            SettingGroup::General => "general",
            SettingGroup::Shortcuts => "shortcuts",
            SettingGroup::Microphone => "microphone",
            SettingGroup::Sound => "sound",
            SettingGroup::Output => "output",
            SettingGroup::Streaming => "streaming",
            SettingGroup::Storage => "storage",
            SettingGroup::Models => "models",
            SettingGroup::CustomEndpoints => "customEndpoints",
            SettingGroup::Advanced => "advanced",
            SettingGroup::Appearance => "appearance",
            SettingGroup::LocalApi => "localApi",
            SettingGroup::Account => "account",
            SettingGroup::Permissions => "permissions",
        }
    }
}

/// What kind of thing the setting is. A marker for callers, not a rule.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Access {
    /// An ordinary preference held in the app's settings store.
    Setting,
    /// A credential (API key, licence key). Held in the OS secret store, never
    /// in the settings store; the registry carries no value for it.
    Secret,
    /// An OS permission (microphone, accessibility). The OS grants it; no
    /// settings store holds it.
    OsPermission,
    /// Held in the settings store, but changed only by the user in the app
    /// (the Local API server switch itself).
    NotSettable,
}

impl Access {
    pub fn as_str(self) -> &'static str {
        match self {
            Access::Setting => "setting",
            Access::Secret => "secret",
            Access::OsPermission => "osPermission",
            Access::NotSettable => "notSettable",
        }
    }
}

/// A default in the registry tables (`const`-friendly).
#[derive(Debug, Clone, Copy, PartialEq)]
pub enum Default {
    Bool(bool),
    Int(i64),
    Float(f64),
    Str(&'static str),
    /// The key is absent and the app treats absence as "not set".
    Null,
}

impl Default {
    pub fn to_value(self) -> Value {
        match self {
            Default::Bool(b) => Value::Bool(b),
            Default::Int(i) => Value::Int(i),
            Default::Float(f) => Value::Float(f),
            Default::Str(s) => Value::Text(s.to_string()),
            Default::Null => Value::Null,
        }
    }
}

/// A setting value crossing the contract.
#[derive(Debug, Clone, PartialEq)]
pub enum Value {
    Bool(bool),
    Int(i64),
    Float(f64),
    Text(String),
    Null,
}

/// One value of an enum setting and how each platform spells it. `None` means
/// the platform does not offer that value.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct Spelling {
    pub canonical: &'static str,
    pub macos: Option<&'static str>,
    pub windows: Option<&'static str>,
    pub linux: Option<&'static str>,
}

impl Spelling {
    pub fn on(&self, platform: Platform) -> Option<&'static str> {
        match platform {
            Platform::Macos => self.macos,
            Platform::Windows => self.windows,
            Platform::Linux => self.linux,
        }
    }
}

/// A value a platform's reader accepts from its store beyond its own spelling.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct ReadAlias {
    pub platform: Platform,
    /// The stored text, as the reader matches it (after its own trim / case fold).
    pub stored: &'static str,
    pub canonical: &'static str,
}

/// A per-platform triple.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct PerPlatform<T: Copy> {
    pub macos: Option<T>,
    pub windows: Option<T>,
    pub linux: Option<T>,
}

impl<T: Copy> PerPlatform<T> {
    pub fn on(&self, platform: Platform) -> Option<T> {
        match platform {
            Platform::Macos => self.macos,
            Platform::Windows => self.windows,
            Platform::Linux => self.linux,
        }
    }
}

/// One registry row.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct SettingSpec {
    /// The canonical key, `<group-ish prefix>.<camelCaseName>`.
    pub key: &'static str,
    pub group: SettingGroup,
    pub kind: SettingType,
    pub access: Access,
    /// Whether "not set" (`Value::Null`) is a valid value.
    pub nullable: bool,
    /// Inclusive bounds for an Int or Float setting.
    pub min: Option<f64>,
    pub max: Option<f64>,
    /// The closed list of values for an Enum setting.
    pub allowed: &'static [Spelling],
    /// Platforms that store this enum as an integer. Their spelling in
    /// [`SettingSpec::allowed`] is the integer's decimal text (`"0"`), and
    /// [`to_native`] / [`to_canonical`] carry it as [`Value::Int`].
    pub int_enum_platforms: &'static [Platform],
    /// Platforms whose reader ignores ASCII case when it reads an enum value
    /// back from its store (`to_canonical` does the same there).
    pub case_insensitive_read: &'static [Platform],
    /// Platforms whose reader trims whitespace before it matches an enum value.
    pub trimmed_read: &'static [Platform],
    /// Extra values a platform's reader accepts from its store, beyond its own
    /// spelling: `(platform, stored value, canonical value)`. Linux reads `xai`
    /// as `grok`, for example (a restored macOS or Windows backup leaves it).
    pub read_aliases: &'static [ReadAlias],
    /// Platforms that store "not set" as `false` instead of an absent key
    /// (macOS KeyboardShortcuts writes `false` for a cleared shortcut).
    /// [`to_canonical`] reads that `false` as [`Value::Null`], and
    /// [`to_native`] writes `Null` back as `false`.
    pub null_as_false: &'static [Platform],
    /// The key each platform stores the setting under.
    pub native_keys: PerPlatform<&'static str>,
    /// Each platform's default when the key is absent, in canonical form.
    pub defaults: PerPlatform<Default>,
    /// `(category, key)` in the universal backup `settings` block, when the
    /// setting travels in a backup.
    pub backup: Option<(&'static str, &'static str)>,
    /// One line for a reader: drift, units, where the default comes from.
    pub note: &'static str,
}

impl SettingSpec {
    /// The platforms that have this setting.
    pub fn platforms(&self) -> Vec<Platform> {
        Platform::ALL
            .into_iter()
            .filter(|p| self.native_keys.on(*p).is_some())
            .collect()
    }

    /// True when the platforms that have the setting do not share one default.
    pub fn default_drift(&self) -> bool {
        let mut seen: Option<Default> = None;
        for p in Platform::ALL {
            if let Some(d) = self.defaults.on(p) {
                match seen {
                    None => seen = Some(d),
                    Some(s) if s != d => return true,
                    Some(_) => {}
                }
            }
        }
        false
    }

    /// True when some value is spelled differently on some platform.
    pub fn spelling_drift(&self) -> bool {
        self.allowed.iter().any(|s| {
            Platform::ALL
                .into_iter()
                .any(|p| s.on(p).is_some_and(|n| n != s.canonical))
        })
    }
}

/// Why a value was refused.
#[derive(Debug, Clone, PartialEq)]
pub enum SettingError {
    /// No registry row has this key.
    UnknownKey { key: String },
    /// The setting does not exist on this platform.
    NotOnPlatform { key: String, platform: Platform },
    /// The value is the wrong type. `expected` is [`SettingType::as_str`].
    WrongType { key: String, expected: SettingType },
    /// A number outside the setting's inclusive range.
    OutOfRange {
        key: String,
        min: Option<f64>,
        max: Option<f64>,
    },
    /// A string that is not one of the setting's values.
    NotAllowed { key: String, allowed: Vec<String> },
    /// `Null` for a setting that must hold a value.
    NullNotAllowed { key: String },
}

impl std::fmt::Display for SettingError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            SettingError::UnknownKey { key } => write!(f, "unknown setting {key}"),
            SettingError::NotOnPlatform { key, platform } => {
                write!(f, "{key} does not exist on {}", platform.as_str())
            }
            SettingError::WrongType { key, expected } => {
                write!(f, "{key} must be a {}", expected.as_str())
            }
            SettingError::OutOfRange { key, min, max } => {
                let lo = min.map_or("-inf".to_string(), |v| v.to_string());
                let hi = max.map_or("inf".to_string(), |v| v.to_string());
                write!(f, "{key} must be between {lo} and {hi}")
            }
            SettingError::NotAllowed { key, allowed } => {
                write!(f, "{key} must be one of {}", allowed.join(", "))
            }
            SettingError::NullNotAllowed { key } => write!(f, "{key} must have a value"),
        }
    }
}

impl std::error::Error for SettingError {}

/// Every registry row, in a stable order.
pub fn registry() -> &'static [SettingSpec] {
    REGISTRY
}

/// The row for a canonical key.
pub fn find(key: &str) -> Option<&'static SettingSpec> {
    REGISTRY.iter().find(|s| s.key == key)
}

/// The row a platform's native key belongs to. The key is matched as the
/// registry spells it: a Linux shortcut stored as two keys is found only by
/// its joined form (`toggleShortcutModifiers+toggleShortcutKey`), and a
/// Windows nested property only by its dotted path (`PushToTalk.Mode`).
pub fn find_native(platform: Platform, native_key: &str) -> Option<&'static SettingSpec> {
    REGISTRY
        .iter()
        .find(|s| s.native_keys.on(platform) == Some(native_key))
}

fn spec_or_err(key: &str) -> Result<&'static SettingSpec, SettingError> {
    find(key).ok_or_else(|| SettingError::UnknownKey {
        key: key.to_string(),
    })
}

/// A whole number held as a float (`60.0`) is an int; anything else is not.
fn as_whole(f: f64) -> Option<i64> {
    // `i64::MAX as f64` rounds up to 2^63, so the upper bound is exclusive: a
    // float of 2^63 would otherwise saturate to i64::MAX instead of refusing.
    if f.is_finite() && f.fract() == 0.0 && f >= i64::MIN as f64 && f < i64::MAX as f64 {
        Some(f as i64)
    } else {
        None
    }
}

fn check_range(spec: &SettingSpec, n: f64) -> Result<(), SettingError> {
    let below = spec.min.is_some_and(|m| n < m);
    let above = spec.max.is_some_and(|m| n > m);
    if below || above || n.is_nan() {
        return Err(SettingError::OutOfRange {
            key: spec.key.to_string(),
            min: spec.min,
            max: spec.max,
        });
    }
    Ok(())
}

fn validate_spec(spec: &SettingSpec, value: &Value) -> Result<Value, SettingError> {
    let wrong = || SettingError::WrongType {
        key: spec.key.to_string(),
        expected: spec.kind,
    };
    if let Value::Null = value {
        return if spec.nullable {
            Ok(Value::Null)
        } else {
            Err(SettingError::NullNotAllowed {
                key: spec.key.to_string(),
            })
        };
    }
    match spec.kind {
        SettingType::Bool => match value {
            Value::Bool(b) => Ok(Value::Bool(*b)),
            _ => Err(wrong()),
        },
        SettingType::Int => {
            let i = match value {
                Value::Int(i) => *i,
                Value::Float(f) => as_whole(*f).ok_or_else(wrong)?,
                _ => return Err(wrong()),
            };
            check_range(spec, i as f64)?;
            Ok(Value::Int(i))
        }
        SettingType::Float => {
            let f = match value {
                Value::Float(f) if f.is_finite() => *f,
                Value::Int(i) => *i as f64,
                _ => return Err(wrong()),
            };
            check_range(spec, f)?;
            Ok(Value::Float(f))
        }
        SettingType::Enum => {
            let Value::Text(s) = value else {
                return Err(wrong());
            };
            spec.allowed
                .iter()
                .find(|a| a.canonical == s)
                .map(|a| Value::Text(a.canonical.to_string()))
                .ok_or_else(|| SettingError::NotAllowed {
                    key: spec.key.to_string(),
                    allowed: spec.allowed.iter().map(|a| a.canonical.to_string()).collect(),
                })
        }
        SettingType::String => match value {
            Value::Text(s) => Ok(Value::Text(s.clone())),
            _ => Err(wrong()),
        },
        SettingType::List => Err(wrong()),
    }
}

/// Accept a canonical value for `key`, normalised (a whole float for an int
/// becomes an int, an int for a float becomes a float), or refuse it.
///
/// Ranges are checked, not clamped: a caller that wants the app's own clamp
/// still applies it natively. Access markers are not checked here.
pub fn validate(key: &str, value: &Value) -> Result<Value, SettingError> {
    validate_spec(spec_or_err(key)?, value)
}

fn platform_spec(platform: Platform, key: &str) -> Result<&'static SettingSpec, SettingError> {
    let spec = spec_or_err(key)?;
    if spec.native_keys.on(platform).is_none() {
        return Err(SettingError::NotOnPlatform {
            key: key.to_string(),
            platform,
        });
    }
    Ok(spec)
}

/// Refusal for a native value: lists `platform`'s own spellings.
fn not_allowed_on(spec: &SettingSpec, platform: Platform) -> SettingError {
    SettingError::NotAllowed {
        key: spec.key.to_string(),
        allowed: spec
            .allowed
            .iter()
            .filter_map(|a| a.on(platform).map(str::to_string))
            .collect(),
    }
}

/// Refusal for a canonical value `platform` does not offer: lists the
/// canonical values it does offer.
fn canonical_not_allowed_on(spec: &SettingSpec, platform: Platform) -> SettingError {
    SettingError::NotAllowed {
        key: spec.key.to_string(),
        allowed: spec
            .allowed
            .iter()
            .filter(|a| a.on(platform).is_some())
            .map(|a| a.canonical.to_string())
            .collect(),
    }
}

/// The canonical value a stored text means on `platform`, the way that
/// platform's reader matches it: its own spelling, then its read aliases,
/// with its trim and case fold. An unknown value is refused here, where the
/// apps' readers fall back to their default.
fn read_enum_text(spec: &SettingSpec, platform: Platform, stored: &str) -> Option<&'static str> {
    let text = if spec.trimmed_read.contains(&platform) {
        stored.trim()
    } else {
        stored
    };
    let fold = spec.case_insensitive_read.contains(&platform);
    let eq = |a: &str| if fold { a.eq_ignore_ascii_case(text) } else { a == text };
    spec.allowed
        .iter()
        .find(|a| a.on(platform).is_some_and(eq))
        .map(|a| a.canonical)
        .or_else(|| {
            spec.read_aliases
                .iter()
                .find(|r| r.platform == platform && eq(r.stored))
                .map(|r| r.canonical)
        })
}

/// A canonical value for `key`, validated, in `platform`'s own spelling.
pub fn to_native(platform: Platform, key: &str, value: &Value) -> Result<Value, SettingError> {
    let spec = platform_spec(platform, key)?;
    let v = validate_spec(spec, value)?;
    if v == Value::Null && spec.null_as_false.contains(&platform) {
        return Ok(Value::Bool(false));
    }
    match (&v, spec.kind) {
        (Value::Text(s), SettingType::Enum) => spec
            .allowed
            .iter()
            .find(|a| a.canonical == s)
            .and_then(|a| a.on(platform))
            .and_then(|n| {
                if spec.int_enum_platforms.contains(&platform) {
                    n.parse::<i64>().ok().map(Value::Int)
                } else {
                    Some(Value::Text(n.to_string()))
                }
            })
            .ok_or_else(|| canonical_not_allowed_on(spec, platform)),
        _ => Ok(v),
    }
}

/// A value as `platform` stores it under `key`'s native name, in canonical
/// form and validated.
pub fn to_canonical(platform: Platform, key: &str, value: &Value) -> Result<Value, SettingError> {
    let spec = platform_spec(platform, key)?;
    let int_enum = spec.int_enum_platforms.contains(&platform);
    if *value == Value::Bool(false) && spec.null_as_false.contains(&platform) {
        return validate_spec(spec, &Value::Null);
    }
    let v = match (value, spec.kind) {
        (Value::Null, _) => Value::Null,
        (_, SettingType::Enum) if int_enum => {
            let i = match value {
                Value::Int(i) => Some(*i),
                Value::Float(f) => as_whole(*f),
                _ => None,
            }
            .ok_or_else(|| SettingError::WrongType {
                key: key.to_string(),
                expected: SettingType::Int,
            })?;
            let text = i.to_string();
            let a = spec
                .allowed
                .iter()
                .find(|a| a.on(platform) == Some(text.as_str()))
                .ok_or_else(|| not_allowed_on(spec, platform))?;
            Value::Text(a.canonical.to_string())
        }
        (Value::Text(s), SettingType::Enum) => Value::Text(
            read_enum_text(spec, platform, s)
                .ok_or_else(|| not_allowed_on(spec, platform))?
                .to_string(),
        ),
        _ => value.clone(),
    };
    validate_spec(spec, &v)
}

/// The registry rows that the universal backup format also carries, with
/// hw-backup's own native names for Windows and Linux and its Linux backup
/// default. The registry's tests assert they agree with the rows.
pub fn backup_overlap() -> Vec<BackupOverlap> {
    let mut out = Vec::new();
    let windows: Vec<(&str, &[(&str, &str)])> = vec![
        ("general", hw_backup::WINDOWS_GENERAL_PAIRS),
        ("textOutput", hw_backup::WINDOWS_TEXT_OUTPUT_PAIRS),
        ("storage", hw_backup::WINDOWS_STORAGE_PAIRS),
        ("streaming", hw_backup::WINDOWS_STREAMING_PAIRS),
        ("advanced", hw_backup::WINDOWS_ADVANCED_PAIRS),
    ];
    let linux: Vec<(&str, &[hw_backup::mapping::LinuxSettingPair])> = vec![
        ("general", hw_backup::LINUX_GENERAL_PAIRS),
        ("textOutput", hw_backup::LINUX_TEXT_OUTPUT_PAIRS),
        ("storage", hw_backup::LINUX_STORAGE_PAIRS),
        ("streaming", hw_backup::LINUX_STREAMING_PAIRS),
        ("advanced", hw_backup::LINUX_ADVANCED_PAIRS),
    ];
    for (category, rows) in &linux {
        for (native, universal, default) in *rows {
            let windows_key = windows
                .iter()
                .find(|(c, _)| c == category)
                .and_then(|(_, pairs)| pairs.iter().find(|(_, u)| u == universal))
                .map(|(n, _)| *n);
            out.push(BackupOverlap {
                category,
                key: universal,
                windows_key,
                linux_key: native,
                linux_backup_default: match default {
                    hw_backup::LinuxSettingDefault::Bool(b) => Value::Bool(*b),
                    hw_backup::LinuxSettingDefault::Int(i) => Value::Int(*i),
                    hw_backup::LinuxSettingDefault::Float(f) => Value::Float(*f),
                    hw_backup::LinuxSettingDefault::Null => Value::Null,
                },
            });
        }
    }
    out
}

/// One universal-backup setting as hw-backup maps it.
#[derive(Debug, Clone, PartialEq)]
pub struct BackupOverlap {
    pub category: &'static str,
    pub key: &'static str,
    pub windows_key: Option<&'static str>,
    pub linux_key: &'static str,
    pub linux_backup_default: Value,
}

#[cfg(test)]
mod tests;
