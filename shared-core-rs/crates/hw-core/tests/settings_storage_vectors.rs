//! Conformance-vector test for settings storage on the shared contract
//! (Rust-unification piece 5).
//!
//! `shared-conformance/settings-storage-vectors.json` pins what
//! `settings_storage_load`, `settings_storage_save`, `settings_document_patch`
//! and `settings_document_get` answer for real-shaped Windows and Linux
//! settings files. The .NET harness (`HyperWhisper.SettingsContract.Tests`)
//! and the Windows SmokeTests replay the same file through the bindings.
//!
//! To regenerate the `expect` blocks after a deliberate change:
//! `HW_REGEN_SETTINGS_STORAGE_VECTORS=1 cargo test -p hw-core --test settings_storage_vectors`,
//! then review the diff by hand. The inputs are never rewritten.

use std::path::PathBuf;

use hyperwhisper_core::ffi_settings::{HwSettingPlatform, HwSettingValue};
use hyperwhisper_core::ffi_settings_document::{
    settings_document_get, settings_document_patch, settings_storage_load, settings_storage_save,
    HwSettingsDocumentError, HwSettingsLoadSource,
};
use serde_json::{json, Value};

fn vectors_path() -> PathBuf {
    PathBuf::from(env!("CARGO_MANIFEST_DIR")).join("../../../shared-conformance/settings-storage-vectors.json")
}

fn platform(v: &Value) -> HwSettingPlatform {
    match v.as_str() {
        Some("windows") => HwSettingPlatform::Windows,
        Some("linux") => HwSettingPlatform::Linux,
        Some("macos") => HwSettingPlatform::Macos,
        other => panic!("bad platform {other:?}"),
    }
}

fn text(v: &Value) -> Option<String> {
    v.as_str().map(str::to_string)
}

fn source_name(s: HwSettingsLoadSource) -> &'static str {
    match s {
        HwSettingsLoadSource::Fresh => "fresh",
        HwSettingsLoadSource::Canonical => "canonical",
        HwSettingsLoadSource::LegacyMigrated => "legacyMigrated",
        HwSettingsLoadSource::LegacyChanged => "legacyChanged",
        HwSettingsLoadSource::LegacyBackup => "legacyBackup",
        HwSettingsLoadSource::LegacySalvaged => "legacySalvaged",
        HwSettingsLoadSource::Unreadable => "unreadable",
    }
}

fn error_json(e: &HwSettingsDocumentError) -> Value {
    match e {
        HwSettingsDocumentError::Invalid { .. } => json!({"kind": "invalid"}),
        HwSettingsDocumentError::NewerSchema { found, supported } => {
            json!({"kind": "newerSchema", "found": found, "supported": supported})
        }
        HwSettingsDocumentError::UnknownKey { key } => json!({"kind": "unknownKey", "key": key}),
        HwSettingsDocumentError::NotOnPlatform { key, .. } => json!({"kind": "notOnPlatform", "key": key}),
        HwSettingsDocumentError::WrongType { key, .. } => json!({"kind": "wrongType", "key": key}),
        HwSettingsDocumentError::OutOfRange { key, .. } => json!({"kind": "outOfRange", "key": key}),
        HwSettingsDocumentError::NotAllowed { key, allowed } => {
            json!({"kind": "notAllowed", "key": key, "allowed": allowed})
        }
        HwSettingsDocumentError::NullNotAllowed { key } => json!({"kind": "nullNotAllowed", "key": key}),
    }
}

/// A JSON case value as a setting value: a whole number is an int.
fn value_of(v: &Value) -> HwSettingValue {
    match v {
        Value::Null => HwSettingValue::Null,
        Value::Bool(b) => HwSettingValue::Bool { v: *b },
        Value::Number(n) => match n.as_i64() {
            Some(i) => HwSettingValue::Int { v: i },
            None => HwSettingValue::Float {
                v: n.as_f64().unwrap_or(f64::NAN),
            },
        },
        Value::String(s) => HwSettingValue::Text { v: s.clone() },
        other => panic!("bad case value {other}"),
    }
}

fn value_json(v: &HwSettingValue) -> Value {
    match v {
        HwSettingValue::Bool { v } => json!(v),
        HwSettingValue::Int { v } => json!({"int": v}),
        HwSettingValue::Float { v } => json!({"float": v}),
        HwSettingValue::Text { v } => json!(v),
        HwSettingValue::Null => Value::Null,
    }
}

fn parse(t: &str) -> Value {
    serde_json::from_str(t).expect("valid JSON from the core")
}

fn run_load(case: &Value) -> Value {
    let out = settings_storage_load(
        platform(&case["platform"]),
        text(&case["canonicalText"]),
        text(&case["legacyText"]),
        text(&case["legacyBackupText"]),
    );
    let mut issue_keys: Vec<String> = out.issues.iter().map(|i| i.key.clone()).collect();
    issue_keys.sort();
    json!({
        "source": source_name(out.source),
        "writeCanonical": out.write_canonical,
        "rewriteLegacy": out.rewrite_legacy,
        "document": parse(&out.document_json),
        "native": parse(&out.native_json),
        "issueKeys": issue_keys,
    })
}

fn run_save(case: &Value) -> Value {
    match settings_storage_save(
        platform(&case["platform"]),
        text(&case["legacyText"]).expect("legacyText"),
        text(&case["previousDocument"]),
        case["carryUnknown"].as_bool().expect("carryUnknown"),
    ) {
        Ok(s) => json!({"document": parse(&s.document_json)}),
        Err(e) => json!({"error": error_json(&e)}),
    }
}

fn run_patch(case: &Value) -> Value {
    let document = text(&case["document"]).expect("document");
    let key = case["key"].as_str().expect("key").to_string();
    match settings_document_patch(document, key, value_of(&case["value"])) {
        Ok(d) => json!({"document": parse(&d)}),
        Err(e) => json!({"error": error_json(&e)}),
    }
}

fn run_get(case: &Value) -> Value {
    let document = text(&case["document"]).expect("document");
    let key = case["key"].as_str().expect("key").to_string();
    match settings_document_get(document, key) {
        Ok(v) => json!({"value": value_json(&v)}),
        Err(e) => json!({"error": error_json(&e)}),
    }
}

/// JSON equality where numbers compare by value (`10` == `10.0`).
fn same(a: &Value, b: &Value) -> bool {
    match (a, b) {
        (Value::Number(x), Value::Number(y)) => x.as_f64() == y.as_f64(),
        (Value::Array(x), Value::Array(y)) => x.len() == y.len() && x.iter().zip(y).all(|(p, q)| same(p, q)),
        (Value::Object(x), Value::Object(y)) => {
            x.len() == y.len() && x.iter().all(|(k, v)| y.get(k).is_some_and(|w| same(v, w)))
        }
        _ => a == b,
    }
}

#[test]
fn settings_storage_vectors() {
    let path = vectors_path();
    let raw = std::fs::read_to_string(&path).expect("read vectors");
    let mut file: Value = serde_json::from_str(&raw).expect("parse vectors");
    let regen = std::env::var("HW_REGEN_SETTINGS_STORAGE_VECTORS").is_ok();
    let mut failures = Vec::new();
    type Runner = fn(&Value) -> Value;
    let blocks: [(&str, Runner); 4] = [("load", run_load), ("save", run_save), ("patch", run_patch), ("get", run_get)];
    let mut count = 0;
    for (block, run) in blocks {
        let cases = file[block].as_array_mut().expect("case block");
        assert!(!cases.is_empty(), "{block} has no cases");
        for case in cases {
            count += 1;
            let actual = run(case);
            if regen {
                case["expect"] = actual;
            } else if !same(&case["expect"], &actual) {
                failures.push(format!(
                    "{block} '{}':\n  expected {}\n  actual   {}",
                    case["name"].as_str().unwrap_or("?"),
                    case["expect"],
                    actual
                ));
            }
        }
    }
    if regen {
        std::fs::write(&path, serde_json::to_string_pretty(&file).expect("serialize") + "\n").expect("write vectors");
        return;
    }
    assert!(count >= 40, "only {count} cases");
    assert!(failures.is_empty(), "{} failing cases:\n{}", failures.len(), failures.join("\n"));
}

/// The rollback promise: a legacy file is never needed from the document,
/// and the document of every load case turns back into the same native view.
#[test]
fn native_view_round_trips_through_save() {
    let raw = std::fs::read_to_string(vectors_path()).expect("read vectors");
    let file: Value = serde_json::from_str(&raw).expect("parse vectors");
    for case in file["load"].as_array().expect("load") {
        let p = platform(&case["platform"]);
        let first = settings_storage_load(
            p,
            text(&case["canonicalText"]),
            text(&case["legacyText"]),
            text(&case["legacyBackupText"]),
        );
        // Save the native view as the app would, then load the pair back.
        let legacy = first.native_json.clone();
        let saved = settings_storage_save(p, legacy.clone(), Some(first.document_json.clone()), false)
            .expect("native view is an object");
        let again = settings_storage_load(p, Some(saved.document_json), Some(legacy), None);
        assert_eq!(source_name(again.source), "canonical", "{}", case["name"]);
        assert!(
            same(&parse(&first.native_json), &parse(&again.native_json)),
            "{}: native view changed on a save/load round trip\n  before {}\n  after  {}",
            case["name"],
            first.native_json,
            again.native_json
        );
    }
}
