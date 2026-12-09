//! `hw-core` — the single UniFFI surface for the HyperWhisper shared Rust core.
//!
//! Every platform (macOS/iOS Swift, Windows C#, Android Kotlin) links exactly
//! one artifact built from this crate (`libhyperwhisper_core.{a,so}` /
//! `hyperwhisper_core.dll`) and consumes the bindings generated from the
//! `#[uniffi::export]` items below.
//!
//! Milestone 0 exposes only the phonetic encoder (proving the UniFFI pipeline
//! end-to-end against the existing feature). Later milestones re-export
//! `hw-text`, `hw-net`, `hw-license`, `hw-backup` and `hw-catalog` here.

// Sets the binding namespace to `hyperwhisper_core`, so the generators emit
// `hyperwhisper_core.swift` / `hyperwhisper_core.cs` / Kotlin package
// `hyperwhisper_core`, matching the artifact name.
uniffi::setup_scaffolding!("hyperwhisper_core");

// hw-core is split into per-leaf FFI submodules for organization; this stays
// the single integration crate (`setup_scaffolding!` lives here in lib.rs).
//
// The no-speech audio diagnostic, shared by Windows and macOS (#291).
mod ffi_audio;
// The silent-microphone warning rule (#2411) and the trailing-silence trim
// (#1503), shared by all three heads. Public so
// `tests/audio_policy_vectors.rs` can drive these functions directly.
pub mod ffi_audio_policy;
// Public for the same reason as `ffi_catalog` below: the backup conformance
// vectors (`shared-conformance/backup-vectors.json`) are driven from these
// functions by an integration test.
pub mod ffi_backup;
// Public so `tests/catalog_vectors.rs` can build the golden conformance vectors
// from the same functions the bindings export. The FFI items are `pub` either
// way (UniFFI requires it); this only makes the module path reachable in-crate.
pub mod ffi_catalog;
// The cloud attempt driver (piece 11). Public so
// `tests/cloud_attempt_vectors.rs` drives these functions directly.
pub mod ffi_cloud_attempt;
// `tests/cloud_preflight_vectors.rs` drives these functions directly.
pub mod ffi_cloud_preflight;
mod ffi_completion;
// The dictation coordinator (piece 13). Public so
// `tests/dictation_flow_vectors.rs` drives these functions directly.
pub mod ffi_dictation;
// History auto-delete (retention) policy, shared by all three heads. Public
// so `tests/history_retention_vectors.rs` can drive these functions directly.
pub mod ffi_history_retention;
// The push-to-talk state machine, shared by all three heads (#287).
mod ffi_input;
mod ffi_license;
// LLM post-processing request building (#282). Reuses `ffi_net`'s HTTP contract
// records rather than declaring its own, so a post-processing request rides the
// same platform transport a transcription request does.
mod ffi_llm;
// Live-streaming websocket policy and capabilities (#281).
mod ffi_live;
// The live-session reconnect state machine: when a drop reconnects, the
// backoff, and when the session gives up. Public for the same reason as
// `ffi_catalog`: `tests/live_reconnect_vectors.rs` drives it directly.
pub mod ffi_live_reconnect;
// The Local API wire contract — origin guard, bearer token, failure envelope
// (#289). Shared by all three heads.
mod ffi_localapi;
// The default-mode invariant — exactly one default, and its name is fixed
// (#536). Shared by all three heads.
mod ffi_modes;
mod ffi_net;
// The Beider-Morse encoder and the vocabulary matcher above it (#283). Public
// for the same reason as `ffi_catalog`: `tests/golden_phonetic.rs` and
// `tests/phonetic_vectors.rs` drive these functions directly.
pub mod ffi_phonetic;
mod ffi_prompt;
// The shared settings contract (Rust-unification piece 4): the registry of
// shared settings, validation and per-platform spelling. Public for the same
// reason as `ffi_catalog`: `tests/settings_contract_vectors.rs` drives these
// functions directly.
pub mod ffi_settings;
// The canonical settings document the .NET heads store (Rust-unification
// piece 5). Public for `tests/settings_storage_vectors.rs`.
pub mod ffi_settings_document;
// The appcast release-notes HTML parser, shared by macOS and Windows (#284).
mod ffi_releasenotes;
// The shortcut recorder rules (#628, #1474, #1631, #2114), shared by all three
// heads. Public so `tests/shortcut_rules_vectors.rs` can drive these functions
// directly.
pub mod ffi_shortcut_rules;
// The home statistics formulas, shared by all three heads (#285). Public for
// the same reason as `ffi_catalog`: `tests/stats_vectors.rs` drives these
// functions directly.
pub mod ffi_stats;
// The streaming word-agreement engines, shared by macOS and the parakeet
// daemon (#286).
mod ffi_stream;
// Vocabulary import and export as CSV and TXT (#2409), shared by all three
// heads. Public for the same reason as `ffi_catalog`:
// `tests/vocabulary_transfer_vectors.rs` drives these functions directly.
pub mod ffi_vocabulary_transfer;
// Telemetry and log redaction rules (Rust-unification piece 8), shared by all
// three heads. Public for the same reason as `ffi_catalog`:
// `tests/redaction_vectors.rs` drives these functions directly.
pub mod ffi_redaction;
// Retired post-processing model redirects and the live-only cloud-STT ids
// (hw_catalog::model_redirect). Public so `tests/model_redirect_vectors.rs`
// drives these functions directly.
pub mod ffi_model_redirect;
// The BYOK post-processing model picker rows (hw_catalog::pp_model_list).
// Public so `tests/pp_model_list_vectors.rs` drives them directly.
pub mod ffi_pp_model_list;
// Streamed (SSE) post-processing reply lines (hw_net::llm_stream). Public so
// `tests/llm_stream_vectors.rs` drives it directly.
pub mod ffi_llm_stream;
// The local model registry: download URLs, exact sizes and SHA-256 per
// platform. Public so `tests/local_model_vectors.rs` drives it directly.
pub mod ffi_local_models;

// ===========================================================================
// hw-text (Milestone 1): pure text logic. Thin wrappers over the dep-free
// `hw-text` crate; the FFI-facing enum is mirrored here so `hw-text` stays
// dependency-light (regex only).
// ===========================================================================

/// Where the caret sits relative to sentence boundaries (from the platform's
/// native cursor probe). Mirrors `hw_text::CursorContext`.
#[derive(uniffi::Enum)]
pub enum CursorContext {
    StartOfSentence,
    MidSentence,
    Unknown,
}

impl From<CursorContext> for hw_text::CursorContext {
    fn from(c: CursorContext) -> Self {
        match c {
            CursorContext::StartOfSentence => hw_text::CursorContext::StartOfSentence,
            CursorContext::MidSentence => hw_text::CursorContext::MidSentence,
            CursorContext::Unknown => hw_text::CursorContext::Unknown,
        }
    }
}

/// Lowercase a stray leading capital when inserting mid-sentence (guards
/// acronyms and first-person pronouns).
#[uniffi::export]
pub fn apply_autocapitalize(text: String, context: CursorContext) -> String {
    hw_text::apply_autocapitalize(&text, context.into())
}

/// Append a language-aware trailing space for consecutive transcriptions.
#[uniffi::export]
pub fn append_trailing_space(text: String, mode_language: String) -> String {
    hw_text::append_trailing_space(&text, &mode_language)
}

/// Detect whether text is primarily CJK (no word spaces).
#[uniffi::export]
pub fn contains_cjk(text: String) -> bool {
    hw_text::contains_cjk(&text)
}

/// Detect whether text is primarily written in a continuous script (no word
/// spaces): CJK plus Thai.
///
/// The text-side half of the segment-join policy (issue #286). Callers resolve a
/// declared language through [`is_no_space_language`] and fall back to this when
/// the language is `"auto"` — which is what the hosts pass most of the time. It
/// covers Thai, which `contains_cjk` cannot, so the fallback agrees with the
/// language table for every code in it.
#[uniffi::export]
pub fn is_continuous_script(text: String) -> bool {
    hw_text::is_continuous_script(&text)
}

/// Whether a language code is written without spaces between words.
///
/// The join policy for concatenated transcription segments (issue #286): the
/// parakeet daemon and the Linux live-delivery path both pick `""` versus `" "`
/// from this, instead of each keeping its own table. Case-insensitive, with a
/// two-character prefix fallback for regional variants (`"zh-CN"` → `"zh"`).
#[uniffi::export]
pub fn is_no_space_language(language_code: String) -> bool {
    hw_text::is_no_space_language(&language_code)
}

/// Replace a single vocabulary word with its replacement (whole-word,
/// case-insensitive, literal replacement). Per-item primitive — the platform
/// loops its vocabulary list.
#[uniffi::export]
pub fn apply_hardened_replacement(text: String, word: String, replacement: String) -> String {
    hw_text::apply_hardened_replacement(&text, &word, &replacement)
}

/// Extract `<<CLEANED>>…<<END>>`-wrapped text from a post-processing response
/// (strict: empty if no start marker).
#[uniffi::export]
pub fn extract_cleaned_from_wrapped(text: String) -> String {
    hw_text::extract_cleaned_from_wrapped(&text)
}

/// Lenient wrapper handling for plain transcription text: extract wrapped content
/// if present, else return the text (stray end-tags stripped). For raw-transcript
/// sites where the strict `extract_cleaned_from_wrapped` would wipe a valid result.
#[uniffi::export]
pub fn strip_wrapper_markers(text: String) -> String {
    hw_text::strip_wrapper_markers(&text)
}

/// Remove Whisper's non-speech markers (a blank-audio tag, `(silence)`,
/// `[inaudible]`, `[ Music ]`, `(applause)` and kin) and trim. Marker-only input
/// returns `""`; a bracket the speaker dictated survives. One rule for every
/// head (issue #1811); cases in `shared-conformance/whisper-marker-vectors.json`.
#[uniffi::export]
pub fn strip_whisper_non_speech_markers(text: String) -> String {
    hw_text::strip_whisper_non_speech_markers(&text)
}

/// Streaming-display sanitizer: content after the first start marker, markers stripped.
#[uniffi::export]
pub fn sanitize_streaming_buffer(buffer: String) -> String {
    hw_text::sanitize_streaming_buffer(&buffer)
}

/// Remove a single trailing period (preserves an ellipsis).
#[uniffi::export]
pub fn remove_trailing_period(text: String) -> String {
    hw_text::remove_trailing_period(&text)
}

/// Remove English filler words ("uh", "um", "er"); other languages untouched.
#[uniffi::export]
pub fn remove_filler_words(text: String, language: Option<String>) -> String {
    hw_text::remove_filler_words(&text, language.as_deref())
}

/// Replace the spoken "new line" command with a paragraph break.
#[uniffi::export]
pub fn process_voice_commands(text: String) -> String {
    hw_text::process_voice_commands(&text)
}

/// Final cleanup before saving a completed streaming session.
#[uniffi::export]
pub fn finalize_streaming_text(text: String) -> String {
    hw_text::finalize_streaming_text(&text)
}

// ===========================================================================
// KeyValueStore foreign trait (platform-implemented persistence).
//
// `hw-license` needs native persistence: Rust holds the license/usage logic but
// the platform owns where bytes live (UserDefaults / Keychain on Apple,
// Credential Manager / JSON on Windows). UniFFI models this as a *foreign trait*
// (callback interface) — the platform implements it, Rust calls back. The
// `ffi_license` module's `KvAdapter` bridges this to the leaf crate's plain
// `hw_license::KeyValueStore` trait. (Validated end-to-end via a binding-gen
// spike before the license wrappers were written.)
// ===========================================================================

/// Native key-value persistence implemented by the platform (callback
/// interface). Keys/values are plain strings; `get` returns `None` for a missing
/// key. Mirrors `hw_license::KeyValueStore`.
#[uniffi::export(with_foreign)]
pub trait KeyValueStore: Send + Sync {
    fn get(&self, key: String) -> Option<String>;
    fn set(&self, key: String, value: String);
    fn delete(&self, key: String);
}

#[cfg(test)]
mod tests {
    //! The text exports above are one-line forwards to `hw_text`. These pin
    //! that each one reaches the right leaf function with its arguments in the
    //! right order, and that `CursorContext` maps each variant to its twin.
    use super::*;

    #[test]
    fn only_mid_sentence_lowercases_a_leading_capital() {
        assert_eq!(
            apply_autocapitalize("Hello there".to_string(), CursorContext::MidSentence),
            "hello there"
        );
        assert_eq!(
            apply_autocapitalize("Hello there".to_string(), CursorContext::StartOfSentence),
            "Hello there"
        );
        assert_eq!(
            apply_autocapitalize("Hello there".to_string(), CursorContext::Unknown),
            "Hello there"
        );
    }

    #[test]
    fn the_trailing_space_depends_on_the_mode_language() {
        assert_eq!(
            append_trailing_space("Hello".to_string(), "en".to_string()),
            "Hello "
        );
        // Latin text in a Japanese mode: the mode's language decides, not the
        // script, so no space is added.
        assert_eq!(
            append_trailing_space("Hello".to_string(), "ja".to_string()),
            "Hello"
        );
    }

    #[test]
    fn the_script_probes_tell_cjk_from_thai_from_latin() {
        assert!(contains_cjk("你好世界".to_string()));
        assert!(!contains_cjk("สวัสดีครับ".to_string()));
        assert!(is_continuous_script("สวัสดีครับ".to_string()));
        assert!(!is_continuous_script("hello world".to_string()));
        assert!(is_no_space_language("ja".to_string()));
        assert!(!is_no_space_language("en".to_string()));
    }

    #[test]
    fn a_hardened_replacement_takes_the_word_then_the_replacement() {
        assert_eq!(
            apply_hardened_replacement(
                "ask chat gpt and Chat GPT".to_string(),
                "chat gpt".to_string(),
                "ChatGPT".to_string(),
            ),
            "ask ChatGPT and ChatGPT"
        );
    }

    #[test]
    fn the_wrapper_helpers_differ_on_unwrapped_text() {
        let wrapped = "noise <<CLEANED>> Hello world <<END>> tail".to_string();
        assert_eq!(extract_cleaned_from_wrapped(wrapped.clone()), "Hello world");
        assert_eq!(strip_wrapper_markers(wrapped), "Hello world");
        // No start marker: extraction finds nothing, stripping keeps the text.
        assert_eq!(
            extract_cleaned_from_wrapped("Hello world<<END>>".to_string()),
            ""
        );
        assert_eq!(
            strip_wrapper_markers("Hello world<<END>>".to_string()),
            "Hello world"
        );
    }

    #[test]
    fn whisper_markers_go_and_dictated_brackets_stay() {
        assert_eq!(
            strip_whisper_non_speech_markers(" Hello. [ Music ] (applause)".to_string()),
            "Hello."
        );
        assert_eq!(
            strip_whisper_non_speech_markers("[TODO] (optional)".to_string()),
            "[TODO] (optional)"
        );
    }

    #[test]
    fn a_streaming_buffer_loses_everything_up_to_the_start_marker() {
        assert_eq!(
            sanitize_streaming_buffer("preamble<<CLEANED>>Hello<<END>>".to_string()),
            "Hello"
        );
    }

    #[test]
    fn only_a_single_trailing_period_is_removed() {
        assert_eq!(remove_trailing_period("Done.".to_string()), "Done");
        assert_eq!(remove_trailing_period("Wait...".to_string()), "Wait...");
    }

    #[test]
    fn filler_words_are_removed_only_for_english() {
        assert_eq!(
            remove_filler_words("um I think so".to_string(), Some("en".to_string())),
            "I think so"
        );
        assert_eq!(
            remove_filler_words("um I think so".to_string(), Some("de".to_string())),
            "um I think so"
        );
        assert_eq!(
            remove_filler_words("um I think so".to_string(), None),
            "um I think so"
        );
    }

    #[test]
    fn a_spoken_new_line_becomes_a_paragraph_break() {
        assert_eq!(
            process_voice_commands("first new line second".to_string()),
            "first \n\n second"
        );
    }

    #[test]
    fn finalizing_collapses_runs_of_blank_lines() {
        let out = finalize_streaming_text("one\n\n\n\ntwo".to_string());
        assert_eq!(out, "one\n\ntwo");
    }
}
