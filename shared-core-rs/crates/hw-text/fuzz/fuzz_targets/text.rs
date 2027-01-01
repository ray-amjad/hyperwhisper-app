//! Fuzz every `hw-text` entry point the macOS transcription path calls over
//! arbitrary input.
//!
//! What this proves: none of them panics. That matters here because the
//! shared-core release profile sets `panic = "abort"` and these run in the
//! middle of a dictation — a panic is the app going away with the user's
//! words in it, not a failed cleanup pass.
//!
//! Run:
//!   cargo +nightly fuzz run text -- -max_total_time=300
//!
//! CI never runs this. See fuzz/Cargo.toml for why this package sits outside
//! the shared-core workspace.

#![no_main]

use libfuzzer_sys::fuzz_target;

use hw_text::{
    apply_autocapitalize, apply_hardened_replacement, extract_cleaned_from_wrapped,
    finalize_streaming_text, process_voice_commands, remove_filler_words, remove_trailing_period,
    sanitize_streaming_buffer, strip_whisper_non_speech_markers, strip_wrapper_markers,
    CursorContext,
};

/// Carve one fuzz input into text / language / vocabulary word / replacement.
/// `\0` is the field separator so a newline can live inside the transcript
/// (voice-command and filler tests need one).
fn carve(data: &[u8]) -> (String, String, String, String) {
    let decoded = String::from_utf8_lossy(data);
    let mut fields = decoded.split('\u{0}');
    let text = fields.next().unwrap_or("").to_owned();
    let language = fields.next().unwrap_or("").to_owned();
    let word = fields.next().unwrap_or("").to_owned();
    let replacement = fields.next().unwrap_or("").to_owned();
    (text, language, word, replacement)
}

fuzz_target!(|data: &[u8]| {
    let (text, language, word, replacement) = carve(data);
    let lang = if language.is_empty() {
        None
    } else {
        Some(language.as_str())
    };

    for context in [
        CursorContext::StartOfSentence,
        CursorContext::MidSentence,
        CursorContext::Unknown,
    ] {
        let once = apply_autocapitalize(&text, context);
        let again = apply_autocapitalize(&text, context);
        assert_eq!(once, again, "apply_autocapitalize is not pure");
    }

    let cleaned = extract_cleaned_from_wrapped(&text);
    assert_eq!(cleaned, extract_cleaned_from_wrapped(&text));

    let stripped = strip_wrapper_markers(&text);
    assert_eq!(stripped, strip_wrapper_markers(&text));

    let streaming = sanitize_streaming_buffer(&text);
    assert_eq!(streaming, sanitize_streaming_buffer(&text));

    let period = remove_trailing_period(&text);
    assert_eq!(period, remove_trailing_period(&text));
    assert!(
        period.len() <= text.len(),
        "remove_trailing_period grew the string"
    );

    let fillers = remove_filler_words(&text, lang);
    assert_eq!(fillers, remove_filler_words(&text, lang));
    let lang_lower = language.to_lowercase();
    if !(lang_lower == "en" || lang_lower.starts_with("en-")) {
        assert_eq!(
            fillers, text,
            "remove_filler_words must be a no-op off English"
        );
    }

    let commands = process_voice_commands(&text);
    assert_eq!(commands, process_voice_commands(&text));

    let finalized = finalize_streaming_text(&text);
    assert_eq!(finalized, finalize_streaming_text(&text));

    let markers = strip_whisper_non_speech_markers(&text);
    assert_eq!(markers, strip_whisper_non_speech_markers(&text));

    let replaced = apply_hardened_replacement(&text, &word, &replacement);
    assert_eq!(
        replaced,
        apply_hardened_replacement(&text, &word, &replacement)
    );
    if word.trim().is_empty() || replacement.trim().is_empty() {
        assert_eq!(replaced, text, "empty word/replacement must be a no-op");
    }

    let _ = hw_text::append_trailing_space(&text, lang.unwrap_or(""));
    let _ = hw_text::contains_cjk(&text);
    let _ = hw_text::is_continuous_script(&text);
    let _ = hw_text::is_no_space_language(lang.unwrap_or(""));
});
