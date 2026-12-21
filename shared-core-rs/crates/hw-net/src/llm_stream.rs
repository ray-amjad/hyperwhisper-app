//! Sans-IO parsing of a streamed (SSE) post-processing reply.
//!
//! The app reads the HTTP body line by line and hands each line here; this
//! module says what the line means. It never touches the network and keeps no
//! state, so the app owns the buffer, the preview updates and the decision of
//! when to stop reading.
//!
//! Only the OpenAI-compatible chat-completions stream is understood
//! (`data: {"choices":[{"delta":{"content":"…"},"finish_reason":null}]}` and
//! the `data: [DONE]` terminator). That is what llama-server (the local LLM)
//! and the OpenAI-compatible endpoints of OpenAI, Gemini, Groq, xAI, Cerebras
//! and Mistral send. Anthropic's native Messages stream (`event:` lines and
//! `content_block_delta` objects) is not parsed: no head streams Anthropic,
//! and its lines come back as [`LlmStreamLine::Ignore`].
//!
//! Ported from macOS `AIPostProcessor.performAIPostProcessingStreaming`.
//! A chunk can carry its last content delta AND `finish_reason` together
//! (Gemini's OpenAI layer and llama.cpp coalesce them), so a chunk reports
//! both and the caller appends the content before it acts on the finish.

use serde_json::Value;

/// What one line of a streamed reply means.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum LlmStreamLine {
    /// A comment, a blank line, a non-`data:` field (`event:`, `id:`), a
    /// payload that is not a JSON object, or a chunk with neither content nor
    /// a finish reason. Skip it.
    Ignore,
    /// `data: [DONE]`: the stream is over.
    Done,
    /// A chat-completions chunk. `content` is `choices[0].delta.content` when
    /// it is a non-empty string; `finish_reason` is `choices[0].finish_reason`
    /// when it is a non-empty string. At least one is set.
    Chunk {
        content: Option<String>,
        finish_reason: Option<String>,
    },
}

/// Horizontal whitespace, as Foundation's `CharacterSet.whitespaces` (tab and
/// the Unicode space separators; no line breaks).
fn is_horizontal_space(c: char) -> bool {
    c.is_whitespace()
        && !matches!(
            c,
            '\n' | '\r' | '\u{0B}' | '\u{0C}' | '\u{85}' | '\u{2028}' | '\u{2029}'
        )
}

fn non_empty_str(value: Option<&Value>) -> Option<String> {
    value
        .and_then(Value::as_str)
        .filter(|s| !s.is_empty())
        .map(str::to_string)
}

/// Parses one line of a streamed reply (without its line break).
pub fn parse_llm_stream_line(line: &str) -> LlmStreamLine {
    if line.starts_with(':') || line.trim().is_empty() {
        return LlmStreamLine::Ignore;
    }
    let Some(data) = line.strip_prefix("data:") else {
        return LlmStreamLine::Ignore;
    };
    let data = data.trim_matches(is_horizontal_space);
    if data == "[DONE]" {
        return LlmStreamLine::Done;
    }
    let Ok(Value::Object(obj)) = serde_json::from_str::<Value>(data) else {
        return LlmStreamLine::Ignore;
    };
    // Every element must be an object, as Swift's `as? [[String: Any]]` cast
    // required, and there must be a first one.
    let Some(Value::Array(choices)) = obj.get("choices") else {
        return LlmStreamLine::Ignore;
    };
    if !choices.iter().all(Value::is_object) {
        return LlmStreamLine::Ignore;
    }
    let Some(first) = choices.first() else {
        return LlmStreamLine::Ignore;
    };
    let content = first
        .get("delta")
        .filter(|d| d.is_object())
        .and_then(|d| non_empty_str(d.get("content")));
    let finish_reason = non_empty_str(first.get("finish_reason"));
    if content.is_none() && finish_reason.is_none() {
        return LlmStreamLine::Ignore;
    }
    LlmStreamLine::Chunk {
        content,
        finish_reason,
    }
}

/// The text a whole stream assembles to, the way the macOS head folds it:
/// content is appended until the first `finish_reason` (the chunk that
/// carries it still counts), and reading stops at `[DONE]`.
#[derive(Debug, Clone, PartialEq, Eq, Default)]
pub struct LlmStreamSummary {
    pub text: String,
    pub finish_reason: Option<String>,
    /// `[DONE]` or a `finish_reason` was seen. A stream that ends without one
    /// was cut off.
    pub saw_terminator: bool,
}

/// Folds every line of a stream into its [`LlmStreamSummary`].
pub fn fold_llm_stream<'a>(lines: impl IntoIterator<Item = &'a str>) -> LlmStreamSummary {
    let mut summary = LlmStreamSummary::default();
    let mut content_done = false;
    for line in lines {
        match parse_llm_stream_line(line) {
            LlmStreamLine::Ignore => {}
            LlmStreamLine::Done => {
                summary.saw_terminator = true;
                break;
            }
            LlmStreamLine::Chunk {
                content,
                finish_reason,
            } => {
                if let (false, Some(content)) = (content_done, content) {
                    summary.text.push_str(&content);
                }
                if let Some(reason) = finish_reason {
                    summary.finish_reason = Some(reason);
                    summary.saw_terminator = true;
                    content_done = true;
                }
            }
        }
    }
    summary
}

#[cfg(test)]
mod tests {
    use super::*;

    fn chunk(content: Option<&str>, finish: Option<&str>) -> LlmStreamLine {
        LlmStreamLine::Chunk {
            content: content.map(str::to_string),
            finish_reason: finish.map(str::to_string),
        }
    }

    #[test]
    fn lines() {
        assert_eq!(parse_llm_stream_line(""), LlmStreamLine::Ignore);
        assert_eq!(parse_llm_stream_line(": keep-alive"), LlmStreamLine::Ignore);
        assert_eq!(parse_llm_stream_line("data: [DONE]"), LlmStreamLine::Done);
        assert_eq!(parse_llm_stream_line("data:[DONE] \t"), LlmStreamLine::Done);
        assert_eq!(parse_llm_stream_line("DATA: [DONE]"), LlmStreamLine::Ignore);
        assert_eq!(
            parse_llm_stream_line(r#"data: {"choices":[{"delta":{"content":"Hi"},"finish_reason":"stop"}]}"#),
            chunk(Some("Hi"), Some("stop"))
        );
        assert_eq!(
            parse_llm_stream_line(r#"data: {"choices":[{"delta":{"content":""},"finish_reason":null}]}"#),
            LlmStreamLine::Ignore
        );
        assert_eq!(
            parse_llm_stream_line(r#"data: {"choices":[{"delta":{"content":"a"}}, 3]}"#),
            LlmStreamLine::Ignore
        );
    }

    #[test]
    fn fold_keeps_the_coalesced_last_delta_and_drops_late_content() {
        let summary = fold_llm_stream([
            r#"data: {"choices":[{"delta":{"content":"Hello"}}]}"#,
            r#"data: {"choices":[{"delta":{"content":" world"},"finish_reason":"stop"}]}"#,
            r#"data: {"choices":[{"delta":{"content":"!!"}}]}"#,
            "data: [DONE]",
            r#"data: {"choices":[{"delta":{"content":"after"}}]}"#,
        ]);
        assert_eq!(summary.text, "Hello world");
        assert_eq!(summary.finish_reason.as_deref(), Some("stop"));
        assert!(summary.saw_terminator);
    }
}
