//! Conformance-vector tests for the live-session reconnect state machine.
//!
//! `shared-conformance/live-reconnect-vectors.json` is the cross-platform
//! contract. It is checked here through the same functions the bindings
//! export, and again by the Swift (`StreamingReconnectBudgetTests.swift`), .NET
//! (`HyperWhisper.LiveStreaming.Tests`) and Windows smoke-test suites.

use std::path::PathBuf;

use hyperwhisper_core::ffi_live_reconnect::{
    live_close_verdict, live_reconnect_policy_macos, live_reconnect_policy_shared_dotnet,
    live_reconnect_policy_windows, HwLiveBackoff, HwLiveCloseVerdict, HwLiveGiveUp,
    HwLiveReconnect, HwLiveReconnectAction, HwLiveReconnectPolicy, HwLiveUpgradeRefusal,
};
use serde::Deserialize;

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Policy {
    max_attempts: u32,
    fresh_budget_per_drop: bool,
    stable_reset_ms: Option<u64>,
    retry_failed_attempt: bool,
    backoff_base_ms: u32,
    backoff: String,
    max_reconnects_without_transcript: Option<u32>,
}

#[derive(Deserialize)]
struct Policies {
    macos: Policy,
    windows: Policy,
    #[serde(rename = "sharedDotnet")]
    shared_dotnet: Policy,
}

#[derive(Deserialize)]
struct CloseVerdict {
    code: u16,
    verdict: String,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Step {
    event: String,
    now_ms: Option<u64>,
    close_code: Option<u16>,
    upgrade_status: Option<u16>,
    #[serde(default)]
    ending: bool,
    expect: Option<String>,
}

#[derive(Deserialize)]
struct Sequence {
    name: String,
    policy: String,
    steps: Vec<Step>,
    attempts: u32,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Vectors {
    policies: Policies,
    close_verdicts: Vec<CloseVerdict>,
    sequences: Vec<Sequence>,
}

fn vectors() -> Vectors {
    let path = PathBuf::from(env!("CARGO_MANIFEST_DIR"))
        .join("../../../shared-conformance/live-reconnect-vectors.json");
    let text = std::fs::read_to_string(&path)
        .unwrap_or_else(|e| panic!("read {}: {e}", path.display()));
    serde_json::from_str(&text).expect("parse live-reconnect-vectors.json")
}

fn assert_policy(name: &str, actual: &HwLiveReconnectPolicy, expected: &Policy) {
    assert_eq!(actual.max_attempts, expected.max_attempts, "{name}");
    assert_eq!(actual.fresh_budget_per_drop, expected.fresh_budget_per_drop, "{name}");
    assert_eq!(actual.stable_reset_ms, expected.stable_reset_ms, "{name}");
    assert_eq!(actual.retry_failed_attempt, expected.retry_failed_attempt, "{name}");
    assert_eq!(actual.backoff_base_ms, expected.backoff_base_ms, "{name}");
    let backoff = match actual.backoff {
        HwLiveBackoff::Constant => "constant",
        HwLiveBackoff::Linear => "linear",
    };
    assert_eq!(backoff, expected.backoff, "{name}");
    assert_eq!(
        actual.max_reconnects_without_transcript, expected.max_reconnects_without_transcript,
        "{name}"
    );
}

fn describe(action: HwLiveReconnectAction) -> String {
    match action {
        HwLiveReconnectAction::Reconnect { attempt, delay_ms } => {
            format!("reconnect {attempt} {delay_ms}")
        }
        HwLiveReconnectAction::Quiet => "quiet".to_string(),
        HwLiveReconnectAction::Fail { reason } => match reason {
            HwLiveGiveUp::CreditsExhausted => "fail creditsExhausted".to_string(),
            HwLiveGiveUp::MaxDuration => "fail maxDuration".to_string(),
            HwLiveGiveUp::TerminalClose { code } => format!("fail terminalClose {code}"),
            HwLiveGiveUp::UpgradeRefused { refusal } => match refusal {
                HwLiveUpgradeRefusal::InsufficientCredits => {
                    "fail upgradeRefused insufficientCredits".to_string()
                }
                HwLiveUpgradeRefusal::Unauthorized => "fail upgradeRefused unauthorized".to_string(),
            },
            HwLiveGiveUp::RetriesExhausted => "fail retriesExhausted".to_string(),
            HwLiveGiveUp::NoTranscript => "fail noTranscript".to_string(),
            HwLiveGiveUp::ReconnectFailed => "fail reconnectFailed".to_string(),
        },
    }
}

#[test]
fn presets_match_the_vectors() {
    let v = vectors();
    assert_policy("macos", &live_reconnect_policy_macos(), &v.policies.macos);
    assert_policy("windows", &live_reconnect_policy_windows(), &v.policies.windows);
    assert_policy(
        "sharedDotnet",
        &live_reconnect_policy_shared_dotnet(),
        &v.policies.shared_dotnet,
    );
}

#[test]
fn close_verdicts_match_the_vectors() {
    for row in vectors().close_verdicts {
        let actual = match live_close_verdict(row.code) {
            HwLiveCloseVerdict::Transient => "transient",
            HwLiveCloseVerdict::CreditsExhausted => "creditsExhausted",
            HwLiveCloseVerdict::MaxDuration => "maxDuration",
            HwLiveCloseVerdict::Terminal => "terminal",
        };
        assert_eq!(actual, row.verdict, "close code {}", row.code);
    }
}

#[test]
fn sequences_match_the_vectors() {
    let v = vectors();
    assert!(!v.sequences.is_empty());
    for seq in &v.sequences {
        let policies: Vec<(&str, HwLiveReconnectPolicy)> = match seq.policy.as_str() {
            "macos" => vec![("macos", live_reconnect_policy_macos())],
            "windows" => vec![("windows", live_reconnect_policy_windows())],
            "sharedDotnet" => vec![("sharedDotnet", live_reconnect_policy_shared_dotnet())],
            "*" => vec![
                ("macos", live_reconnect_policy_macos()),
                ("windows", live_reconnect_policy_windows()),
                ("sharedDotnet", live_reconnect_policy_shared_dotnet()),
            ],
            other => panic!("{}: unknown policy {other}", seq.name),
        };
        for (policy_name, policy) in policies {
            let session = HwLiveReconnect::new(policy);
            for (i, step) in seq.steps.iter().enumerate() {
                let label = format!("{} [{policy_name}] step {i} ({})", seq.name, step.event);
                let action = match step.event.as_str() {
                    "connected" => {
                        session.on_connected(step.now_ms.expect("nowMs"));
                        None
                    }
                    "transcript" => {
                        session.on_transcript();
                        None
                    }
                    "stop" => {
                        session.on_stop();
                        None
                    }
                    "drop" => Some(session.on_drop(
                        step.now_ms.expect("nowMs"),
                        step.close_code,
                        step.upgrade_status,
                        step.ending,
                    )),
                    "attemptFailed" => {
                        Some(session.on_attempt_failed(step.upgrade_status, step.ending))
                    }
                    other => panic!("{label}: unknown event {other}"),
                };
                assert_eq!(action.map(describe), step.expect.clone(), "{label}");
            }
            assert_eq!(session.attempts(), seq.attempts, "{} [{policy_name}] attempts", seq.name);
        }
    }
}
