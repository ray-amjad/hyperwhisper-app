//! Conformance-vector tests for the shortcut recorder rules:
//! `shared-conformance/shortcut-rules-vectors.json`, driven through the same
//! functions the bindings export. macOS, shared-dotnet, Linux and Windows
//! replay the same file.

use std::path::PathBuf;

use hyperwhisper_core::ffi_shortcut_rules::{
    shortcut_first_conflict, shortcut_is_dedicated_key, shortcut_is_unsafe_stored,
    shortcut_verdict, HwShortcutBinding, HwShortcutChord, HwShortcutVerdict,
};
use serde_json::Value;

fn vectors() -> Value {
    let path = PathBuf::from(env!("CARGO_MANIFEST_DIR"))
        .join("../../../shared-conformance/shortcut-rules-vectors.json");
    let json = std::fs::read_to_string(&path).expect("read shortcut-rules-vectors.json");
    serde_json::from_str(&json).expect("parse shortcut-rules-vectors.json")
}

fn rows<'a>(v: &'a Value, name: &str) -> &'a Vec<Value> {
    let rows = v[name].as_array().unwrap_or_else(|| panic!("{name} rows"));
    assert!(!rows.is_empty(), "{name} has no rows");
    for row in rows {
        if name != "dedicatedKeys" {
            let decision = row["decision"].as_str().expect("decision");
            assert!(
                ["agreed", "macos", "dotnet", "neither", "new"].contains(&decision),
                "{decision}"
            );
        }
    }
    rows
}

fn chord(v: &Value) -> HwShortcutChord {
    HwShortcutChord {
        ctrl: v["ctrl"].as_bool().unwrap(),
        alt: v["alt"].as_bool().unwrap(),
        shift: v["shift"].as_bool().unwrap(),
        meta: v["meta"].as_bool().unwrap(),
        key: v["key"].as_str().unwrap().to_string(),
    }
}

fn verdict(name: &str) -> HwShortcutVerdict {
    match name {
        "accept" => HwShortcutVerdict::Accept,
        "ignore" => HwShortcutVerdict::Ignore,
        "singleModifier" => HwShortcutVerdict::SingleModifier,
        "typingKey" => HwShortcutVerdict::TypingKey,
        other => panic!("unknown verdict {other}"),
    }
}

#[test]
fn dedicated_keys() {
    let v = vectors();
    for row in rows(&v, "dedicatedKeys") {
        let key = row["key"].as_str().unwrap();
        assert_eq!(shortcut_is_dedicated_key(key.to_string()), row["dedicated"].as_bool().unwrap(), "{key}");
    }
}

#[test]
fn verdicts() {
    let v = vectors();
    for row in rows(&v, "verdicts") {
        let count = row["modifierCount"].as_u64().unwrap() as u32;
        let key = row["key"].as_str().unwrap();
        assert_eq!(
            shortcut_verdict(count, key.to_string()),
            verdict(row["verdict"].as_str().unwrap()),
            "{count} + {key:?}"
        );
    }
}

#[test]
fn unsafe_stored() {
    let v = vectors();
    for row in rows(&v, "unsafeStored") {
        let c = chord(&row["chord"]);
        assert_eq!(shortcut_is_unsafe_stored(c.clone()), row["unsafe"].as_bool().unwrap(), "{c:?}");
    }
}

#[test]
fn conflicts() {
    let v = vectors();
    for row in rows(&v, "conflicts") {
        let name = row["name"].as_str().unwrap();
        let bindings = row["bindings"]
            .as_array()
            .unwrap()
            .iter()
            .map(|b| HwShortcutBinding {
                action: b["action"].as_str().unwrap().to_string(),
                chord: (!b["chord"].is_null()).then(|| chord(&b["chord"])),
            })
            .collect();
        let got = shortcut_first_conflict(
            chord(&row["candidate"]),
            row["editing"].as_str().map(str::to_string),
            bindings,
        );
        assert_eq!(got.as_deref(), row["conflict"].as_str(), "{name}");
    }
}
