//! OpenAI audio transcription request/response (sans-I/O).
//!
//! `POST https://api.openai.com/v1/audio/transcriptions` — `multipart/form-data`
//! with `Authorization: Bearer <key>`. Vocabulary is injected into the `prompt`
//! field framed as `"Important terms to recognize: a, b, c. "`; the parsed
//! response is `{ "text": "..." }`.
//!
//! Parity references:
//! - macOS `CloudWhisperProvider.swift` (the `.openai` branch)
//! - Windows `OpenAIWhisperService.cs`
//!
//! ## Field order (matches the shipped multipart assembly)
//!
//! `file`, `model`, `language` (omitted when absent / empty / `"auto"`),
//! `prompt` (omitted when empty), `response_format`.
//!
//! ## Parity notes / unification choices
//!
//! - **`response_format`**: macOS sends `text` and parses the raw body; Windows
//!   sends `json` and parses `{ "text": "..." }`. A sans-I/O core must parse a
//!   *structured* response, so we send **`json`** (Windows behavior) and parse
//!   the `text` field. Documented divergence from macOS; only this one field
//!   value differs on the wire and the `text` string is identical.
//! - **`prompt` (vocabulary)**: terms are wrapped as `"Important terms to
//!   recognize: a, b, c. "` (comma-**space** join, trailing `". "`) before
//!   `params.prompt` (custom instructions) is appended, matching macOS/Windows.
//!   This preamble was restored (not just cosmetic) for the retired
//!   `gpt-4o-*transcribe` models: unlike `whisper-1`, those models are LLM-based
//!   and treat `prompt` as an instruction rather than a decoding hint, so a
//!   bare comma-separated term list can be read as the task itself instead of
//!   a vocabulary hint — the failure mode reported in issue #76. See
//!   [`crate::providers::common::build_prompt`] for the shared implementation
//!   used by every `VocabularyMode::Prompt` provider.
//! - **`keywords[]` (gpt-transcribe only)**: `gpt-transcribe` takes a structured
//!   keyword list, which is a better fit than a framed prompt sentence — the
//!   terms stay hints instead of becoming part of the instruction. For that
//!   model the terms go out as repeated `keywords[]` fields and `prompt` carries
//!   only the caller's own instructions. Listed in [`KEYWORDS_MODELS`].

use crate::contract::{HttpRequest, HttpResponse, TranscribeParams, Transcript, TranscriptionError};
use crate::providers::common::{self, Auth, OpenAiStyleSpec, VocabularyMode};

/// OpenAI transcription endpoint.
pub const ENDPOINT: &str = "https://api.openai.com/v1/audio/transcriptions";

/// The `cloud-stt-catalog.json` entry this provider's models live under.
pub const CATALOG_ENTRY_ID: &str = "openaiWhisper";

/// Default model when the caller leaves `params.model` empty.
///
/// Read from the shared catalog rather than pinned here (issue #580): this
/// module used to carry a fourth copy of the value, and it was the copy that
/// disagreed — the catalog said `gpt-4o-transcribe`, so the portable head
/// dispatched a different model than macOS, Windows and this builder did for the
/// same blank-model mode. PARITY is now structural, not textual; macOS
/// `CloudTranscriptionModels.defaultModel(for:)` and Windows
/// `CloudTranscriptionModels.GetDefault` read the same entry.
pub fn default_model() -> &'static str {
    super::defaults::default_model(CATALOG_ENTRY_ID)
}

/// Models that take a structured `keywords[]` list instead of vocabulary in the
/// `prompt` field. Only `gpt-transcribe` documents it; `gpt-live-transcribe` is
/// realtime-only and never reaches this REST builder. The `gpt-4o-*` and
/// `whisper-1` models had no such parameter; they left the lineup on 2026-12-15
/// and [`resolve_model`] sends `gpt-transcribe` in their place.
pub const KEYWORDS_MODELS: &[&str] = &["gpt-transcribe"];

fn spec() -> OpenAiStyleSpec {
    OpenAiStyleSpec {
        endpoint: ENDPOINT,
        default_model: default_model(),
        auth: Auth::Bearer,
        vocabulary: VocabularyMode::Prompt,
        keywords_models: KEYWORDS_MODELS,
        send_response_format: true,
    }
}

/// The model id to put on the wire. A retired id (`whisper-1`, the
/// `gpt-4o-*transcribe*` ids; 2026-12-15 review) is folded onto
/// `gpt-transcribe` through the shared alias table, so a mode that still names
/// one keeps working after OpenAI's 2027-02-26 shutoff. Blank stays blank: the
/// builder applies the catalog default.
pub fn resolve_model(model: &str) -> String {
    let trimmed = model.trim();
    if trimmed.is_empty() {
        String::new()
    } else {
        hw_catalog::resolve_model_alias(trimmed, Some("openai"))
    }
}

/// Build the OpenAI transcription request.
pub fn build_transcribe_request(
    params: &TranscribeParams,
) -> Result<HttpRequest, TranscriptionError> {
    let resolved = resolve_model(&params.model);
    if resolved == params.model {
        return common::build_openai_style(params, &spec());
    }
    let mut params = params.clone();
    params.model = resolved;
    common::build_openai_style(&params, &spec())
}

/// Parse the OpenAI transcription response (`{ "text": "..." }`).
pub fn parse_transcribe_response(resp: &HttpResponse) -> Result<Transcript, TranscriptionError> {
    common::parse_text_response(resp)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::providers::test_support::{field, fields};
    use crate::contract::{Body, Header, HttpMethod, Part};
    use crate::helpers::MULTIPART_BOUNDARY;

    fn params() -> TranscribeParams {
        TranscribeParams {
            api_key: "sk-test".to_string(),
            model: "gpt-transcribe".to_string(),
            audio_path: "/tmp/rec.m4a".to_string(),
            ..Default::default()
        }
    }

    #[test]
    fn builds_bearer_auth_and_endpoint() {
        let req = build_transcribe_request(&params()).unwrap();
        assert_eq!(req.url, ENDPOINT);
        assert_eq!(req.method, HttpMethod::Post);
        assert!(req
            .headers
            .contains(&Header::new("Authorization", "Bearer sk-test")));
    }

    #[test]
    fn multipart_field_order_and_values() {
        let req = build_transcribe_request(&params()).unwrap();
        match &req.body {
            Body::Multipart { boundary, parts } => {
                assert_eq!(boundary, MULTIPART_BOUNDARY);
                assert!(matches!(&parts[0], Part::FileRef { field, mime, filename, .. }
                    if field == "file" && mime == "audio/mp4" && filename == "rec.m4a"));
                assert_eq!(field(parts, "model"), Some("gpt-transcribe"));
                assert_eq!(field(parts, "response_format"), Some("json"));
                assert_eq!(field(parts, "language"), None);
                assert_eq!(field(parts, "prompt"), None);
            }
            other => panic!("expected multipart, got {other:?}"),
        }
    }

    #[test]
    fn empty_model_defaults_to_the_catalog_default() {
        let mut p = params();
        p.model = "".to_string();
        let req = build_transcribe_request(&p).unwrap();
        if let Body::Multipart { parts, .. } = &req.body {
            // Asserted against the literal, not against `default_model()`:
            // reading the same function the builder reads is the tautology
            // issue #580 calls out. The cross-head agreement is pinned
            // separately by `tests/default_model_vectors.rs`.
            assert_eq!(field(parts, "model"), Some("gpt-transcribe"));
        } else {
            panic!("expected multipart");
        }
    }

    #[test]
    fn language_sent_only_when_not_auto() {
        let mut p = params();
        p.language = Some("auto".to_string());
        let req = build_transcribe_request(&p).unwrap();
        if let Body::Multipart { parts, .. } = &req.body {
            assert_eq!(field(parts, "language"), None);
        }

        p.language = Some("en".to_string());
        let req = build_transcribe_request(&p).unwrap();
        if let Body::Multipart { parts, .. } = &req.body {
            assert_eq!(field(parts, "language"), Some("en"));
        }
    }

    /// No live OpenAI row is outside [`KEYWORDS_MODELS`] since the 2026-12-15
    /// review removed whisper-1 and the gpt-4o-* rows, but the framed-prompt
    /// path stays for any id that is (a future row, or one the caller passes
    /// through). Not an alias key, so it reaches the wire unchanged.
    const UNLISTED_MODEL: &str = "gpt-9-transcribe";

    #[test]
    fn vocabulary_goes_into_prompt_with_framing_preamble() {
        let mut p = params();
        p.model = UNLISTED_MODEL.to_string();
        p.vocabulary = vec!["Rust".to_string(), "UniFFI".to_string()];
        let req = build_transcribe_request(&p).unwrap();
        if let Body::Multipart { parts, .. } = &req.body {
            assert_eq!(
                field(parts, "prompt"),
                Some("Important terms to recognize: Rust, UniFFI. ")
            );
        }
    }

    #[test]
    fn prompt_appends_custom_instructions_after_vocab() {
        let mut p = params();
        p.model = UNLISTED_MODEL.to_string();
        p.vocabulary = vec!["Rust".to_string()];
        p.prompt = Some("Format as bullet points.".to_string());
        let req = build_transcribe_request(&p).unwrap();
        if let Body::Multipart { parts, .. } = &req.body {
            assert_eq!(
                field(parts, "prompt"),
                Some("Important terms to recognize: Rust. Format as bullet points.")
            );
        }
    }

    #[test]
    fn unlisted_model_vocabulary_prompt_is_framed_not_bare_csv() {
        // Regression test for issue #76: LLM-based transcribe models (the retired
        // gpt-4o-* family) treat an unframed comma-separated term list as the task
        // itself rather than a vocabulary hint. Outside KEYWORDS_MODELS the
        // `prompt` field must always carry the "Important terms to recognize: ..."
        // preamble, never a bare CSV.
        let mut p = params();
        p.model = UNLISTED_MODEL.to_string();
        p.vocabulary = vec![
            "Kubernetes".to_string(),
            "Terraform".to_string(),
            "gRPC".to_string(),
        ];
        let req = build_transcribe_request(&p).unwrap();
        if let Body::Multipart { parts, .. } = &req.body {
            let prompt = field(parts, "prompt").expect("prompt field present");
            assert!(
                prompt.starts_with("Important terms to recognize:"),
                "expected framed preamble, got: {prompt:?}"
            );
        } else {
            panic!("expected multipart body");
        }
    }

    #[test]
    fn gpt_transcribe_sends_keywords_list_not_a_framed_prompt() {
        let mut p = params();
        p.model = "gpt-transcribe".to_string();
        p.vocabulary = vec!["Kubernetes".to_string(), "gRPC".to_string()];
        let req = build_transcribe_request(&p).unwrap();
        if let Body::Multipart { parts, .. } = &req.body {
            assert_eq!(fields(parts, "keywords[]"), vec!["Kubernetes", "gRPC"]);
            // no vocabulary framing leaks into `prompt`.
            assert_eq!(field(parts, "prompt"), None);
        } else {
            panic!("expected multipart body");
        }
    }

    #[test]
    fn gpt_transcribe_keeps_custom_instructions_in_prompt() {
        let mut p = params();
        p.model = "gpt-transcribe".to_string();
        p.vocabulary = vec!["Kubernetes".to_string()];
        p.prompt = Some("  A support call about billing.  ".to_string());
        let req = build_transcribe_request(&p).unwrap();
        if let Body::Multipart { parts, .. } = &req.body {
            assert_eq!(fields(parts, "keywords[]"), vec!["Kubernetes"]);
            assert_eq!(field(parts, "prompt"), Some("A support call about billing."));
        } else {
            panic!("expected multipart body");
        }
    }

    #[test]
    fn gpt_transcribe_without_vocabulary_sends_no_keywords_field() {
        let mut p = params();
        p.model = "gpt-transcribe".to_string();
        let req = build_transcribe_request(&p).unwrap();
        if let Body::Multipart { parts, .. } = &req.body {
            assert!(fields(parts, "keywords[]").is_empty());
        } else {
            panic!("expected multipart body");
        }
    }

    #[test]
    fn retired_models_are_sent_as_gpt_transcribe() {
        // 2026-12-15 review: a mode still naming a removed row sends
        // gpt-transcribe (and so its keywords[] shape), never the retired id
        // OpenAI shuts off on 2027-02-26.
        for model in [
            "whisper-1",
            "gpt-4o-transcribe",
            "gpt-4o-mini-transcribe",
            "gpt-4o-mini-transcribe-2025-12-15",
            " Whisper-1 ",
        ] {
            let mut p = params();
            p.model = model.to_string();
            p.vocabulary = vec!["Kubernetes".to_string()];
            let req = build_transcribe_request(&p).unwrap();
            if let Body::Multipart { parts, .. } = &req.body {
                assert_eq!(field(parts, "model"), Some("gpt-transcribe"), "model={model}");
                assert_eq!(fields(parts, "keywords[]"), vec!["Kubernetes"], "model={model}");
                assert_eq!(field(parts, "prompt"), None, "model={model}");
            } else {
                panic!("expected multipart body");
            }
        }
    }

    #[test]
    fn unlisted_model_never_sends_keywords() {
        let mut p = params();
        p.model = UNLISTED_MODEL.to_string();
        p.vocabulary = vec!["Kubernetes".to_string()];
        let req = build_transcribe_request(&p).unwrap();
        if let Body::Multipart { parts, .. } = &req.body {
            assert_eq!(field(parts, "model"), Some(UNLISTED_MODEL));
            assert!(fields(parts, "keywords[]").is_empty());
            assert!(field(parts, "prompt").unwrap().starts_with("Important terms"));
        } else {
            panic!("expected multipart body");
        }
    }

    #[test]
    fn keywords_are_capped_at_100() {
        let mut p = params();
        p.model = "gpt-transcribe".to_string();
        p.vocabulary = (0..250).map(|i| format!("term{i}")).collect();
        let req = build_transcribe_request(&p).unwrap();
        if let Body::Multipart { parts, .. } = &req.body {
            assert_eq!(fields(parts, "keywords[]").len(), 100);
        } else {
            panic!("expected multipart body");
        }
    }

    #[test]
    fn parses_text_response() {
        let resp = HttpResponse {
            status: 200,
            headers: vec![],
            body: br#"{"text":"hello world"}"#.to_vec(),
        };
        let t = parse_transcribe_response(&resp).unwrap();
        assert_eq!(t.text, "hello world");
    }

    #[test]
    fn empty_text_maps_to_no_speech() {
        let resp = HttpResponse {
            status: 200,
            headers: vec![],
            body: br#"{"text":""}"#.to_vec(),
        };
        assert_eq!(
            parse_transcribe_response(&resp).unwrap_err(),
            TranscriptionError::NoSpeech
        );
    }

    #[test]
    fn http_429_maps_to_rate_limited_with_retry_after() {
        let resp = HttpResponse {
            status: 429,
            headers: vec![Header::new("Retry-After", "12")],
            body: br#"{"error":{"message":"slow down"}}"#.to_vec(),
        };
        assert_eq!(
            parse_transcribe_response(&resp).unwrap_err(),
            TranscriptionError::RateLimited {
                retry_after_secs: Some(12)
            }
        );
    }

    #[test]
    fn insufficient_quota_429_maps_to_quota_exceeded() {
        let resp = HttpResponse {
            status: 429,
            headers: vec![],
            body: br#"{"error":{"code":"insufficient_quota","message":"You exceeded your quota"}}"#
                .to_vec(),
        };
        assert_eq!(
            parse_transcribe_response(&resp).unwrap_err(),
            TranscriptionError::QuotaExceeded
        );
    }

    #[test]
    fn http_401_maps_to_unauthorized() {
        let resp = HttpResponse {
            status: 401,
            headers: vec![],
            body: br#"{"error":{"message":"bad key"}}"#.to_vec(),
        };
        assert_eq!(
            parse_transcribe_response(&resp).unwrap_err(),
            TranscriptionError::Unauthorized
        );
    }
}
