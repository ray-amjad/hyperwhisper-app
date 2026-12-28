//! Conformance-vector test for the shared settings contract (piece 4).
//!
//! `shared-conformance/settings-contract-vectors.json` pins every registry row
//! (canonical key, type, range, values and their per-platform spellings, native
//! key names and each platform's default) and a set of validation and
//! normalisation cases. This test checks the file against the functions the
//! bindings export. The Swift (`SettingsContractVectorTests.swift`), .NET
//! (`HyperWhisper.SettingsContract.Tests`) and Windows SmokeTests replays read
//! the same file and also check it against each app's real defaults.
//!
//! To regenerate the `settings` block after a deliberate registry change:
//! `HW_UPDATE_SETTINGS_VECTORS=1 cargo test -p hw-core --test settings_contract_vectors`,
//! then review the diff. The case blocks are hand-written and never rewritten.

use std::path::PathBuf;

use hyperwhisper_core::ffi_settings::{
    settings_find, settings_key_for_native, settings_registry, settings_to_canonical,
    settings_to_native, settings_validate, HwSettingAccess, HwSettingError, HwSettingPlatform,
    HwSettingSpec, HwSettingType, HwSettingValue,
};
use serde_json::{json, Map, Value};

fn vectors_path() -> PathBuf {
    PathBuf::from(env!("CARGO_MANIFEST_DIR"))
        .join("../../../shared-conformance/settings-contract-vectors.json")
}

fn to_json(v: &HwSettingValue) -> Value {
    match v {
        HwSettingValue::Bool { v } => json!(v),
        HwSettingValue::Int { v } => json!(v),
        HwSettingValue::Float { v } => json!(v),
        HwSettingValue::Text { v } => json!(v),
        HwSettingValue::Null => Value::Null,
    }
}

/// A case value: `{"bool": true}`, `{"int": 3}`, `{"float": 1.5}`,
/// `{"text": "x"}` or `null`. Typed, because JSON alone cannot tell 3 from 3.0.
fn case_value(v: &Value) -> HwSettingValue {
    if v.is_null() {
        return HwSettingValue::Null;
    }
    let (tag, inner) = v.as_object().unwrap().iter().next().unwrap();
    match tag.as_str() {
        "bool" => HwSettingValue::Bool { v: inner.as_bool().unwrap() },
        "int" => HwSettingValue::Int { v: inner.as_i64().unwrap() },
        "float" => HwSettingValue::Float { v: inner.as_f64().unwrap() },
        "text" => HwSettingValue::Text { v: inner.as_str().unwrap().to_string() },
        other => panic!("unknown value tag {other}"),
    }
}

fn case_json(v: &HwSettingValue) -> Value {
    match v {
        HwSettingValue::Bool { v } => json!({ "bool": v }),
        HwSettingValue::Int { v } => json!({ "int": v }),
        HwSettingValue::Float { v } => json!({ "float": v }),
        HwSettingValue::Text { v } => json!({ "text": v }),
        HwSettingValue::Null => Value::Null,
    }
}

fn error_code(e: &HwSettingError) -> &'static str {
    match e {
        HwSettingError::UnknownKey { .. } => "unknownKey",
        HwSettingError::NotOnPlatform { .. } => "notOnPlatform",
        HwSettingError::WrongType { .. } => "wrongType",
        HwSettingError::OutOfRange { .. } => "outOfRange",
        HwSettingError::NotAllowed { .. } => "notAllowed",
        HwSettingError::NullNotAllowed { .. } => "nullNotAllowed",
    }
}

fn platform(s: &str) -> HwSettingPlatform {
    match s {
        "macos" => HwSettingPlatform::Macos,
        "windows" => HwSettingPlatform::Windows,
        "linux" => HwSettingPlatform::Linux,
        other => panic!("unknown platform {other}"),
    }
}

fn kind(k: HwSettingType) -> &'static str {
    match k {
        HwSettingType::Bool => "bool",
        HwSettingType::Int => "int",
        HwSettingType::Float => "float",
        HwSettingType::Enum => "enum",
        HwSettingType::String => "string",
        HwSettingType::List => "list",
    }
}

fn access(a: HwSettingAccess) -> &'static str {
    match a {
        HwSettingAccess::Setting => "setting",
        HwSettingAccess::Secret => "secret",
        HwSettingAccess::OsPermission => "osPermission",
        HwSettingAccess::NotSettable => "notSettable",
    }
}

fn per_platform<T>(m: Option<T>, w: Option<T>, l: Option<T>, f: impl Fn(T) -> Value) -> Value {
    let mut o = Map::new();
    for (name, v) in [("macos", m), ("windows", w), ("linux", l)] {
        if let Some(v) = v {
            o.insert(name.to_string(), f(v));
        }
    }
    Value::Object(o)
}

fn platform_name(p: HwSettingPlatform) -> &'static str {
    match p {
        HwSettingPlatform::Macos => "macos",
        HwSettingPlatform::Windows => "windows",
        HwSettingPlatform::Linux => "linux",
    }
}

fn names(ps: &[HwSettingPlatform]) -> Vec<&'static str> {
    ps.iter().map(|p| platform_name(*p)).collect()
}

/// One registry row as the vector file holds it.
fn row(s: &HwSettingSpec) -> Value {
    let decision = if s.default_drift {
        "open: the platforms' defaults differ today and each keeps its own until decided"
    } else {
        "agreed"
    };
    json!({
        "key": s.key,
        "group": s.group,
        "type": kind(s.kind),
        "access": access(s.access),
        "nullable": s.nullable,
        "min": s.min,
        "max": s.max,
        "allowed": s.allowed.iter().map(|a| {
            let mut o = Map::new();
            o.insert("canonical".into(), json!(a.canonical));
            for (name, v) in [("macos", &a.macos), ("windows", &a.windows), ("linux", &a.linux)] {
                o.insert(name.into(), json!(v));
            }
            Value::Object(o)
        }).collect::<Vec<_>>(),
        "intEnumPlatforms": names(&s.int_enum_platforms),
        "caseInsensitiveRead": names(&s.case_insensitive_read_platforms),
        "trimmedRead": names(&s.trimmed_read_platforms),
        "readAliases": s.read_aliases.iter().map(|r| json!({
            "platform": platform_name(r.platform),
            "stored": r.stored,
            "canonical": r.canonical,
        })).collect::<Vec<_>>(),
        "nullAsFalse": names(&s.null_as_false_platforms),
        "nativeKeys": per_platform(s.macos_key.clone(), s.windows_key.clone(), s.linux_key.clone(), |k| json!(k)),
        "defaults": per_platform(s.macos_default.clone(), s.windows_default.clone(), s.linux_default.clone(), |v| to_json(&v)),
        "backup": s.backup_category.as_ref().zip(s.backup_key.as_ref()).map(|(c, k)| format!("{c}.{k}")),
        "defaultDrift": s.default_drift,
        "spellingDrift": s.spelling_drift,
        "decision": decision,
        "note": s.note,
    })
}

/// A result as a case's `expect`: `{"ok": value}` or `{"error": code}`, plus
/// the refusal's payload (`allowed`, or `min` / `max`) when it has one.
fn result_json(r: Result<HwSettingValue, HwSettingError>) -> Value {
    match r {
        Ok(v) => json!({ "ok": case_json(&v) }),
        Err(HwSettingError::NotAllowed { allowed, .. }) => {
            json!({ "error": "notAllowed", "allowed": allowed })
        }
        Err(HwSettingError::OutOfRange { min, max, .. }) => {
            json!({ "error": "outOfRange", "min": min, "max": max })
        }
        Err(e) => json!({ "error": error_code(&e) }),
    }
}

#[test]
fn settings_block_matches_the_registry() {
    let path = vectors_path();
    let text = std::fs::read_to_string(&path).expect("read vectors");
    let mut doc: Value = serde_json::from_str(&text).expect("parse vectors");
    let rows: Vec<Value> = settings_registry().iter().map(row).collect();

    if std::env::var_os("HW_UPDATE_SETTINGS_VECTORS").is_some() {
        doc["settings"] = Value::Array(rows);
        std::fs::write(&path, serde_json::to_string_pretty(&doc).unwrap() + "\n").unwrap();
        return;
    }

    let pinned = doc["settings"].as_array().expect("settings array");
    assert_eq!(pinned.len(), rows.len(), "row count");
    for (want, got) in pinned.iter().zip(&rows) {
        assert_eq!(want, got, "registry row {} drifted from the vectors", want["key"]);
    }
}

#[test]
fn every_row_is_found_by_key_and_by_native_key() {
    for s in settings_registry() {
        assert_eq!(settings_find(s.key.clone()).as_ref(), Some(&s));
        for (p, k) in [
            (HwSettingPlatform::Macos, &s.macos_key),
            (HwSettingPlatform::Windows, &s.windows_key),
            (HwSettingPlatform::Linux, &s.linux_key),
        ] {
            if let Some(k) = k {
                assert_eq!(settings_key_for_native(p, k.clone()), Some(s.key.clone()));
            }
        }
    }
    assert_eq!(settings_key_for_native(HwSettingPlatform::Macos, "nope".into()), None);
}

#[test]
fn validation_and_normalisation_cases() {
    let doc: Value =
        serde_json::from_str(&std::fs::read_to_string(vectors_path()).unwrap()).unwrap();
    let mut checked = 0;
    for c in doc["validate"].as_array().unwrap() {
        let got = result_json(settings_validate(
            c["key"].as_str().unwrap().into(),
            case_value(&c["value"]),
        ));
        assert_eq!(got, c["expect"], "validate {c}");
        checked += 1;
    }
    for (block, f) in [
        ("toNative", settings_to_native as fn(_, _, _) -> _),
        ("toCanonical", settings_to_canonical as fn(_, _, _) -> _),
    ] {
        for c in doc[block].as_array().unwrap() {
            let got = result_json(f(
                platform(c["platform"].as_str().unwrap()),
                c["key"].as_str().unwrap().into(),
                case_value(&c["value"]),
            ));
            assert_eq!(got, c["expect"], "{block} {c}");
            checked += 1;
        }
    }
    assert!(checked >= 40, "only {checked} cases");
}
