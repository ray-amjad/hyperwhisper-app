//! Replays `shared-conformance/dictation-flow-vectors.json` through the FFI
//! surface (`hyperwhisper_core::ffi_dictation`), the same calls the Swift,
//! .NET and Windows SmokeTests replays make.

use hyperwhisper_core::ffi_dictation::*;
use serde_json::Value;
use std::path::PathBuf;

fn vectors() -> Value {
    let path = PathBuf::from(env!("CARGO_MANIFEST_DIR"))
        .join("../../../shared-conformance/dictation-flow-vectors.json");
    serde_json::from_str(&std::fs::read_to_string(&path).expect("read vectors"))
        .expect("parse vectors")
}

fn merged(base: &Value, over: Option<&Value>) -> Value {
    let mut out = base.clone();
    if let (Some(map), Some(Value::Object(extra))) = (out.as_object_mut(), over) {
        for (key, value) in extra {
            map.insert(key.clone(), value.clone());
        }
    }
    out
}

fn config(value: &Value) -> HwDictationConfig {
    HwDictationConfig {
        streaming_enabled: value["streaming_enabled"].as_bool().unwrap(),
        sound_effects: value["sound_effects"].as_bool().unwrap(),
        min_recording_ms: value["min_recording_ms"].as_u64().unwrap(),
        post_process: value["post_process"].as_bool().unwrap(),
        insert_text: value["insert_text"].as_bool().unwrap(),
        speech_check: value["speech_check"].as_bool().unwrap(),
    }
}

fn state(value: &Value) -> HwDictationState {
    HwDictationState {
        phase: dictation_phase_from_wire(value["phase"].as_str().unwrap().to_string())
            .expect("phase"),
        kind: match value["kind"].as_str().unwrap() {
            "batch" => HwDictationKind::Batch,
            "streaming" => HwDictationKind::Streaming,
            other => panic!("kind {other}"),
        },
        toggle_held: value["toggle_held"].as_bool().unwrap(),
        stream_lost: value["stream_lost"].as_bool().unwrap(),
        stop_pending: value["stop_pending"].as_bool().unwrap(),
        cancel_requested: value["cancel_requested"].as_bool().unwrap(),
        recording_started_ms: value["recording_started_ms"].as_u64(),
        post_process: value["post_process"].as_bool().unwrap(),
        insert_text: value["insert_text"].as_bool().unwrap(),
        speech_check: value["speech_check"].as_bool().unwrap(),
    }
}

#[test]
fn dictation_flow_vectors() {
    let doc = vectors();
    let defaults = &doc["defaults"];
    let cases = doc["cases"].as_array().unwrap();
    assert!(cases.len() >= 50, "vector file lost cases");
    assert_eq!(
        dictation_initial_state(),
        state(&defaults["initial"]),
        "defaults.initial matches dictation_initial_state()"
    );
    assert_eq!(dictation_default_config(), config(&defaults["config"]));

    for case in cases {
        let name = case["name"].as_str().unwrap();
        let case_config = merged(&defaults["config"], case.get("config"));
        let mut current = state(&merged(&defaults["initial"], case.get("initial")));
        for (index, row) in case["steps"].as_array().unwrap().iter().enumerate() {
            let event_name = row["event"].as_str().unwrap();
            let event = dictation_event_from_wire(event_name.to_string())
                .unwrap_or_else(|| panic!("{name}: unknown event {event_name}"));
            let step_config = config(&merged(&case_config, row.get("config")));
            let now = row["now_ms"].as_u64().unwrap_or(0);
            let out = dictation_step(current, step_config, event, now);
            let effects: Vec<String> = out
                .effects
                .iter()
                .cloned()
                .map(dictation_effect_wire_name)
                .collect();
            let expected: Vec<String> = row["effects"]
                .as_array()
                .unwrap()
                .iter()
                .map(|e| e.as_str().unwrap().to_string())
                .collect();
            assert_eq!(effects, expected, "{name} step {index} ({event_name}): effects");
            assert_eq!(
                dictation_phase_wire_name(out.state.phase),
                row["phase"].as_str().unwrap(),
                "{name} step {index} ({event_name}): phase"
            );
            for (field, actual) in [
                ("toggle_held", out.state.toggle_held),
                ("stream_lost", out.state.stream_lost),
                ("stop_pending", out.state.stop_pending),
                ("cancel_requested", out.state.cancel_requested),
            ] {
                if let Some(want) = row.get(field).and_then(Value::as_bool) {
                    assert_eq!(actual, want, "{name} step {index} ({event_name}): {field}");
                }
            }
            current = out.state;
        }
    }
}

#[test]
fn every_event_and_effect_name_is_known() {
    let doc = vectors();
    for case in doc["cases"].as_array().unwrap() {
        if let Some(decision) = case.get("decision") {
            assert!(
                ["agreed", "macos", "dotnet", "linux", "new", "neither"]
                    .contains(&decision.as_str().unwrap()),
                "{}: decision",
                case["name"]
            );
        }
    }
}
