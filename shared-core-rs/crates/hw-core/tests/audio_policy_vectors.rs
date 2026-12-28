//! Conformance-vector tests for the two shared audio policies:
//! `shared-conformance/mic-silence-vectors.json` (the silent-microphone
//! warning, #2411) and `shared-conformance/silence-trim-vectors.json` (the
//! trailing-silence trim, #1503). Driven through the same functions the
//! bindings export; macOS, shared-dotnet and Windows replay the same files.

use std::path::PathBuf;

use hyperwhisper_core::ffi_audio_policy::{
    audio_trailing_silence_trim_point, audio_trailing_silence_trim_point_from_windows,
    mic_silence_idle_state, mic_silence_is_heard, mic_silence_step, mic_silence_threshold_dbfs,
    mic_silence_warn_after_seconds, HwMicSilenceEvent, HwMicSilencePhase,
};
use serde_json::Value;

fn load(name: &str) -> Value {
    let path = PathBuf::from(env!("CARGO_MANIFEST_DIR"))
        .join("../../../shared-conformance")
        .join(name);
    let json = std::fs::read_to_string(&path).unwrap_or_else(|e| panic!("read {name}: {e}"));
    serde_json::from_str(&json).unwrap_or_else(|e| panic!("parse {name}: {e}"))
}

/// A number, or the strings "-inf" / "nan".
fn number(v: &Value) -> f64 {
    match v.as_str() {
        Some("-inf") => f64::NEG_INFINITY,
        Some("nan") => f64::NAN,
        Some(other) => panic!("unknown special number {other}"),
        None => v.as_f64().expect("a number"),
    }
}

fn event(step: &Value) -> HwMicSilenceEvent {
    let now = || number(&step["now"]);
    match step["event"].as_str().unwrap() {
        "listen" => HwMicSilenceEvent::Listen,
        "start" => HwMicSilenceEvent::Start { now: now() },
        "block" => HwMicSilenceEvent::Block {
            peak_dbfs: number(&step["peakDbfs"]),
            now: now(),
        },
        "tick" => HwMicSilenceEvent::Tick { now: now() },
        "stop" => HwMicSilenceEvent::Stop,
        other => panic!("unknown event {other}"),
    }
}

fn phase(expect: &Value) -> HwMicSilencePhase {
    match expect["phase"].as_str().unwrap() {
        "idle" => HwMicSilencePhase::Idle,
        "pending" => HwMicSilencePhase::Pending {
            heard: expect["heard"].as_bool().unwrap(),
        },
        "listening" => HwMicSilencePhase::Listening {
            since: number(&expect["since"]),
        },
        "heard" => HwMicSilencePhase::Heard,
        other => panic!("unknown phase {other}"),
    }
}

#[test]
fn mic_silence_constants_match_the_vectors() {
    let v = load("mic-silence-vectors.json");
    assert_eq!(mic_silence_threshold_dbfs(), number(&v["thresholdDbfs"]));
    assert_eq!(mic_silence_warn_after_seconds(), number(&v["warnAfterSeconds"]));
}

#[test]
fn mic_silence_heard_rows() {
    let v = load("mic-silence-vectors.json");
    let rows = v["heard"].as_array().unwrap();
    assert!(rows.len() >= 8);
    for row in rows {
        let peak = number(&row["peakDbfs"]);
        assert_eq!(
            mic_silence_is_heard(peak),
            row["heard"].as_bool().unwrap(),
            "peak {peak}"
        );
    }
}

#[test]
fn mic_silence_sequences() {
    let v = load("mic-silence-vectors.json");
    let sequences = v["sequences"].as_array().unwrap();
    assert!(sequences.len() >= 16);
    for sequence in sequences {
        let name = sequence["name"].as_str().unwrap();
        assert!(sequence["decision"].is_string(), "{name}: no decision");
        let mut state = mic_silence_idle_state();
        for (i, step) in sequence["steps"].as_array().unwrap().iter().enumerate() {
            state = mic_silence_step(state, event(step));
            let expect = &step["expect"];
            assert_eq!(state.phase, phase(expect), "{name}, step {i}: phase");
            assert_eq!(
                state.warning,
                expect["warning"].as_bool().unwrap(),
                "{name}, step {i}: warning"
            );
        }
    }
}

#[test]
fn silence_trim_from_windows() {
    let v = load("silence-trim-vectors.json");
    let rows = v["fromWindows"].as_array().unwrap();
    assert!(rows.len() >= 10);
    for row in rows {
        let name = row["name"].as_str().unwrap();
        let rms: Vec<f64> = row["windowRms"].as_array().unwrap().iter().map(number).collect();
        let keep = audio_trailing_silence_trim_point_from_windows(
            rms,
            row["sampleCount"].as_u64().unwrap(),
            row["sampleRate"].as_u64().unwrap() as u32,
        );
        assert_eq!(keep, row["keep"].as_u64().unwrap(), "{name}");
    }
}

#[test]
fn silence_trim_from_samples() {
    let v = load("silence-trim-vectors.json");
    let rows = v["fromSamples"].as_array().unwrap();
    assert!(rows.len() >= 6);
    for row in rows {
        let name = row["name"].as_str().unwrap();
        let mut samples = Vec::new();
        for segment in row["segments"].as_array().unwrap() {
            let count = segment["count"].as_u64().unwrap() as usize;
            let value = number(&segment["value"]) as f32;
            samples.extend(std::iter::repeat_n(value, count));
        }
        let keep = audio_trailing_silence_trim_point(samples, row["sampleRate"].as_u64().unwrap() as u32);
        assert_eq!(keep, row["keep"].as_u64().unwrap(), "{name}");
    }
}
