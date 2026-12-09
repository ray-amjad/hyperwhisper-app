//! Conformance vectors for the cloud transcription preflight and the final
//! error mapping (`hw_net::preflight`, Rust-unification piece 11 part 2).
//!
//! `shared-conformance/cloud-preflight-vectors.json` is the cross-platform
//! contract. The Swift (`RustRetryBudgetTests.swift`), shared-dotnet
//! (`SharedCoreBridge.ReplayCloudPreflightVectors`, run by
//! `HyperWhisper.SharedCore.Tests`) and Windows smoke (`Program.cs`, same
//! replayer plus the Windows-native error codes) suites replay the same file.
//!
//! Run: `cargo test -p hw-core --test cloud_preflight_vectors`

use std::path::PathBuf;

use hyperwhisper_core::ffi_cloud_preflight::{
    cloud_credential_for, cloud_error_map, cloud_preflight_plan, HwCloudBlockReason,
    HwCloudCredential, HwCloudErrorKind, HwCloudPreflight, HwCloudPreflightFacts,
    HwCloudPreflightHealth,
};
use hyperwhisper_core::ffi_cloud_preflight::{HwProvider, HwTranscriptionError};
use serde_json::Value;

fn load() -> Value {
    let path = PathBuf::from(env!("CARGO_MANIFEST_DIR"))
        .join("../../../shared-conformance/cloud-preflight-vectors.json");
    let text = std::fs::read_to_string(path).expect("read vectors");
    serde_json::from_str(&text).expect("parse vectors")
}

fn provider(name: &str) -> HwProvider {
    match name {
        "hyperWhisperCloud" => HwProvider::HyperWhisperCloud,
        "openai" => HwProvider::Openai,
        "groq" => HwProvider::Groq,
        "elevenlabs" => HwProvider::Elevenlabs,
        "mistral" => HwProvider::Mistral,
        "grok" => HwProvider::Grok,
        "deepgram" => HwProvider::Deepgram,
        "soniox" => HwProvider::Soniox,
        "assemblyai" => HwProvider::Assemblyai,
        "gemini" => HwProvider::Gemini,
        "azureMai" => HwProvider::AzureMai,
        "googleChirp" => HwProvider::GoogleChirp,
        "geminiTranscribe" => HwProvider::GeminiTranscribe,
        "geminiTranscribeLive" => HwProvider::GeminiTranscribeLive,
        "meta" => HwProvider::Meta,
        other => panic!("unknown provider {other}"),
    }
}

fn provider_name(p: &HwProvider) -> &'static str {
    match p {
        HwProvider::HyperWhisperCloud => "hyperWhisperCloud",
        HwProvider::Openai => "openai",
        HwProvider::Groq => "groq",
        HwProvider::Elevenlabs => "elevenlabs",
        HwProvider::Mistral => "mistral",
        HwProvider::Grok => "grok",
        HwProvider::Deepgram => "deepgram",
        HwProvider::Soniox => "soniox",
        HwProvider::Assemblyai => "assemblyai",
        HwProvider::Gemini => "gemini",
        HwProvider::AzureMai => "azureMai",
        HwProvider::GoogleChirp => "googleChirp",
        HwProvider::GeminiTranscribe => "geminiTranscribe",
        HwProvider::GeminiTranscribeLive => "geminiTranscribeLive",
        HwProvider::Meta => "meta",
    }
}

fn health(name: &str) -> HwCloudPreflightHealth {
    match name {
        "notChecked" => HwCloudPreflightHealth::NotChecked,
        "unknown" => HwCloudPreflightHealth::Unknown,
        "checking" => HwCloudPreflightHealth::Checking,
        "configured" => HwCloudPreflightHealth::Configured,
        "healthy" => HwCloudPreflightHealth::Healthy,
        "unauthorized" => HwCloudPreflightHealth::Unauthorized,
        "unreachable" => HwCloudPreflightHealth::Unreachable,
        "notInstalled" => HwCloudPreflightHealth::NotInstalled,
        other => panic!("unknown health {other}"),
    }
}

fn reason_name(r: HwCloudBlockReason) -> &'static str {
    match r {
        HwCloudBlockReason::UnknownProvider => "unknownProvider",
        HwCloudBlockReason::ApiKeyMissing => "apiKeyMissing",
        HwCloudBlockReason::AccountRequired => "accountRequired",
        HwCloudBlockReason::Unauthorized => "unauthorized",
        HwCloudBlockReason::Unreachable => "unreachable",
        HwCloudBlockReason::NotInstalled => "notInstalled",
        HwCloudBlockReason::HealthUnknown => "healthUnknown",
        HwCloudBlockReason::ProviderNotReady => "providerNotReady",
        HwCloudBlockReason::Offline => "offline",
    }
}

fn credential_name(c: HwCloudCredential) -> &'static str {
    match c {
        HwCloudCredential::ApiKey => "apiKey",
        HwCloudCredential::Account => "account",
    }
}

fn kind_name(k: HwCloudErrorKind) -> &'static str {
    match k {
        HwCloudErrorKind::Unauthorized => "unauthorized",
        HwCloudErrorKind::QuotaExceeded => "quotaExceeded",
        HwCloudErrorKind::InsufficientCredits => "insufficientCredits",
        HwCloudErrorKind::FileTooLarge => "fileTooLarge",
        HwCloudErrorKind::RateLimited => "rateLimited",
        HwCloudErrorKind::ProviderUnavailable => "providerUnavailable",
        HwCloudErrorKind::NoSpeech => "noSpeech",
        HwCloudErrorKind::InvalidRequest => "invalidRequest",
        HwCloudErrorKind::InvalidResponse => "invalidResponse",
    }
}

fn opt_bool(v: &Value) -> Option<bool> {
    v.as_bool()
}

fn error(v: &Value) -> HwTranscriptionError {
    match v["type"].as_str().unwrap() {
        "unauthorized" => HwTranscriptionError::Unauthorized,
        "quotaExceeded" => HwTranscriptionError::QuotaExceeded,
        "fileTooLarge" => HwTranscriptionError::FileTooLarge,
        "rateLimited" => HwTranscriptionError::RateLimited {
            retry_after_secs: v["retryAfterSecs"].as_u64(),
        },
        "providerUnavailable" => HwTranscriptionError::ProviderUnavailable {
            status: v["status"].as_u64().unwrap() as u16,
        },
        "noSpeech" => HwTranscriptionError::NoSpeech,
        "badRequest" => HwTranscriptionError::BadRequest {
            status: v["status"].as_u64().unwrap() as u16,
            message: v["message"].as_str().unwrap().to_string(),
        },
        "parse" => HwTranscriptionError::Parse {
            message: v["message"].as_str().unwrap().to_string(),
        },
        other => panic!("unknown error type {other}"),
    }
}

const DECISIONS: [&str; 5] = ["agreed", "macos", "dotnet", "per-platform", "new"];

#[test]
fn preflight_vectors() {
    let doc = load();
    let cases = doc["preflight"].as_array().unwrap();
    assert!(cases.len() >= 40, "too few preflight cases");
    for case in cases {
        let name = case["name"].as_str().unwrap();
        assert!(
            DECISIONS.contains(&case["decision"].as_str().unwrap()),
            "{name}: decision"
        );
        let f = &case["facts"];
        let facts = HwCloudPreflightFacts {
            provider: f["provider"].as_str().map(provider),
            api_key_present: f["apiKeyPresent"].as_bool().unwrap(),
            account_present: opt_bool(&f["accountPresent"]),
            health: health(f["health"].as_str().unwrap()),
            provider_ready: opt_bool(&f["providerReady"]),
            online: opt_bool(&f["online"]),
        };
        let got = cloud_preflight_plan(facts);
        let expect = &case["expect"];
        match got {
            HwCloudPreflight::Ready {
                provider,
                credential,
            } => {
                let r = &expect["ready"];
                assert!(r.is_object(), "{name}: got ready, expected {expect}");
                assert_eq!(provider_name(&provider), r["provider"], "{name}: provider");
                assert_eq!(credential_name(credential), r["credential"], "{name}");
                assert_eq!(
                    credential_name(cloud_credential_for(provider)),
                    r["credential"],
                    "{name}: credential_for"
                );
            }
            HwCloudPreflight::Blocked { provider, reason } => {
                let b = &expect["blocked"];
                assert!(b.is_object(), "{name}: got blocked, expected {expect}");
                assert_eq!(
                    provider.as_ref().map(provider_name),
                    b["provider"].as_str(),
                    "{name}: provider"
                );
                assert_eq!(reason_name(reason), b["reason"], "{name}: reason");
            }
        }
    }
}

#[test]
fn error_vectors() {
    let doc = load();
    let cases = doc["errors"].as_array().unwrap();
    assert!(cases.len() >= 10, "too few error cases");
    for case in cases {
        let name = case["name"].as_str().unwrap();
        assert!(
            DECISIONS.contains(&case["decision"].as_str().unwrap()),
            "{name}: decision"
        );
        let got = cloud_error_map(
            error(&case["error"]),
            case["httpStatus"].as_u64().map(|s| s as u16),
            case["insufficientCredits"].as_bool().unwrap(),
        );
        let e = &case["expect"];
        assert_eq!(kind_name(got.kind), e["kind"], "{name}: kind");
        assert_eq!(got.status.map(u64::from), e["status"].as_u64(), "{name}: status");
        assert_eq!(
            got.retry_after_secs.map(u64::from),
            e["retryAfterSecs"].as_u64(),
            "{name}: retryAfterSecs"
        );
        assert_eq!(got.detail.as_deref(), e["detail"].as_str(), "{name}: detail");
        for platform in ["macos", "windows", "dotnet"] {
            assert!(
                case["native"][platform].is_string(),
                "{name}: native.{platform}"
            );
        }
    }
}

#[test]
fn every_block_reason_has_a_native_row() {
    let doc = load();
    let rows = doc["blockErrors"].as_array().unwrap();
    let reasons: Vec<&str> = rows.iter().map(|r| r["reason"].as_str().unwrap()).collect();
    for r in [
        HwCloudBlockReason::UnknownProvider,
        HwCloudBlockReason::ApiKeyMissing,
        HwCloudBlockReason::AccountRequired,
        HwCloudBlockReason::Unauthorized,
        HwCloudBlockReason::Unreachable,
        HwCloudBlockReason::NotInstalled,
        HwCloudBlockReason::HealthUnknown,
        HwCloudBlockReason::ProviderNotReady,
        HwCloudBlockReason::Offline,
    ] {
        assert!(reasons.contains(&reason_name(r)), "{}", reason_name(r));
    }
}
