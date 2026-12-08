//! Conformance vectors for the cloud transcription attempt driver
//! (`hw_net::attempt`, Rust-unification piece 11).
//!
//! `shared-conformance/cloud-attempt-vectors.json` is the cross-platform
//! contract. Each case is a sequence of attempt outcomes; every step pins the
//! action and the state the core hands back. The Swift
//! (`RustRetryBudgetTests.swift`), shared-dotnet
//! (`SharedCoreBridge.ReplayCloudAttemptVectors`, run by
//! `HyperWhisper.SharedCore.Tests`) and Windows smoke (`Program.cs`, same
//! replayer) suites replay the same file through the bindings.
//!
//! Regenerate the `expected` blocks (after a deliberate policy change, or to
//! fill in a new case):
//! `cargo test -p hw-core --test cloud_attempt_vectors -- --ignored regenerate`

use std::path::PathBuf;

use hyperwhisper_core::ffi_cloud_attempt::{
    cloud_attempt_default_policy, cloud_attempt_initial_state, cloud_attempt_next,
    HwCloudAttemptAction, HwCloudAttemptFailure, HwCloudAttemptOutcome, HwCloudAttemptPolicy,
    HwCloudAttemptState, HwCloudGiveUpReason, HwCloudTransportFailure,
};
use serde_json::{json, Value};

fn vectors_path() -> PathBuf {
    PathBuf::from(env!("CARGO_MANIFEST_DIR"))
        .join("../../../shared-conformance/cloud-attempt-vectors.json")
}

fn load() -> Value {
    let text = std::fs::read_to_string(vectors_path()).expect("read vectors");
    serde_json::from_str(&text).expect("parse vectors")
}

fn policy(case: &Value) -> HwCloudAttemptPolicy {
    match case.get("policy") {
        Some(p) if !p.is_null() => HwCloudAttemptPolicy {
            budget_ms: p["budgetMs"].as_u64().unwrap(),
            max_connection_failures: p["maxConnectionFailures"].as_u64().unwrap() as u32,
            max_timeout_failures: p["maxTimeoutFailures"].as_u64().unwrap() as u32,
        },
        _ => cloud_attempt_default_policy(),
    }
}

fn outcome(v: &Value) -> HwCloudAttemptOutcome {
    match v["kind"].as_str().unwrap() {
        "response" => HwCloudAttemptOutcome::Response {
            status: v["status"].as_u64().unwrap() as u16,
            body: v["body"].as_str().unwrap_or("").to_string(),
            retry_after_secs: v["retryAfterSecs"].as_i64(),
        },
        "connection" => HwCloudAttemptOutcome::Transport {
            failure: HwCloudTransportFailure::Connection,
        },
        "timeout" => HwCloudAttemptOutcome::Transport {
            failure: HwCloudTransportFailure::Timeout,
        },
        "localFile" => HwCloudAttemptOutcome::Transport {
            failure: HwCloudTransportFailure::LocalFile,
        },
        other => panic!("unknown outcome kind {other}"),
    }
}

fn reason_name(r: HwCloudGiveUpReason) -> &'static str {
    match r {
        HwCloudGiveUpReason::Policy => "policy",
        HwCloudGiveUpReason::Budget => "budget",
        HwCloudGiveUpReason::ConnectionCap => "connectionCap",
        HwCloudGiveUpReason::TimeoutCap => "timeoutCap",
        HwCloudGiveUpReason::LocalFile => "localFile",
    }
}

fn action_json(a: HwCloudAttemptAction) -> Value {
    match a {
        HwCloudAttemptAction::Accept => json!({ "kind": "accept" }),
        HwCloudAttemptAction::Retry {
            delay_ms,
            run_recovery_hook,
        } => json!({ "kind": "retry", "delayMs": delay_ms, "runRecoveryHook": run_recovery_hook }),
        HwCloudAttemptAction::GiveUp { reason, failure } => {
            let failure = match failure {
                HwCloudAttemptFailure::Http {
                    status,
                    retry_after_secs,
                } => json!({ "kind": "http", "status": status, "retryAfterSecs": retry_after_secs }),
                HwCloudAttemptFailure::Network {
                    timed_out,
                    failures,
                } => json!({ "kind": "network", "timedOut": timed_out, "failures": failures }),
                HwCloudAttemptFailure::AudioFileUnreadable => json!({ "kind": "audioFileUnreadable" }),
            };
            json!({ "kind": "giveUp", "reason": reason_name(reason), "failure": failure })
        }
    }
}

fn state_json(s: HwCloudAttemptState) -> Value {
    json!({
        "attempt": s.attempt,
        "sleptMs": s.slept_ms,
        "connectionFailures": s.connection_failures,
        "timeoutFailures": s.timeout_failures,
        "recoveryRequested": s.recovery_requested,
    })
}

/// Replay one case; returns `(action, state)` JSON per step.
fn replay(case: &Value) -> Vec<(Value, Value)> {
    let policy = policy(case);
    let jitter = case["jitterUnit"].as_f64().unwrap_or(0.0);
    let mut state = cloud_attempt_initial_state();
    case["steps"]
        .as_array()
        .unwrap()
        .iter()
        .map(|step| {
            let result = cloud_attempt_next(policy, state, outcome(&step["outcome"]), jitter);
            state = result.state;
            (action_json(result.action), state_json(result.state))
        })
        .collect()
}

#[test]
fn every_case_matches() {
    let vectors = load();
    let cases = vectors["cases"].as_array().unwrap();
    assert!(cases.len() >= 10, "vector file lost its cases");
    for case in cases {
        let name = case["name"].as_str().unwrap();
        assert!(
            matches!(
                case["decision"].as_str(),
                Some("agreed" | "macos" | "dotnet" | "windows" | "neither" | "new")
            ),
            "{name}: missing decision"
        );
        for (i, (action, state)) in replay(case).into_iter().enumerate() {
            let expected = &case["steps"][i]["expected"];
            assert_eq!(action, expected["action"], "{name} step {i}: action");
            assert_eq!(state, expected["state"], "{name} step {i}: state");
        }
    }
}

#[test]
fn default_policy_is_pinned() {
    let p = cloud_attempt_default_policy();
    let v = &load()["defaultPolicy"];
    assert_eq!(p.budget_ms, v["budgetMs"].as_u64().unwrap());
    assert_eq!(
        p.max_connection_failures as u64,
        v["maxConnectionFailures"].as_u64().unwrap()
    );
    assert_eq!(
        p.max_timeout_failures as u64,
        v["maxTimeoutFailures"].as_u64().unwrap()
    );
}

#[test]
#[ignore]
fn regenerate() {
    let mut vectors = load();
    let cases: Vec<Value> = vectors["cases"].as_array().unwrap().clone();
    for (ci, case) in cases.iter().enumerate() {
        for (si, (action, state)) in replay(case).into_iter().enumerate() {
            vectors["cases"][ci]["steps"][si]["expected"] = json!({ "action": action, "state": state });
        }
    }
    let p = cloud_attempt_default_policy();
    vectors["defaultPolicy"] = json!({
        "budgetMs": p.budget_ms,
        "maxConnectionFailures": p.max_connection_failures,
        "maxTimeoutFailures": p.max_timeout_failures,
    });
    let text = serde_json::to_string_pretty(&vectors).unwrap() + "\n";
    std::fs::write(vectors_path(), text).unwrap();
}
