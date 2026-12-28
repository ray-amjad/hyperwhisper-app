//! Conformance-vector tests for the telemetry and log redaction rules
//! (Rust-unification piece 8).
//!
//! `shared-conformance/redaction-vectors.json` is the cross-platform contract.
//! The one implementation is checked here, through the same functions the
//! bindings export; the Swift (`RedactionVectorTests.swift`), Linux .NET
//! (`HyperWhisper.Telemetry.Tests`) and Windows (`HyperWhisper.SmokeTests`)
//! suites check it again through the bindings.

use std::path::PathBuf;

use hyperwhisper_core::ffi_redaction::{
    redact_credentials, redact_data_string, redact_header_value, redact_log_line,
    redact_query_string, redact_url, redact_user_identifiers, redact_user_identifiers_batch,
    redaction_data_key_policy, redaction_is_content_extra_key, redaction_is_sensitive_name,
    HwDataKeyPolicy, HwRedactionDirectory, HwUserIdentifiers,
};
use serde::Deserialize;

#[derive(Deserialize)]
struct Directory {
    path: String,
    token: String,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Identifiers {
    directories: Vec<Directory>,
    user_name: Option<String>,
    user_token: String,
}

#[derive(Deserialize)]
struct IdentifierCase {
    identifiers: Identifiers,
    input: String,
    expected: String,
    decision: String,
}

#[derive(Deserialize)]
struct TextCase {
    input: String,
    expected: String,
    decision: String,
}

#[derive(Deserialize)]
struct HeaderCase {
    name: String,
    value: String,
    expected: String,
}

#[derive(Deserialize)]
struct DataCase {
    key: String,
    value: String,
    expected: String,
}

#[derive(Deserialize)]
struct PolicyCase {
    key: String,
    policy: String,
}

#[derive(Deserialize)]
struct NameCase {
    name: String,
    expected: bool,
}

#[derive(Deserialize)]
struct KeyCase {
    key: String,
    expected: bool,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Vectors {
    identifiers: Vec<IdentifierCase>,
    free_text: Vec<TextCase>,
    url: Vec<TextCase>,
    query_string: Vec<TextCase>,
    header_value: Vec<HeaderCase>,
    data_string: Vec<DataCase>,
    data_key_policy: Vec<PolicyCase>,
    sensitive_name: Vec<NameCase>,
    log_line: Vec<TextCase>,
    content_extra_key: Vec<KeyCase>,
}

fn load() -> Vectors {
    let path = PathBuf::from(env!("CARGO_MANIFEST_DIR"))
        .join("../../../shared-conformance/redaction-vectors.json");
    let text = std::fs::read_to_string(&path).expect("read redaction-vectors.json");
    serde_json::from_str(&text).expect("parse redaction-vectors.json")
}

fn to_hw(identifiers: &Identifiers) -> HwUserIdentifiers {
    HwUserIdentifiers {
        directories: identifiers
            .directories
            .iter()
            .map(|d| HwRedactionDirectory {
                path: d.path.clone(),
                token: d.token.clone(),
            })
            .collect(),
        user_name: identifiers.user_name.clone(),
        user_token: identifiers.user_token.clone(),
    }
}

const DECISIONS: [&str; 5] = ["agreed", "macos", "windows", "linux", "new"];

#[test]
fn identifiers_match_vectors() {
    let vectors = load();
    assert!(vectors.identifiers.len() > 20);
    for case in &vectors.identifiers {
        assert!(DECISIONS.contains(&case.decision.as_str()));
        let hw = to_hw(&case.identifiers);
        assert_eq!(
            redact_user_identifiers(case.input.clone(), hw.clone()),
            case.expected,
            "input {:?}",
            case.input
        );
        assert_eq!(
            redact_user_identifiers_batch(vec![case.input.clone(), case.input.clone()], hw),
            vec![case.expected.clone(), case.expected.clone()]
        );
    }
}

fn check_text(cases: &[TextCase], run: fn(String) -> String, what: &str) {
    assert!(!cases.is_empty(), "{what}");
    for case in cases {
        assert!(DECISIONS.contains(&case.decision.as_str()));
        assert_eq!(run(case.input.clone()), case.expected, "{what} {:?}", case.input);
    }
}

#[test]
fn credentials_match_vectors() {
    let vectors = load();
    check_text(&vectors.free_text, redact_credentials, "freeText");
    check_text(&vectors.url, redact_url, "url");
    check_text(&vectors.query_string, redact_query_string, "queryString");
    for case in &vectors.header_value {
        assert_eq!(
            redact_header_value(case.name.clone(), case.value.clone()),
            case.expected,
            "header {}",
            case.name
        );
    }
    for case in &vectors.data_string {
        assert_eq!(
            redact_data_string(case.key.clone(), case.value.clone()),
            case.expected,
            "data {}",
            case.key
        );
    }
    for case in &vectors.data_key_policy {
        let expected = match case.policy.as_str() {
            "headers" => HwDataKeyPolicy::Headers,
            "fragment" => HwDataKeyPolicy::Fragment,
            "url" => HwDataKeyPolicy::Url,
            "query" => HwDataKeyPolicy::Query,
            "sensitive" => HwDataKeyPolicy::Sensitive,
            "plain" => HwDataKeyPolicy::Plain,
            other => panic!("unknown policy {other}"),
        };
        assert_eq!(redaction_data_key_policy(case.key.clone()), expected, "{}", case.key);
    }
    for case in &vectors.sensitive_name {
        assert_eq!(
            redaction_is_sensitive_name(case.name.clone()),
            case.expected,
            "{}",
            case.name
        );
    }
}

#[test]
fn log_lines_and_extra_keys_match_vectors() {
    let vectors = load();
    check_text(&vectors.log_line, redact_log_line, "logLine");
    for case in &vectors.content_extra_key {
        assert_eq!(
            redaction_is_content_extra_key(case.key.clone()),
            case.expected,
            "{}",
            case.key
        );
    }
}
