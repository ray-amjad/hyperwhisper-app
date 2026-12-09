//! The canonical settings DOCUMENT (Rust-unification piece 5): what a .NET
//! head stores on disk, keyed by the registry's canonical keys.
//!
//! ```json
//! {
//!   "schemaVersion": 1,
//!   "platform": "windows",
//!   "values": { "textOutput.pasteResultText": false, ... },
//!   "extra": { "LastSelectedModel": "ggml-base.bin", ... },
//!   "legacyFingerprint": "fnv1a64:0123456789abcdef"
//! }
//! ```
//!
//! * `values` holds every native key that maps to a registry row on the
//!   document's platform and whose stored value the registry accepts, in
//!   canonical form. A key the user never stored is absent: [`get`] answers
//!   the registry's default for it, and nothing writes that default back.
//! * `extra` holds everything else, under its NATIVE key and as the raw JSON
//!   the app stored: keys with no registry row (Windows `LastSelectedModel`,
//!   `Version`, the Linux audio keys), secrets and lists, `null` for a key the
//!   app left unset, and any value the registry refuses (a wrong type, an
//!   out-of-range number, an unknown spelling). Nothing is dropped, so the
//!   native view [`to_native`] gives back is what the app's own reader saw.
//! * `legacyFingerprint` is a hash of the legacy `settings.json` text the app
//!   wrote together with this document. [`load`] uses it to notice that an
//!   older build (which only knows `settings.json`) changed the settings
//!   after this document was written; the legacy file wins then.
//!
//! The document never leaves the platform that wrote it (a Windows document
//! is read by Windows). No I/O here: the app reads and writes both files and
//! passes their text in.

use std::collections::BTreeMap;

use serde_json::{Map, Number, Value as Json};

use crate::{find, to_canonical, Access, Platform, SettingError, SettingSpec, SettingType, Value, REGISTRY};

/// The newest document schema this build reads and writes.
pub const SCHEMA_VERSION: u32 = 1;

/// One canonical settings document.
#[derive(Debug, Clone, PartialEq)]
pub struct SettingsDocument {
    pub schema_version: u32,
    pub platform: Platform,
    /// Canonical key -> canonical value.
    pub values: BTreeMap<String, Value>,
    /// Native key -> the raw JSON the app stored. A Windows nested property
    /// is held under its dotted path (`PushToTalk.CustomShortcut`).
    pub extra: Map<String, Json>,
    /// `values` entries this build does not know (a newer build's setting)
    /// or refuses, kept raw under their canonical key and written back into
    /// `values` by [`to_json`]. Never in the native view.
    pub unknown_values: Map<String, Json>,
    pub legacy_fingerprint: Option<String>,
    /// Fingerprints of the legacy texts written before the current one, newest
    /// first (at most [`HISTORY`]). A legacy backup (Windows `settings.json.bak`)
    /// whose fingerprint is here or current is not newer than this document.
    pub legacy_history: Vec<String>,
}

/// How many earlier legacy fingerprints a document remembers.
pub const HISTORY: usize = 3;

impl SettingsDocument {
    /// An empty document: every setting at its default.
    pub fn new(platform: Platform) -> Self {
        SettingsDocument {
            schema_version: SCHEMA_VERSION,
            platform,
            values: BTreeMap::new(),
            extra: Map::new(),
            unknown_values: Map::new(),
            legacy_fingerprint: None,
            legacy_history: Vec::new(),
        }
    }
}

/// Why a document could not be read.
#[derive(Debug, Clone, PartialEq)]
pub enum DocumentError {
    /// Not a settings document (bad JSON, missing fields, wrong types).
    Invalid { message: String },
    /// Written by a newer build with a schema this build does not know.
    NewerSchema { found: u32, supported: u32 },
    /// A value refused by the registry.
    Setting(SettingError),
}

impl std::fmt::Display for DocumentError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            DocumentError::Invalid { message } => write!(f, "invalid settings document: {message}"),
            DocumentError::NewerSchema { found, supported } => write!(
                f,
                "settings document schema {found} is newer than this build reads ({supported})"
            ),
            DocumentError::Setting(e) => write!(f, "{e}"),
        }
    }
}

impl std::error::Error for DocumentError {}

impl From<SettingError> for DocumentError {
    fn from(e: SettingError) -> Self {
        DocumentError::Setting(e)
    }
}

fn invalid(message: impl Into<String>) -> DocumentError {
    DocumentError::Invalid {
        message: message.into(),
    }
}

/// Something worth logging that did not stop the load or save.
#[derive(Debug, Clone, PartialEq)]
pub struct Issue {
    /// The native key (or `""` for the file as a whole).
    pub key: String,
    pub message: String,
}

fn issue(key: &str, message: impl Into<String>) -> Issue {
    Issue {
        key: key.to_string(),
        message: message.into(),
    }
}

// ---------------------------------------------------------------- fingerprint

/// A stable hash of a legacy file's text (FNV-1a, 64 bit). Not a security
/// measure: it only tells "the file this document was written with" apart
/// from "a file some other build wrote since".
pub fn fingerprint(text: &str) -> String {
    let mut h: u64 = 0xcbf2_9ce4_8422_2325;
    for b in text.as_bytes() {
        h ^= u64::from(*b);
        h = h.wrapping_mul(0x0000_0100_0000_01b3);
    }
    format!("fnv1a64:{h:016x}")
}

// ------------------------------------------------------------ value <-> JSON

fn json_to_value(j: &Json) -> Option<Value> {
    match j {
        Json::Null => Some(Value::Null),
        Json::Bool(b) => Some(Value::Bool(*b)),
        Json::Number(n) => n
            .as_i64()
            .map(Value::Int)
            .or_else(|| n.as_f64().map(Value::Float)),
        Json::String(s) => Some(Value::Text(s.clone())),
        Json::Array(_) | Json::Object(_) => None,
    }
}

/// A value as JSON. A whole float is written as a whole number (`10`, not
/// `10.0`) so a reader that wants an integer (System.Text.Json `int`) and one
/// that wants a double both read it.
fn value_to_json(v: &Value) -> Json {
    match v {
        Value::Bool(b) => Json::Bool(*b),
        Value::Int(i) => Json::Number(Number::from(*i)),
        Value::Float(f) => {
            if f.is_finite() && f.fract() == 0.0 && f.abs() < 9.0e15 {
                Json::Number(Number::from(*f as i64))
            } else {
                Number::from_f64(*f).map_or(Json::Null, Json::Number)
            }
        }
        Value::Text(s) => Json::String(s.clone()),
        Value::Null => Json::Null,
    }
}

/// A value as the canonical document stores it (floats stay floats).
fn canonical_json(v: &Value) -> Json {
    match v {
        Value::Float(f) => Number::from_f64(*f).map_or(Json::Null, Json::Number),
        other => value_to_json(other),
    }
}

// ------------------------------------------------------------- native shape

/// Registry rows a document maps on `platform`: settings held in the app's
/// own store. Secrets and OS permissions are never in it, and a list's shape
/// is per-platform, so those stay raw in `extra`.
fn mapped_rows(platform: Platform) -> impl Iterator<Item = (&'static SettingSpec, &'static str)> {
    REGISTRY.iter().filter_map(move |s| {
        let mapped = matches!(s.access, Access::Setting | Access::NotSettable) && s.kind != SettingType::List;
        if !mapped {
            return None;
        }
        s.native_keys.on(platform).map(|k| (s, k))
    })
}

/// A Windows nested object the registry addresses by dotted path
/// (`PushToTalk` for `PushToTalk.Mode`).
fn nested_parents(platform: Platform) -> Vec<&'static str> {
    if platform != Platform::Windows {
        return Vec::new();
    }
    let mut out: Vec<&'static str> = mapped_rows(platform)
        .filter_map(|(_, k)| k.split_once('.').map(|(p, _)| p))
        .collect();
    out.sort_unstable();
    out.dedup();
    out
}

/// A Linux setting stored as two keys, `modifiers+key`.
fn composite(platform: Platform, native: &'static str) -> Option<(&'static str, &'static str)> {
    if platform == Platform::Linux {
        native.split_once('+')
    } else {
        None
    }
}

/// The flat view of a native settings object: a Windows nested object the
/// registry addresses is spread into `Parent.member` entries. An empty or
/// non-object parent stays as it is, under its own key.
fn flatten(platform: Platform, native: &Map<String, Json>) -> Vec<(String, Json)> {
    let parents = nested_parents(platform);
    let mut out = Vec::new();
    for (k, v) in native {
        match v {
            Json::Object(o) if !o.is_empty() && parents.contains(&k.as_str()) => {
                for (m, mv) in o {
                    out.push((format!("{k}.{m}"), mv.clone()));
                }
            }
            _ => out.push((k.clone(), v.clone())),
        }
    }
    out
}

/// Build a document from a native settings object (the app's legacy
/// `settings.json`, parsed). Every key ends up in `values` or `extra`.
pub fn from_native(platform: Platform, native: &Map<String, Json>) -> (SettingsDocument, Vec<Issue>) {
    let mut doc = SettingsDocument::new(platform);
    let mut issues = Vec::new();
    let mut rest: Vec<(String, Json)> = flatten(platform, native);

    // Linux two-key shortcuts: join `modifiers` + "+" + `key` when both are
    // text and the modifiers hold no '+', so splitting at the first '+' gives
    // both back exactly. Anything else stays raw in `extra`.
    for (spec, native_key) in mapped_rows(platform) {
        let Some((mods_key, key_key)) = composite(platform, native_key) else {
            continue;
        };
        let mods = rest.iter().position(|(k, _)| k == mods_key);
        let key = rest.iter().position(|(k, _)| k == key_key);
        let (Some(mi), Some(ki)) = (mods, key) else { continue };
        let (Some((_, Json::String(m))), Some((_, Json::String(kv)))) = (rest.get(mi), rest.get(ki)) else {
            continue;
        };
        if m.contains('+') {
            continue;
        }
        let joined = Value::Text(format!("{m}+{kv}"));
        if let Ok(v) = to_canonical(platform, spec.key, &joined) {
            doc.values.insert(spec.key.to_string(), v);
            let (hi, lo) = if mi > ki { (mi, ki) } else { (ki, mi) };
            rest.remove(hi);
            rest.remove(lo);
        }
    }

    for (k, raw) in rest {
        let spec = mapped_rows(platform)
            .find(|(_, n)| *n == k && composite(platform, n).is_none())
            .map(|(s, _)| s);
        let Some(spec) = spec else {
            doc.extra.insert(k, raw);
            continue;
        };
        // A native null for a setting that must hold a value is how a typed
        // store (Windows `bool?`) says "unset": keep it raw, no issue.
        if raw.is_null() && !spec.nullable {
            doc.extra.insert(k, raw);
            continue;
        }
        let canonical = json_to_value(&raw).ok_or_else(|| SettingError::WrongType {
            key: spec.key.to_string(),
            expected: spec.kind,
        });
        match canonical.and_then(|v| to_canonical(platform, spec.key, &v)) {
            Ok(v) => {
                doc.values.insert(spec.key.to_string(), v);
            }
            Err(e) => {
                issues.push(issue(&k, format!("kept as stored: {e}")));
                doc.extra.insert(k, raw);
            }
        }
    }
    (doc, issues)
}

/// The native settings object the app's reader expects: `values` in the
/// platform's own spelling, then `extra` exactly as stored. Values the
/// platform cannot spell (a hand-edited document) are left out and reported.
pub fn to_native(doc: &SettingsDocument) -> (Map<String, Json>, Vec<Issue>) {
    let platform = doc.platform;
    let mut issues = Vec::new();
    let mut flat: Vec<(String, Json)> = doc.extra.iter().map(|(k, v)| (k.clone(), v.clone())).collect();
    let set = |flat: &mut Vec<(String, Json)>, k: &str, v: Json| {
        flat.retain(|(fk, _)| fk != k);
        flat.push((k.to_string(), v));
    };
    for (key, value) in &doc.values {
        let Some(spec) = find(key) else { continue };
        let Some(native_key) = mapped_rows(platform).find(|(s, _)| s.key == spec.key).map(|(_, n)| n) else {
            continue;
        };
        let native = match crate::to_native(platform, key, value) {
            Ok(v) => v,
            Err(e) => {
                issues.push(issue(native_key, format!("left out: {e}")));
                continue;
            }
        };
        match (composite(platform, native_key), &native) {
            (Some((mods_key, key_key)), Value::Text(t)) => match t.split_once('+') {
                Some((m, k)) => {
                    set(&mut flat, mods_key, Json::String(m.to_string()));
                    set(&mut flat, key_key, Json::String(k.to_string()));
                }
                None => issues.push(issue(native_key, "left out: a two-key shortcut needs modifiers+key")),
            },
            (Some(_), _) => issues.push(issue(native_key, "left out: a two-key shortcut needs text")),
            (None, _) => set(&mut flat, native_key, value_to_json(&native)),
        }
    }

    // Re-nest Windows dotted paths under their parent object.
    let parents = nested_parents(platform);
    let mut out = Map::new();
    let mut nested: BTreeMap<&str, Map<String, Json>> = BTreeMap::new();
    for (k, v) in flat {
        let parent = k
            .split_once('.')
            .and_then(|(p, m)| parents.iter().find(|x| **x == p).map(|x| (*x, m.to_string())));
        match parent {
            Some((p, m)) => {
                nested.entry(p).or_default().insert(m, v);
            }
            None => {
                out.insert(k, v);
            }
        }
    }
    for (p, members) in nested {
        // Members win over a raw non-object parent (only a hand-edited or
        // patched document has both).
        out.insert(p.to_string(), Json::Object(members));
    }
    (out, issues)
}

// ------------------------------------------------------------ serialisation

/// The document as JSON text (pretty, stable key order).
pub fn to_json(doc: &SettingsDocument) -> String {
    let mut values = doc.unknown_values.clone();
    for (k, v) in &doc.values {
        values.insert(k.clone(), canonical_json(v));
    }
    let mut root = Map::new();
    root.insert("schemaVersion".into(), Json::Number(Number::from(doc.schema_version)));
    root.insert("platform".into(), Json::String(doc.platform.as_str().into()));
    root.insert("values".into(), Json::Object(values));
    root.insert("extra".into(), Json::Object(doc.extra.clone()));
    root.insert(
        "legacyFingerprint".into(),
        doc.legacy_fingerprint.clone().map_or(Json::Null, Json::String),
    );
    if !doc.legacy_history.is_empty() {
        root.insert(
            "legacyHistory".into(),
            Json::Array(doc.legacy_history.iter().cloned().map(Json::String).collect()),
        );
    }
    serde_json::to_string_pretty(&Json::Object(root)).unwrap_or_default()
}

fn platform_from_str(s: &str) -> Option<Platform> {
    Platform::ALL.into_iter().find(|p| p.as_str() == s)
}

/// Forward migrations, one per schema step: `MIGRATIONS[n]` turns a schema
/// `n` document into schema `n + 1`. Schema 1 is the first, so the list is
/// empty today; a future schema adds its step here and bumps
/// [`SCHEMA_VERSION`], and every older document still loads.
type Migration = fn(Map<String, Json>) -> Result<Map<String, Json>, DocumentError>;
const MIGRATIONS: &[(u32, Migration)] = &[];

fn migrate(mut root: Map<String, Json>, mut version: u32) -> Result<Map<String, Json>, DocumentError> {
    while version < SCHEMA_VERSION {
        let step = MIGRATIONS
            .iter()
            .find(|(from, _)| *from == version)
            .map(|(_, f)| *f)
            .ok_or_else(|| invalid(format!("no migration from schema {version}")))?;
        root = step(root)?;
        version += 1;
    }
    Ok(root)
}

/// Read a document from its JSON text, migrating an older schema forward.
/// A `values` entry the registry does not know (a newer build's setting) or
/// refuses is moved to `extra` under its canonical key, never dropped.
pub fn parse(text: &str) -> Result<SettingsDocument, DocumentError> {
    let root: Json = serde_json::from_str(text).map_err(|e| invalid(e.to_string()))?;
    let Json::Object(root) = root else {
        return Err(invalid("not a JSON object"));
    };
    let version = root
        .get("schemaVersion")
        .and_then(Json::as_u64)
        .and_then(|v| u32::try_from(v).ok())
        .ok_or_else(|| invalid("schemaVersion is missing"))?;
    if version == 0 {
        return Err(invalid("schemaVersion 0"));
    }
    if version > SCHEMA_VERSION {
        return Err(DocumentError::NewerSchema {
            found: version,
            supported: SCHEMA_VERSION,
        });
    }
    let root = migrate(root, version)?;
    let platform = root
        .get("platform")
        .and_then(Json::as_str)
        .and_then(platform_from_str)
        .ok_or_else(|| invalid("platform is missing"))?;
    let mut doc = SettingsDocument::new(platform);
    if let Some(Json::Object(extra)) = root.get("extra") {
        doc.extra = extra.clone();
    }
    if let Some(Json::Object(values)) = root.get("values") {
        for (k, raw) in values {
            let accepted = mapped_rows(platform)
                .find(|(s, _)| s.key == k)
                .and_then(|_| json_to_value(raw))
                .filter(|v| crate::to_native(platform, k, v).is_ok())
                .and_then(|v| crate::validate(k, &v).ok());
            match accepted {
                Some(v) => {
                    doc.values.insert(k.clone(), v);
                }
                None => {
                    doc.unknown_values.insert(k.clone(), raw.clone());
                }
            }
        }
    }
    doc.legacy_fingerprint = root
        .get("legacyFingerprint")
        .and_then(Json::as_str)
        .map(str::to_string);
    if let Some(Json::Array(history)) = root.get("legacyHistory") {
        doc.legacy_history = history
            .iter()
            .filter_map(Json::as_str)
            .take(HISTORY)
            .map(str::to_string)
            .collect();
    }
    Ok(doc)
}

// --------------------------------------------------------------- read/write

/// The effective value of `key`: the stored canonical value, else the
/// registry's default on the document's platform.
pub fn get(doc: &SettingsDocument, key: &str) -> Result<Value, SettingError> {
    let spec = find(key).ok_or_else(|| SettingError::UnknownKey { key: key.to_string() })?;
    let default = spec.defaults.on(doc.platform).ok_or(SettingError::NotOnPlatform {
        key: key.to_string(),
        platform: doc.platform,
    })?;
    Ok(doc.values.get(key).cloned().unwrap_or_else(|| default.to_value()))
}

/// Validate-on-write: set `key` to `value` (canonical form) or refuse it with
/// the registry's error. A refused value leaves the document unchanged. A
/// value that replaces one kept raw in `extra` removes that raw copy.
pub fn patch(doc: &SettingsDocument, key: &str, value: &Value) -> Result<SettingsDocument, SettingError> {
    let spec = find(key).ok_or_else(|| SettingError::UnknownKey { key: key.to_string() })?;
    let native_key = mapped_rows(doc.platform)
        .find(|(s, _)| s.key == spec.key)
        .map(|(_, n)| n)
        .ok_or(SettingError::NotOnPlatform {
            key: key.to_string(),
            platform: doc.platform,
        })?;
    // Refuse what the platform cannot spell, too.
    crate::to_native(doc.platform, key, value)?;
    let v = crate::validate(key, value)?;
    let mut out = doc.clone();
    match composite(doc.platform, native_key) {
        Some((m, k)) => {
            out.extra.remove(m);
            out.extra.remove(k);
        }
        None => {
            out.extra.remove(native_key);
        }
    }
    out.values.insert(key.to_string(), v);
    Ok(out)
}

// -------------------------------------------------------------- salvage

fn skip_ws(s: &str, mut i: usize) -> usize {
    let b = s.as_bytes();
    while b.get(i).is_some_and(u8::is_ascii_whitespace) {
        i += 1;
    }
    i
}

/// One JSON value starting at byte `i` (after whitespace), and the index just
/// past it.
fn one_value(s: &str, i: usize) -> Option<(Json, usize)> {
    let start = skip_ws(s, i);
    let tail = s.get(start..)?;
    let mut stream = serde_json::Deserializer::from_str(tail).into_iter::<Json>();
    let v = stream.next()?.ok()?;
    Some((v, start + stream.byte_offset()))
}

/// The top-level members of a damaged JSON object, read in order until the
/// first one that does not parse. A torn write damages the END of the file,
/// so reading stops there rather than guessing where a later member starts
/// (resynchronising inside a damaged middle could take a string's contents
/// for a key). A value of the wrong type is valid JSON and does not stop it. A member counts only when a `,` or `}`
/// follows it, so a number cut short by a torn write (`"x": 12` from `123`)
/// is not taken. `None` when the text is not the start of an object.
pub fn salvage(text: &str) -> Option<Map<String, Json>> {
    let text = text.strip_prefix('\u{feff}').unwrap_or(text);
    let mut i = skip_ws(text, 0);
    if text.as_bytes().get(i) != Some(&b'{') {
        return None;
    }
    i += 1;
    let mut out = Map::new();
    loop {
        i = skip_ws(text, i);
        if text.as_bytes().get(i) == Some(&b'}') {
            break;
        }
        let Some((Json::String(key), after_key)) = one_value(text, i) else { break };
        let colon = skip_ws(text, after_key);
        if text.as_bytes().get(colon) != Some(&b':') {
            break;
        }
        let Some((value, after_value)) = one_value(text, colon + 1) else { break };
        let next = skip_ws(text, after_value);
        match text.as_bytes().get(next) {
            Some(b',') => {
                out.insert(key, value);
                i = next + 1;
            }
            Some(b'}') => {
                out.insert(key, value);
                break;
            }
            _ => break,
        }
    }
    Some(out)
}

fn parse_object(text: &str) -> Option<Map<String, Json>> {
    let text = text.strip_prefix('\u{feff}').unwrap_or(text);
    match serde_json::from_str::<Json>(text) {
        Ok(Json::Object(o)) => Some(o),
        _ => None,
    }
}

/// Where [`load`] took the settings from.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum LoadSource {
    /// No file: a fresh install.
    Fresh,
    /// The canonical document.
    Canonical,
    /// The legacy file, first launch of this build (no usable document).
    LegacyMigrated,
    /// The legacy file, because an older build changed it after the document
    /// was written (the fingerprints differ).
    LegacyChanged,
    /// The legacy file was damaged; the previous-good legacy backup was read.
    LegacyBackup,
    /// The legacy file was damaged; its readable members were kept.
    LegacySalvaged,
    /// A legacy file exists but nothing in it could be read.
    Unreadable,
}

impl LoadSource {
    pub fn as_str(self) -> &'static str {
        match self {
            LoadSource::Fresh => "fresh",
            LoadSource::Canonical => "canonical",
            LoadSource::LegacyMigrated => "legacyMigrated",
            LoadSource::LegacyChanged => "legacyChanged",
            LoadSource::LegacyBackup => "legacyBackup",
            LoadSource::LegacySalvaged => "legacySalvaged",
            LoadSource::Unreadable => "unreadable",
        }
    }
}

/// What the app does after [`load`].
#[derive(Debug, Clone, PartialEq)]
pub struct LoadOutcome {
    pub source: LoadSource,
    pub document: SettingsDocument,
    /// The native settings object the app's reader expects.
    pub native: Map<String, Json>,
    /// The canonical document file should be (re)written with `document`.
    pub write_canonical: bool,
    /// The legacy file is missing or damaged: the app should rewrite it from
    /// the loaded settings (its normal save), so an older build finds them.
    pub rewrite_legacy: bool,
    pub issues: Vec<Issue>,
}

/// Decide which file to read and return the settings in both forms.
///
/// `canonical_text` is the document file, `legacy_text` the legacy
/// `settings.json`, `legacy_backup_text` its previous-good copy (Windows
/// `settings.json.bak`; `None` where there is none). Order:
///
/// 1. the document, when it parses for `platform` and the legacy file is
///    absent, unreadable, or still the one written with it (fingerprint);
/// 2. the legacy file, when it parses (first launch, or an older build
///    changed it since: then the legacy file wins);
/// 3. the legacy backup, when it parses;
/// 4. the readable members of the damaged legacy file;
/// 5. nothing: [`LoadSource::Unreadable`] when a legacy file exists, else
///    [`LoadSource::Fresh`].
pub fn load(
    platform: Platform,
    canonical_text: Option<&str>,
    legacy_text: Option<&str>,
    legacy_backup_text: Option<&str>,
) -> LoadOutcome {
    let mut issues = Vec::new();
    let doc = canonical_text.and_then(|t| match parse(t) {
        Ok(d) if d.platform == platform => Some(d),
        Ok(d) => {
            issues.push(issue("", format!("canonical document is for {}, ignored", d.platform.as_str())));
            None
        }
        Err(e) => {
            issues.push(issue("", format!("canonical document ignored: {e}")));
            None
        }
    });
    let legacy = legacy_text.map(|t| (t, parse_object(t)));
    let done = |source: LoadSource, mut document: SettingsDocument, mut issues: Vec<Issue>, fp: Option<String>| {
        if source != LoadSource::Canonical {
            document.legacy_fingerprint = fp;
        }
        // A document built from the legacy file has seen the backup that sits next
        // to it: that backup is older, never newer, than the document.
        if matches!(source, LoadSource::LegacyMigrated | LoadSource::LegacyChanged) {
            if let Some(b) = legacy_backup_text {
                let bf = fingerprint(b);
                if document.legacy_fingerprint.as_deref() != Some(bf.as_str()) {
                    document.legacy_history = vec![bf];
                }
            }
        }
        let (native, more) = to_native(&document);
        issues.extend(more);
        let (write_canonical, rewrite_legacy) = match source {
            LoadSource::Fresh | LoadSource::Unreadable => (false, false),
            LoadSource::Canonical => (false, !legacy_ok(legacy_text)),
            LoadSource::LegacyMigrated | LoadSource::LegacyChanged => (true, false),
            LoadSource::LegacyBackup | LoadSource::LegacySalvaged => (true, true),
        };
        LoadOutcome {
            source,
            native,
            write_canonical,
            rewrite_legacy,
            document,
            issues,
        }
    };

    if let Some(doc) = doc {
        // A value the document holds for a setting this build knows, but that this
        // build refuses (a hand edit, or a value only a newer build offers), cannot
        // reach the native view. The legacy file holds it as the app stored it, so a
        // readable legacy file wins then.
        let refused = refused_known_values(&doc);
        // With no readable legacy file, a legacy backup the document has never seen
        // was written by another (older) build after the document: it is newer.
        let backup_newer = legacy.as_ref().is_none_or(|(_, obj)| obj.is_none())
            && legacy_backup_text.is_some_and(|b| {
                let fp = fingerprint(b);
                parse_object(b).is_some()
                    && doc.legacy_fingerprint.as_deref() != Some(fp.as_str())
                    && !doc.legacy_history.contains(&fp)
            });
        match &legacy {
            _ if backup_newer => {
                issues.push(issue(
                    "",
                    "legacy settings file is missing or damaged and its backup is newer than the canonical document; read the backup",
                ));
                let obj = legacy_backup_text.and_then(parse_object).unwrap_or_default();
                let (mut d, more) = from_native(platform, &obj);
                issues.extend(more);
                carry_unknown_canonical(&doc, &mut d);
                return done(LoadSource::LegacyBackup, d, issues, None);
            }
            None => return done(LoadSource::Canonical, doc, issues, None),
            Some((t, _)) if !refused && doc.legacy_fingerprint.as_deref() == Some(fingerprint(t).as_str()) => {
                return done(LoadSource::Canonical, doc, issues, None)
            }
            Some((_, None)) => {
                issues.push(issue("", "legacy settings file is damaged; read the canonical document"));
                return done(LoadSource::Canonical, doc, issues, None);
            }
            Some((t, Some(obj))) => {
                issues.push(issue(
                    "",
                    if refused {
                        "canonical document holds values this build refuses; read the legacy settings file"
                    } else {
                        "legacy settings file changed since the canonical document was written; read it"
                    },
                ));
                let (mut fresh, more) = from_native(platform, obj);
                issues.extend(more);
                // Canonical keys this build does not know (a newer build's)
                // cannot be in the legacy file: keep them.
                carry_unknown_canonical(&doc, &mut fresh);
                return done(LoadSource::LegacyChanged, fresh, issues, Some(fingerprint(t)));
            }
        }
    }
    match &legacy {
        Some((t, Some(obj))) => {
            let (d, more) = from_native(platform, obj);
            issues.extend(more);
            done(LoadSource::LegacyMigrated, d, issues, Some(fingerprint(t)))
        }
        Some((t, None)) => {
            if let Some(obj) = legacy_backup_text.and_then(parse_object) {
                issues.push(issue("", "legacy settings file is damaged; read its backup"));
                let (d, more) = from_native(platform, &obj);
                issues.extend(more);
                return done(LoadSource::LegacyBackup, d, issues, None);
            }
            match salvage(t) {
                Some(obj) if !obj.is_empty() => {
                    issues.push(issue(
                        "",
                        format!("legacy settings file is damaged; kept its {} readable entries", obj.len()),
                    ));
                    let (d, more) = from_native(platform, &obj);
                    issues.extend(more);
                    done(LoadSource::LegacySalvaged, d, issues, None)
                }
                _ => {
                    issues.push(issue("", "legacy settings file is unreadable"));
                    done(LoadSource::Unreadable, SettingsDocument::new(platform), issues, None)
                }
            }
        }
        None => match legacy_backup_text.and_then(parse_object) {
            Some(obj) => {
                issues.push(issue("", "legacy settings file is missing; read its backup"));
                let (d, more) = from_native(platform, &obj);
                issues.extend(more);
                done(LoadSource::LegacyBackup, d, issues, None)
            }
            None => done(LoadSource::Fresh, SettingsDocument::new(platform), issues, None),
        },
    }
}

/// True when the document holds a value, for a setting this build maps on its
/// platform, that this build refused when it parsed the document.
fn refused_known_values(doc: &SettingsDocument) -> bool {
    doc.unknown_values
        .keys()
        .any(|k| mapped_rows(doc.platform).any(|(s, _)| s.key == k))
}

fn legacy_ok(legacy_text: Option<&str>) -> bool {
    legacy_text.and_then(parse_object).is_some()
}

fn carry_unknown_canonical(previous: &SettingsDocument, into: &mut SettingsDocument) {
    if previous.platform != into.platform {
        return;
    }
    for (k, v) in &previous.unknown_values {
        if !into.values.contains_key(k) && !into.unknown_values.contains_key(k) {
            into.unknown_values.insert(k.clone(), v.clone());
        }
    }
}

/// The document to write next to a legacy file the app has just written.
///
/// `legacy_text` is exactly the text written to the legacy file (the
/// fingerprint is taken over it). `previous` is the document loaded or last
/// written: when `carry_unknown` is true, every `extra` entry whose native
/// key is absent from the new legacy text is kept (a typed store such as
/// Windows `SettingsData` drops keys it has no property for, and the document
/// must not lose them). An untyped store (Linux) passes `false`: its legacy
/// text already holds every key, and a key it removed must stay removed.
pub fn for_save(
    platform: Platform,
    legacy_text: &str,
    previous: Option<&SettingsDocument>,
    carry_unknown: bool,
) -> Result<(SettingsDocument, Vec<Issue>), DocumentError> {
    let obj = parse_object(legacy_text).ok_or_else(|| invalid("legacy text is not a JSON object"))?;
    let (mut doc, issues) = from_native(platform, &obj);
    if let Some(prev) = previous.filter(|p| p.platform == platform) {
        carry_unknown_canonical(prev, &mut doc);
        if carry_unknown {
            let present: Vec<String> = flatten(platform, &obj).into_iter().map(|(k, _)| k).collect();
            let parents = nested_parents(platform);
            for (k, v) in &prev.extra {
                if present.contains(k) || doc.extra.contains_key(k) {
                    continue;
                }
                // A nested member is carried only into a parent object the
                // new text still has; a parent that is now null stays null.
                let nested_parent = k
                    .split_once('.')
                    .map(|(p, _)| p)
                    .filter(|p| parents.contains(p));
                let carry = match nested_parent {
                    Some(p) => matches!(obj.get(p), Some(Json::Object(o)) if !o.is_empty()),
                    None => true,
                };
                if carry {
                    doc.extra.insert(k.clone(), v.clone());
                }
            }
        }
    }
    let fp = fingerprint(legacy_text);
    if let Some(prev) = previous.filter(|p| p.platform == platform) {
        let mut history: Vec<String> = prev.legacy_fingerprint.iter().cloned().collect();
        history.extend(prev.legacy_history.iter().cloned());
        history.retain(|h| *h != fp);
        history.dedup();
        history.truncate(HISTORY);
        doc.legacy_history = history;
    }
    doc.legacy_fingerprint = Some(fp);
    Ok((doc, issues))
}


#[cfg(test)]
#[path = "document_tests.rs"]
mod tests;
