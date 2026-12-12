//! UniFFI surface for parsing a streamed (SSE) post-processing reply
//! (`hw_net::llm_stream`). The head reads the body line by line and keeps the
//! buffer; Rust says what each line means.

use hw_net::llm_stream::{self, LlmStreamLine};

/// What one line of a streamed post-processing reply means.
#[derive(uniffi::Enum, Clone, Debug, PartialEq, Eq)]
pub enum HwLlmStreamLine {
    /// Skip it (comment, blank, `event:` line, not a JSON object, or a chunk
    /// with neither content nor a finish reason).
    Ignore,
    /// `data: [DONE]`: the stream is over.
    Done,
    /// A chat-completions chunk; at least one field is set. Append `content`
    /// before acting on `finish_reason`: one chunk can carry both.
    Chunk {
        content: Option<String>,
        finish_reason: Option<String>,
    },
}

impl From<LlmStreamLine> for HwLlmStreamLine {
    fn from(line: LlmStreamLine) -> Self {
        match line {
            LlmStreamLine::Ignore => Self::Ignore,
            LlmStreamLine::Done => Self::Done,
            LlmStreamLine::Chunk {
                content,
                finish_reason,
            } => Self::Chunk {
                content,
                finish_reason,
            },
        }
    }
}

/// Parses one line (without its line break) of an OpenAI-compatible
/// chat-completions SSE stream.
#[uniffi::export]
pub fn llm_parse_stream_line(line: String) -> HwLlmStreamLine {
    llm_stream::parse_llm_stream_line(&line).into()
}
