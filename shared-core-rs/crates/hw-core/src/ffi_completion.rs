//! UniFFI surface for the LLM completion policy (`hw_text::completion`).
//!
//! Mirrors the leaf enums/record as UniFFI types, exposes the two policy steps
//! (`normalize_termination` / `evaluate_completion`), plus a JSON convenience
//! (`evaluate_llm_response_json`) that pulls the content and finish/stop reason
//! straight out of a raw response body — following `ffi_backup`'s JSON-string
//! boundary-marshalling precedent. An unparseable body maps to the `Malformed`
//! state, so the caller still gets a normal (rejecting) evaluation back.

use crate::ffi_prompt::Preset;
use hw_text::completion as leaf;

/// Wire protocol a response's termination metadata is expressed in. Mirrors
/// `hw_text::completion::WireProtocol`.
#[derive(uniffi::Enum)]
pub enum WireProtocol {
    OpenAiChat,
    AnthropicMessages,
    Unspecified,
}

impl From<WireProtocol> for leaf::WireProtocol {
    fn from(p: WireProtocol) -> Self {
        match p {
            WireProtocol::OpenAiChat => leaf::WireProtocol::OpenAiChat,
            WireProtocol::AnthropicMessages => leaf::WireProtocol::AnthropicMessages,
            WireProtocol::Unspecified => leaf::WireProtocol::Unspecified,
        }
    }
}

/// Normalized termination state. Mirrors `hw_text::completion::CompletionState`.
#[derive(uniffi::Enum)]
pub enum CompletionState {
    Complete,
    OutputLimit,
    Incomplete,
    Unspecified,
    Malformed,
}

impl From<CompletionState> for leaf::CompletionState {
    fn from(s: CompletionState) -> Self {
        match s {
            CompletionState::Complete => leaf::CompletionState::Complete,
            CompletionState::OutputLimit => leaf::CompletionState::OutputLimit,
            CompletionState::Incomplete => leaf::CompletionState::Incomplete,
            CompletionState::Unspecified => leaf::CompletionState::Unspecified,
            CompletionState::Malformed => leaf::CompletionState::Malformed,
        }
    }
}

impl From<leaf::CompletionState> for CompletionState {
    fn from(s: leaf::CompletionState) -> Self {
        match s {
            leaf::CompletionState::Complete => CompletionState::Complete,
            leaf::CompletionState::OutputLimit => CompletionState::OutputLimit,
            leaf::CompletionState::Incomplete => CompletionState::Incomplete,
            leaf::CompletionState::Unspecified => CompletionState::Unspecified,
            leaf::CompletionState::Malformed => CompletionState::Malformed,
        }
    }
}

/// Rejection reason for logs/telemetry. Mirrors
/// `hw_text::completion::CompletionFailure`.
#[derive(uniffi::Enum)]
pub enum CompletionFailure {
    None,
    OutputLimit,
    IncompleteResponse,
    MalformedResponse,
    PromptLeakage,
    EmptyCleanedText,
}

impl From<leaf::CompletionFailure> for CompletionFailure {
    fn from(f: leaf::CompletionFailure) -> Self {
        match f {
            leaf::CompletionFailure::None => CompletionFailure::None,
            leaf::CompletionFailure::OutputLimit => CompletionFailure::OutputLimit,
            leaf::CompletionFailure::IncompleteResponse => CompletionFailure::IncompleteResponse,
            leaf::CompletionFailure::MalformedResponse => CompletionFailure::MalformedResponse,
            leaf::CompletionFailure::PromptLeakage => CompletionFailure::PromptLeakage,
            leaf::CompletionFailure::EmptyCleanedText => CompletionFailure::EmptyCleanedText,
        }
    }
}

/// Policy verdict: `text` is the cleaned content when `accepted`, the untouched
/// original transcript otherwise. Mirrors
/// `hw_text::completion::CompletionEvaluation`.
#[derive(uniffi::Record)]
pub struct CompletionEvaluation {
    pub accepted: bool,
    pub text: String,
    pub failure: CompletionFailure,
}

impl From<leaf::CompletionEvaluation> for CompletionEvaluation {
    fn from(e: leaf::CompletionEvaluation) -> Self {
        CompletionEvaluation {
            accepted: e.accepted,
            text: e.text,
            failure: e.failure.into(),
        }
    }
}

/// Map a wire-level finish/stop reason to a [`CompletionState`]. Missing (or
/// empty) reason → `Unspecified` (proceed); `WireProtocol::Unspecified` always
/// → `Unspecified`.
#[uniffi::export]
pub fn normalize_termination(
    wire_protocol: WireProtocol,
    reason: Option<String>,
) -> CompletionState {
    leaf::normalize_termination(wire_protocol.into(), reason.as_deref()).into()
}

/// Decide whether `content` may replace `original` given the normalized state.
#[uniffi::export]
pub fn evaluate_completion(
    original: String,
    content: String,
    state: CompletionState,
) -> CompletionEvaluation {
    leaf::evaluate_completion(&original, &content, state.into()).into()
}

/// Whether an accepted cleanup omitted a passage the preset must preserve.
#[uniffi::export]
pub fn cleanup_dropped_content(
    preset: Preset,
    user_system_prompt: String,
    original: String,
    cleaned: String,
) -> bool {
    leaf::cleanup_dropped_content(preset.into(), &user_system_prompt, &original, &cleaned)
}

/// One-call convenience over a raw response body: extract the message content
/// and finish/stop reason for `wire_protocol`, normalize, and evaluate.
/// A body that doesn't parse to the expected shape evaluates as `Malformed`
/// (rejected, `original` returned).
#[uniffi::export]
pub fn evaluate_llm_response_json(
    wire_protocol: WireProtocol,
    response_json: String,
    original: String,
) -> CompletionEvaluation {
    let wire_protocol: leaf::WireProtocol = wire_protocol.into();
    match parse_response(wire_protocol, &response_json) {
        Some((content, reason)) => {
            let state = leaf::normalize_termination(wire_protocol, reason.as_deref());
            leaf::evaluate_completion(&original, &content, state).into()
        }
        None => {
            leaf::evaluate_completion(&original, "", leaf::CompletionState::Malformed).into()
        }
    }
}

/// Pull `(content, finish/stop reason)` out of a raw response body.
///
/// `OpenAiChat` (and `Unspecified`, which shares the OpenAI-compatible shape):
/// `choices[0].message.content` + `choices[0].finish_reason`.
/// `AnthropicMessages`: first `content[]` block carrying `text` + `stop_reason`.
fn parse_response(
    wire_protocol: leaf::WireProtocol,
    body: &str,
) -> Option<(String, Option<String>)> {
    let v: serde_json::Value = serde_json::from_str(body).ok()?;
    match wire_protocol {
        leaf::WireProtocol::AnthropicMessages => {
            let text = v
                .get("content")?
                .as_array()?
                .iter()
                .find_map(|block| block.get("text").and_then(|t| t.as_str()))?;
            let reason = v
                .get("stop_reason")
                .and_then(|r| r.as_str())
                .map(str::to_string);
            Some((text.to_string(), reason))
        }
        leaf::WireProtocol::OpenAiChat | leaf::WireProtocol::Unspecified => {
            let first = v.get("choices")?.as_array()?.first()?;
            let text = first.get("message")?.get("content")?.as_str()?;
            let reason = first
                .get("finish_reason")
                .and_then(|r| r.as_str())
                .map(str::to_string);
            Some((text.to_string(), reason))
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn eval(wire_protocol: WireProtocol, body: &str) -> CompletionEvaluation {
        evaluate_llm_response_json(wire_protocol, body.to_string(), "original".to_string())
    }

    #[test]
    fn normal_stop_does_not_guarantee_a_complete_cleanup() {
        let original = "Please open the calendar. Do not book the tickets until we confirm the dates.";
        let body = r#"{"choices":[{"message":{"content":"<<CLEANED>>Please open the calendar.<<END>>"},"finish_reason":"stop"}]}"#;
        let e = evaluate_llm_response_json(WireProtocol::OpenAiChat, body.into(), original.into());
        assert!(e.accepted);
        assert!(cleanup_dropped_content(
            Preset::Hyper,
            String::new(),
            original.into(),
            e.text
        ));
    }

    #[test]
    fn openai_shape_accepted() {
        let body = r#"{"choices":[{"message":{"content":"<<CLEANED>>Hi<<END>>"},"finish_reason":"stop"}]}"#;
        let e = eval(WireProtocol::OpenAiChat, body);
        assert!(e.accepted);
        assert_eq!(e.text, "Hi");
        assert!(matches!(e.failure, CompletionFailure::None));
    }

    #[test]
    fn openai_length_rejected_keeps_original() {
        let body = r#"{"choices":[{"message":{"content":"<<CLEANED>>partial"},"finish_reason":"length"}]}"#;
        let e = eval(WireProtocol::OpenAiChat, body);
        assert!(!e.accepted);
        assert_eq!(e.text, "original");
        assert!(matches!(e.failure, CompletionFailure::OutputLimit));
    }

    #[test]
    fn openai_missing_finish_reason_proceeds() {
        let body = r#"{"choices":[{"message":{"content":"<<CLEANED>>Hi<<END>>"}}]}"#;
        let e = eval(WireProtocol::OpenAiChat, body);
        assert!(e.accepted);
        assert_eq!(e.text, "Hi");
    }

    #[test]
    fn anthropic_shape_accepted() {
        let body = r#"{"content":[{"type":"text","text":"<<CLEANED>>Hi<<END>>"}],"stop_reason":"end_turn"}"#;
        let e = eval(WireProtocol::AnthropicMessages, body);
        assert!(e.accepted);
        assert_eq!(e.text, "Hi");
    }

    #[test]
    fn anthropic_max_tokens_rejected() {
        let body = r#"{"content":[{"type":"text","text":"cut off"}],"stop_reason":"max_tokens"}"#;
        let e = eval(WireProtocol::AnthropicMessages, body);
        assert!(!e.accepted);
        assert_eq!(e.text, "original");
        assert!(matches!(e.failure, CompletionFailure::OutputLimit));
    }

    #[test]
    fn unparseable_body_is_malformed() {
        for body in ["not json", "{}", r#"{"choices":[]}"#, r#"{"choices":[{"message":{}}]}"#] {
            let e = eval(WireProtocol::OpenAiChat, body);
            assert!(!e.accepted, "body should be malformed: {body}");
            assert_eq!(e.text, "original");
            assert!(matches!(e.failure, CompletionFailure::MalformedResponse));
        }
    }

    #[test]
    fn anthropic_missing_text_block_is_malformed() {
        let body = r#"{"content":[],"stop_reason":"end_turn"}"#;
        let e = eval(WireProtocol::AnthropicMessages, body);
        assert!(!e.accepted);
        assert!(matches!(e.failure, CompletionFailure::MalformedResponse));
    }

    // ---- the two policy steps the macOS head calls one after the other ----
    // `AIPostProcessor.swift` calls `normalize_termination` and then
    // `evaluate_completion` across the boundary, so these drive both exports
    // and every enum conversion they cross.

    fn state(wire_protocol: WireProtocol, reason: Option<&str>) -> CompletionState {
        normalize_termination(wire_protocol, reason.map(str::to_string))
    }

    #[test]
    fn normalize_termination_maps_openai_finish_reasons() {
        assert!(matches!(
            state(WireProtocol::OpenAiChat, Some("stop")),
            CompletionState::Complete
        ));
        assert!(matches!(
            state(WireProtocol::OpenAiChat, Some("length")),
            CompletionState::OutputLimit
        ));
        assert!(matches!(
            state(WireProtocol::OpenAiChat, Some("content_filter")),
            CompletionState::Incomplete
        ));
        // llama-server and other compatible servers can pad or capitalise.
        assert!(matches!(
            state(WireProtocol::OpenAiChat, Some("  STOP ")),
            CompletionState::Complete
        ));
        assert!(matches!(
            state(WireProtocol::OpenAiChat, None),
            CompletionState::Unspecified
        ));
        assert!(matches!(
            state(WireProtocol::OpenAiChat, Some("   ")),
            CompletionState::Unspecified
        ));
    }

    #[test]
    fn normalize_termination_maps_anthropic_stop_reasons() {
        assert!(matches!(
            state(WireProtocol::AnthropicMessages, Some("end_turn")),
            CompletionState::Complete
        ));
        assert!(matches!(
            state(WireProtocol::AnthropicMessages, Some("stop_sequence")),
            CompletionState::Complete
        ));
        assert!(matches!(
            state(WireProtocol::AnthropicMessages, Some("max_tokens")),
            CompletionState::OutputLimit
        ));
        assert!(matches!(
            state(WireProtocol::AnthropicMessages, Some("refusal")),
            CompletionState::Incomplete
        ));
        // An OpenAI reason means nothing on the Anthropic wire.
        assert!(matches!(
            state(WireProtocol::AnthropicMessages, Some("length")),
            CompletionState::Incomplete
        ));
    }

    #[test]
    fn normalize_termination_ignores_the_reason_on_an_unspecified_wire() {
        for reason in [Some("length"), Some("max_tokens"), Some("stop"), None] {
            assert!(
                matches!(
                    state(WireProtocol::Unspecified, reason),
                    CompletionState::Unspecified
                ),
                "reason {reason:?} must not change an unspecified wire"
            );
        }
    }

    fn evaluate(content: &str, state: CompletionState) -> CompletionEvaluation {
        evaluate_completion("raw transcript".to_string(), content.to_string(), state)
    }

    #[test]
    fn evaluate_completion_rejects_every_failing_state_and_keeps_the_original() {
        let wrapped = "<<CLEANED>>Tidy text<<END>>";
        let cases = [
            (CompletionState::OutputLimit, "OutputLimit"),
            (CompletionState::Incomplete, "IncompleteResponse"),
            (CompletionState::Malformed, "MalformedResponse"),
        ];
        for (input, expected) in cases {
            let e = evaluate(wrapped, input);
            assert!(!e.accepted, "{expected} must reject");
            assert_eq!(
                e.text, "raw transcript",
                "{expected} must hand back the original"
            );
            let got = match e.failure {
                CompletionFailure::OutputLimit => "OutputLimit",
                CompletionFailure::IncompleteResponse => "IncompleteResponse",
                CompletionFailure::MalformedResponse => "MalformedResponse",
                _ => "other",
            };
            assert_eq!(got, expected);
        }
    }

    #[test]
    fn evaluate_completion_accepts_complete_and_unspecified_content() {
        let e = evaluate("<<CLEANED>>Tidy text<<END>>", CompletionState::Complete);
        assert!(e.accepted);
        assert_eq!(e.text, "Tidy text");
        assert!(matches!(e.failure, CompletionFailure::None));

        // A server that sends no finish reason still gets its content through.
        let e = evaluate("  Tidy text  ", CompletionState::Unspecified);
        assert!(e.accepted);
        assert_eq!(e.text, "Tidy text");
        assert!(matches!(e.failure, CompletionFailure::None));
    }

    #[test]
    fn evaluate_completion_rejects_leaked_prompt_and_empty_content() {
        let e = evaluate(
            "<<CLEANED>><SCREEN_CONTEXT>secret window title</SCREEN_CONTEXT><<END>>",
            CompletionState::Complete,
        );
        assert!(!e.accepted);
        assert_eq!(e.text, "raw transcript");
        assert!(matches!(e.failure, CompletionFailure::PromptLeakage));

        let e = evaluate("<<CLEANED>>   <<END>>", CompletionState::Complete);
        assert!(!e.accepted);
        assert_eq!(e.text, "raw transcript");
        assert!(matches!(e.failure, CompletionFailure::EmptyCleanedText));
    }

    #[test]
    fn json_path_reports_incomplete_leakage_and_empty_failures() {
        let e = eval(
            WireProtocol::OpenAiChat,
            r#"{"choices":[{"message":{"content":"<<CLEANED>>Hi<<END>>"},"finish_reason":"content_filter"}]}"#,
        );
        assert!(!e.accepted);
        assert!(matches!(e.failure, CompletionFailure::IncompleteResponse));

        let e = eval(
            WireProtocol::AnthropicMessages,
            r#"{"content":[{"type":"text","text":"<APPLICATION_CONTEXT>Mail</APPLICATION_CONTEXT>"}],"stop_reason":"end_turn"}"#,
        );
        assert!(!e.accepted);
        assert_eq!(e.text, "original");
        assert!(matches!(e.failure, CompletionFailure::PromptLeakage));

        let e = eval(
            WireProtocol::Unspecified,
            r#"{"choices":[{"message":{"content":"<<CLEANED>><<END>>"},"finish_reason":"length"}]}"#,
        );
        // Unspecified ignores `length`, so the empty content is the failure.
        assert!(!e.accepted);
        assert!(matches!(e.failure, CompletionFailure::EmptyCleanedText));
    }

    #[test]
    fn normalize_then_evaluate_matches_the_macos_call_sequence() {
        let s = state(WireProtocol::OpenAiChat, Some("length"));
        let e = evaluate_completion("raw".to_string(), "<<CLEANED>>half".to_string(), s);
        assert!(!e.accepted);
        assert_eq!(e.text, "raw");
        assert!(matches!(e.failure, CompletionFailure::OutputLimit));

        let s = state(WireProtocol::OpenAiChat, Some("stop"));
        let e = evaluate_completion("raw".to_string(), "<<CLEANED>>Done.<<END>>".to_string(), s);
        assert!(e.accepted);
        assert_eq!(e.text, "Done.");
    }
}
