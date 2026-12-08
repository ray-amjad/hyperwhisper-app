//! Conformance-vector test for streamed (SSE) post-processing reply lines.
//!
//! Replays `shared-conformance/llm-stream-vectors.json` through the export
//! (`lines`) and through the whole-stream fold in `hw_net::llm_stream`
//! (`streams`), the fold the macOS head runs over the same lines.

use std::path::PathBuf;

use hw_net::llm_stream::fold_llm_stream;
use hyperwhisper_core::ffi_llm_stream::{llm_parse_stream_line, HwLlmStreamLine};
use serde::Deserialize;

fn read(name: &str) -> String {
    let path = PathBuf::from(env!("CARGO_MANIFEST_DIR"))
        .join("../../../shared-conformance")
        .join(name);
    std::fs::read_to_string(&path).unwrap_or_else(|e| panic!("read {}: {e}", path.display()))
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct LineVector {
    name: String,
    line: String,
    expect: String,
    #[serde(default)]
    content: Option<String>,
    #[serde(default)]
    finish_reason: Option<String>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct StreamVector {
    name: String,
    lines: Vec<String>,
    text: String,
    finish_reason: Option<String>,
    saw_terminator: bool,
}

#[derive(Deserialize)]
struct File {
    lines: Vec<LineVector>,
    streams: Vec<StreamVector>,
}

#[test]
fn lines_and_streams() {
    let file: File = serde_json::from_str(&read("llm-stream-vectors.json")).expect("parse");
    assert!(file.lines.len() >= 30);
    for v in &file.lines {
        let want = match v.expect.as_str() {
            "ignore" => HwLlmStreamLine::Ignore,
            "done" => HwLlmStreamLine::Done,
            "chunk" => HwLlmStreamLine::Chunk {
                content: v.content.clone(),
                finish_reason: v.finish_reason.clone(),
            },
            other => panic!("{}: unknown expect {other}", v.name),
        };
        assert_eq!(llm_parse_stream_line(v.line.clone()), want, "{}", v.name);
    }
    for s in &file.streams {
        let got = fold_llm_stream(s.lines.iter().map(String::as_str));
        assert_eq!(got.text, s.text, "{}", s.name);
        assert_eq!(got.finish_reason, s.finish_reason, "{}", s.name);
        assert_eq!(got.saw_terminator, s.saw_terminator, "{}", s.name);
    }
}
