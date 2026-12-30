//! LLM post-processing completion policy — the single cross-platform decision
//! for "may this model output replace the user's transcript?".
//!
//! Two steps shared by macOS, Windows, Linux and (via the conformance vectors in
//! `shared-conformance/completion-vectors.json`) the cloud backend:
//!
//! 1. [`normalize_termination`] maps a provider's wire-level finish/stop reason
//!    to a [`CompletionState`]. Missing metadata maps to
//!    [`CompletionState::Unspecified`] and PROCEEDS — custom OpenAI-compatible
//!    servers routinely omit `finish_reason`, and rejecting them would break
//!    every custom-endpoint user.
//! 2. [`evaluate_completion`] gates on that state (`OutputLimit` / `Incomplete`
//!    / `Malformed` never replace the transcript), then applies the same
//!    lenient marker handling as [`crate::strip_wrapper_markers`] with a
//!    distinguishable failure taxonomy for logs/telemetry.
//!
//! The apps then check accepted text with [`cleanup_dropped_content`], since
//! they know whether the selected preset and instructions allow condensation.

use std::collections::HashSet;
use unicode_segmentation::UnicodeSegmentation;

use crate::text_processing::{
    contains_prompt_markers, earliest, strip_all, END_VARIANTS, START_VARIANTS,
};
use crate::Preset;

/// The wire protocol a response's termination metadata is expressed in.
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum WireProtocol {
    /// OpenAI-compatible Chat Completions (`choices[0].finish_reason`).
    OpenAiChat,
    /// Anthropic Messages (`stop_reason`).
    AnthropicMessages,
    /// No trustworthy termination metadata (e.g. in-process LLamaSharp).
    Unspecified,
}

/// Normalized termination state of one model response.
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum CompletionState {
    /// The model stopped naturally.
    Complete,
    /// The model hit its output-token ceiling; the text is truncated.
    OutputLimit,
    /// The model stopped for another abnormal reason (content filter, refusal…).
    Incomplete,
    /// No termination metadata — proceed to text handling (see module docs).
    Unspecified,
    /// The response body could not be parsed at all.
    Malformed,
}

/// Why an evaluation rejected the model output (for logs/telemetry).
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum CompletionFailure {
    None,
    OutputLimit,
    IncompleteResponse,
    MalformedResponse,
    PromptLeakage,
    EmptyCleanedText,
}

/// The policy verdict: `text` is the cleaned content when `accepted`, the
/// untouched original transcript otherwise — callers can always insert `text`.
#[derive(Clone, PartialEq, Eq, Debug)]
pub struct CompletionEvaluation {
    pub accepted: bool,
    pub text: String,
    pub failure: CompletionFailure,
}

/// Map a wire-level finish/stop reason to a [`CompletionState`].
///
/// An empty or whitespace-only reason counts as missing; comparison is
/// case-insensitive (some OpenAI-compatible servers capitalize).
pub fn normalize_termination(wire_protocol: WireProtocol, reason: Option<&str>) -> CompletionState {
    let normalized = reason
        .map(|r| r.trim().to_lowercase())
        .filter(|r| !r.is_empty());
    match wire_protocol {
        WireProtocol::Unspecified => CompletionState::Unspecified,
        WireProtocol::OpenAiChat => match normalized.as_deref() {
            None => CompletionState::Unspecified,
            Some("stop") => CompletionState::Complete,
            Some("length") => CompletionState::OutputLimit,
            Some(_) => CompletionState::Incomplete,
        },
        WireProtocol::AnthropicMessages => match normalized.as_deref() {
            None => CompletionState::Unspecified,
            Some("end_turn") | Some("stop_sequence") => CompletionState::Complete,
            Some("max_tokens") => CompletionState::OutputLimit,
            Some(_) => CompletionState::Incomplete,
        },
    }
}

/// Decide whether `content` may replace `original_transcript`.
///
/// Rejecting states short-circuit; `Complete`/`Unspecified` fall through to the
/// same lenient marker handling as [`crate::strip_wrapper_markers`] (extract the
/// wrapped content when a start-marker variant is present, otherwise strip stray
/// markers), then reject leaked prompt scaffolding on either path, with the
/// leakage and empty outcomes reported as distinct failures instead of a bare
/// empty string.
pub fn evaluate_completion(
    original_transcript: &str,
    content: &str,
    state: CompletionState,
) -> CompletionEvaluation {
    let reject = |failure: CompletionFailure| CompletionEvaluation {
        accepted: false,
        text: original_transcript.to_string(),
        failure,
    };

    match state {
        CompletionState::OutputLimit => reject(CompletionFailure::OutputLimit),
        CompletionState::Incomplete => reject(CompletionFailure::IncompleteResponse),
        CompletionState::Malformed => reject(CompletionFailure::MalformedResponse),
        CompletionState::Complete | CompletionState::Unspecified => {
            // Mirrors `strip_wrapper_markers` (see module docs) — kept in one
            // place via the shared marker tables and helpers.
            let cleaned = match earliest(content, START_VARIANTS, 0) {
                None => strip_all(content.to_string(), END_VARIANTS)
                    .trim()
                    .to_string(),
                Some((start_idx, start_len)) => {
                    let after_start = start_idx + start_len;
                    let inner = match earliest(content, END_VARIANTS, after_start) {
                        Some((end_idx, _)) => &content[after_start..end_idx],
                        None => &content[after_start..],
                    };
                    let result = strip_all(inner.to_string(), START_VARIANTS);
                    strip_all(result, END_VARIANTS).trim().to_string()
                }
            };
            if contains_prompt_markers(&cleaned) {
                reject(CompletionFailure::PromptLeakage)
            } else if cleaned.is_empty() {
                reject(CompletionFailure::EmptyCleanedText)
            } else if cleaned
                .chars()
                .all(|c| matches!(c, '<' | '>' | '/' | '|') || c.is_whitespace())
                && original_transcript
                    .chars()
                    .any(crate::agreement::is_letter_or_digit)
            {
                // A fragment of a wrapper cannot replace words. Spoken punctuation
                // and emoji are still valid answers.
                reject(CompletionFailure::MalformedResponse)
            } else {
                CompletionEvaluation {
                    accepted: true,
                    text: cleaned,
                    failure: CompletionFailure::None,
                }
            }
        }
    }
}

/// Check an otherwise successful cleanup for omitted passages. A user prompt
/// can override the preset (for example to translate or summarize).
pub fn cleanup_dropped_content(
    preset: Preset,
    user_system_prompt: &str,
    original: &str,
    cleaned: &str,
) -> bool {
    if !matches!(preset, Preset::Hyper | Preset::Message)
        || !user_system_prompt.trim().is_empty()
        || original == cleaned
    {
        return false;
    }

    // Compare runs of words, so added prose elsewhere cannot hide a gap.
    // Unicode word boundaries also cover text written without spaces.
    fn words(text: &str) -> impl Iterator<Item = &str> {
        text.unicode_words()
            .filter(|w| !matches!(*w, "um" | "uh" | "er"))
    }
    let normalize = |text: &str| text.to_lowercase().replace('’', "'");
    let original = normalize(original);
    let cleaned = normalize(cleaned);
    let boundaries = ['.', '?', '!', '。', '？', '！', '\n'];
    let mut source = Vec::new();
    let mut sentences = Vec::new();
    for sentence in original.split(boundaries) {
        let start = source.len();
        source.extend(words(sentence));
        if source.len() > start {
            sentences.push(start..source.len());
        }
    }
    let output: Vec<_> = cleaned.split(boundaries).flat_map(words).collect();
    if source == output {
        return false;
    }

    // A common pair ("send the", "in the") elsewhere is weak evidence
    // that a passage survived. Look for three words together, and require
    // three missing words to tolerate small corrections and number formatting.
    let phrases: HashSet<_> = output.windows(3).collect();
    let retained: HashSet<_> = output.iter().copied().collect();
    let missing = |span: &[&str]| {
        span.windows(3).all(|phrase| !phrases.contains(phrase))
            && span.iter().filter(|w| !retained.contains(**w)).count() >= 3
    };

    // Recognizers can omit punctuation entirely. Look for a sustained gap
    // there too, leaving short standalone commands and number formatting alone.
    if source.len() >= 12 && source.windows(10).any(missing) {
        return true;
    }
    if sentences.len() < 2 {
        return false;
    }

    // Even a sentence like "Wait." can reuse every word from elsewhere.
    // Check for a contiguous deletion at a sentence boundary by matching
    // the unchanged prefix and suffix, including when several sentences go.
    let prefix = source
        .iter()
        .zip(&output)
        .take_while(|(a, b)| a == b)
        .count();
    let suffix = source
        .iter()
        .rev()
        .zip(output.iter().rev())
        .take_while(|(a, b)| a == b)
        .count();
    let removed = source.len().saturating_sub(output.len());
    sentences.into_iter().any(|range| {
        let exact_deletion =
            range.len() <= removed && range.start <= prefix && range.start + suffix >= output.len();
        exact_deletion || missing(&source[range])
    })
}

#[cfg(test)]
mod tests {
    use super::cleanup_dropped_content;
    use crate::Preset;

    #[test]
    fn catches_a_missing_ending_or_middle_even_with_other_edits() {
        let start = "We checked the platform and the train still leaves at noon. ".repeat(20);
        let missing = "Do not buy the tickets until we have confirmed the final passenger list.";
        let end = "Send the itinerary tomorrow.";
        let original = format!("{start}{missing} {end}");
        let edited = start
            .replace("platform and", "platform, and")
            .replacen("noon", "12 PM", 1);
        for preset in [Preset::Hyper, Preset::Message] {
            for cleaned in [edited.clone(), format!("{edited}{end}")] {
                assert!(cleanup_dropped_content(preset, "  ", &original, &cleaned));
            }
        }
    }

    #[test]
    fn catches_short_sentences_and_unpunctuated_gaps() {
        for (original, cleaned) in [
            ("Check the calendar. Cancel both reservations. Call me.", "Check the calendar. Call me."),
            ("Send the draft. Send the invoice to the accountant. File the receipt.", "Send the draft. File the receipt."),
            ("Finish the review. Stop. Wait.", "Finish the review."),
            ("Wait for approval. Wait. Then send it.", "Wait for approval. Then send it."),
            ("Finish the review. Do not send it. Send it tomorrow.", "Finish the review. Send it tomorrow."),
            ("check the calendar do not book anything until the passengers confirm their dates call me", "Check the calendar. Call me."),
            ("明天我们一起去公园。请带上雨伞。下午五点见。", "明天我们一起去公园。下午五点见。"),
        ] {
            assert!(cleanup_dropped_content(Preset::Message, "", original, cleaned), "{original}");
        }
    }

    #[test]
    fn allows_reformatting_and_ordinary_corrections() {
        for (original, cleaned) in [
            ("um uh okay", "Okay."),
            ("question mark", "?"),
            ("thumbs up", "👍"),
            ("one two three four five six seven eight nine", "123456789"),
            (
                "Meet at three thirty. Bring the agenda.",
                "Meet at 3:30. Bring the agenda.",
            ),
            (
                "We should meet on Monday, sorry, I mean Tuesday at noon outside the office.",
                "We should meet on Tuesday at noon outside the office.",
            ),
            (
                "Send the drafft. Let's meet on Monday, sorry, I mean Tuesday.",
                "Send the draft! Let’s meet on Tuesday.",
            ),
            (
                "um so the quick brown fox uh jumps over the the lazy dog and then we we go home",
                "So the quick brown fox jumps over the lazy dog, and then we go home.",
            ),
            (
                "Meet at three pm. Bring the agenda.",
                "Meet at 3 PM. Bring the agenda.",
            ),
        ] {
            assert!(
                !cleanup_dropped_content(Preset::Hyper, "", original, cleaned),
                "{original}"
            );
        }
    }

    #[test]
    fn allows_condensing_presets_and_user_overrides() {
        let original = "Check the calendar. Do not book the tickets until we confirm the dates.";
        let cleaned = "Check the calendar.";
        for preset in [
            Preset::Meeting,
            Preset::Note,
            Preset::Mail,
            Preset::Code,
            Preset::Custom,
        ] {
            assert!(!cleanup_dropped_content(preset, "", original, cleaned));
        }
        assert!(!cleanup_dropped_content(
            Preset::Hyper,
            "Summarize",
            original,
            cleaned
        ));
    }
}
