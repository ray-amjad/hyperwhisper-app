use serde_json::{json, Map, Value as Json};

use super::*;

fn obj(v: Json) -> Map<String, Json> {
    match v {
        Json::Object(o) => o,
        _ => panic!("not an object"),
    }
}

#[test]
fn fingerprint_is_stable_fnv1a() {
    // FNV-1a 64 of "" and "a": the published test values.
    assert_eq!(fingerprint(""), "fnv1a64:cbf29ce484222325");
    assert_eq!(fingerprint("a"), "fnv1a64:af63dc4c8601ec8c");
}

#[test]
fn salvage_stops_at_the_tear() {
    let got = salvage("{\"a\": true, \"b\": [1, 2], \"c\": 12").unwrap();
    assert_eq!(Json::Object(got), json!({"a": true, "b": [1, 2]}));
    let got = salvage("{\"a\": \"x\", \"b\": \"unterminated").unwrap();
    assert_eq!(Json::Object(got), json!({"a": "x"}));
    let got = salvage("  {\"a\": 1 }").unwrap();
    assert_eq!(Json::Object(got), json!({"a": 1}));
    assert_eq!(salvage("null"), None);
    assert_eq!(salvage("").map(|m| m.len()), None);
    assert_eq!(salvage("{").map(|m| m.len()), Some(0));
    // A member with no comma after it is not trusted.
    let got = salvage("{\"a\": 1 \"b\": 2}").unwrap();
    assert!(got.is_empty());
}

#[test]
fn native_null_for_a_required_setting_stays_raw_without_an_issue() {
    let (doc, issues) = from_native(Platform::Windows, &obj(json!({"LaunchMinimized": null})));
    assert!(issues.is_empty());
    assert!(doc.values.is_empty());
    assert_eq!(doc.extra.get("LaunchMinimized"), Some(&Json::Null));
    assert_eq!(get(&doc, "general.launchMinimized"), Ok(Value::Bool(false)));
}

#[test]
fn whole_floats_are_written_as_whole_numbers() {
    let (doc, _) = from_native(Platform::Linux, &obj(json!({"textOutput.clipboardRestoreDelaySeconds": 10.0})));
    assert_eq!(doc.values.get("textOutput.clipboardRestoreDelaySeconds"), Some(&Value::Float(10.0)));
    let (native, _) = to_native(&doc);
    assert_eq!(native.get("textOutput.clipboardRestoreDelaySeconds"), Some(&json!(10)));
    assert!(to_json(&doc).contains("10.0"));
}

#[test]
fn an_empty_nested_parent_round_trips() {
    let src = obj(json!({"PushToTalk": {}}));
    let (doc, _) = from_native(Platform::Windows, &src);
    assert_eq!(to_native(&doc).0, src);
}

#[test]
fn patch_into_a_null_parent_builds_the_object() {
    let (doc, _) = from_native(Platform::Windows, &obj(json!({"PushToTalk": null})));
    let doc = patch(&doc, "shortcuts.pushToTalkMode", &Value::Text("custom".into())).unwrap();
    assert_eq!(to_native(&doc).0, obj(json!({"PushToTalk": {"Mode": 2}})));
}

#[test]
fn a_document_round_trips_through_its_json() {
    let (doc, _) = from_native(
        Platform::Linux,
        &obj(json!({"themeMode": "dark", "toggleShortcutModifiers": "Control", "toggleShortcutKey": "R", "x": [1]})),
    );
    let mut doc = doc;
    doc.unknown_values.insert("future.key".into(), json!({"a": 1}));
    assert_eq!(parse(&to_json(&doc)), Ok(doc));
}

#[test]
fn newer_and_broken_documents_are_refused() {
    assert_eq!(
        parse("{\"schemaVersion\": 9, \"platform\": \"linux\"}"),
        Err(DocumentError::NewerSchema { found: 9, supported: SCHEMA_VERSION })
    );
    assert!(matches!(parse("{\"platform\": \"linux\"}"), Err(DocumentError::Invalid { .. })));
    assert!(matches!(parse("{\"schemaVersion\": 0, \"platform\": \"linux\"}"), Err(DocumentError::Invalid { .. })));
    assert!(matches!(parse("{\"schemaVersion\": 1, \"platform\": \"beos\"}"), Err(DocumentError::Invalid { .. })));
}

#[test]
fn every_mapped_linux_composite_splits_back() {
    for (spec, native) in mapped_rows(Platform::Linux) {
        if let Some((m, k)) = composite(Platform::Linux, native) {
            let src = obj(json!({m: "Control, Shift", k: "F5"}));
            let (doc, issues) = from_native(Platform::Linux, &src);
            assert!(issues.is_empty(), "{}", spec.key);
            assert_eq!(to_native(&doc).0, src, "{}", spec.key);
        }
    }
}

#[test]
fn save_remembers_earlier_legacy_fingerprints() {
    let mut prev = SettingsDocument::new(Platform::Windows);
    prev.legacy_fingerprint = Some(fingerprint("b"));
    prev.legacy_history = vec![fingerprint("a"), fingerprint("z1"), fingerprint("z2")];
    let (doc, _) = for_save(Platform::Windows, "{}", Some(&prev), true).unwrap();
    assert_eq!(doc.legacy_fingerprint, Some(fingerprint("{}")));
    assert_eq!(doc.legacy_history, vec![fingerprint("b"), fingerprint("a"), fingerprint("z1")]);
    assert_eq!(parse(&to_json(&doc)).unwrap().legacy_history, doc.legacy_history);
}
