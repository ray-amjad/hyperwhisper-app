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

use std::collections::{HashMap, HashSet};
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
            // Only AI responses get the broader echo check. Raw transcription
            // can legitimately include literal transcript delimiters.
            let upper = cleaned.to_ascii_uppercase();
            if contains_prompt_markers(&upper)
                || upper.contains("--TRANSCRIPT--")
                || upper.contains("--ENDTRANSCRIPT--")
            {
                reject(CompletionFailure::PromptLeakage)
            } else if cleaned.is_empty() {
                reject(CompletionFailure::EmptyCleanedText)
            } else if cleaned
                .chars()
                .all(|c| matches!(c, '<' | '>' | '/' | '|') || c.is_whitespace())
                && original_transcript
                    .chars()
                    .any(is_letter_or_digit)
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
    fn words(text: &str) -> Vec<&str> {
        const DIGITS: [&str; 10] = [
            "zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine",
        ];
        const TEENS: [&str; 10] = [
            "ten",
            "eleven",
            "twelve",
            "thirteen",
            "fourteen",
            "fifteen",
            "sixteen",
            "seventeen",
            "eighteen",
            "nineteen",
        ];
        const TENS: [&str; 8] = [
            "twenty", "thirty", "forty", "fifty", "sixty", "seventy", "eighty", "ninety",
        ];
        let mut words = Vec::new();
        let mut tokens = text.split(',').flat_map(str::unicode_words).peekable();
        while let Some(word) = tokens.next() {
            if matches!(word, "um" | "uh" | "er") {
                continue;
            }
            // A repair cue can otherwise supply three missing words on its own.
            if matches!(word, "mean" | "meant") && words.last() == Some(&"i") {
                words.pop();
                if words.last() == Some(&"sorry") {
                    words.pop();
                }
                continue;
            }
            // Compare individual digits regardless of grouping or separators.
            if word.bytes().all(|b| b.is_ascii_digit()) {
                words.extend(word.bytes().map(|b| DIGITS[(b - b'0') as usize]));
            } else if let Some(i) = TEENS.iter().position(|&n| n == word) {
                words.extend(["one", DIGITS[i]]);
            } else if let Some(i) = TENS.iter().position(|&n| n == word) {
                words.push(DIGITS[i + 2]);
                if !tokens.peek().is_some_and(|next| DIGITS[1..].contains(next)) {
                    words.push("zero");
                }
            } else if words.last() != Some(&word) || DIGITS.contains(&word) {
                // Collapse stutters and repeated words, preserving repeated digits.
                words.push(word);
            }
        }
        words
    }
    let normalize = |text: &str| text.to_lowercase().replace('’', "'");
    let original = normalize(original);
    let cleaned = normalize(cleaned);
    let boundaries = ['.', '?', '؟', '!', '。', '？', '！', '\n'];
    let mut source = Vec::new();
    let mut sentences = Vec::new();
    let mut repairs = Vec::new();
    for sentence in original.split(boundaries) {
        let start = source.len();
        // Keep the position of an explicit restart before words() removes it.
        let mut cue = sentence.unicode_words().skip_while(|w| *w == "sorry");
        if cue.next() == Some("i") && matches!(cue.next(), Some("mean" | "meant")) {
            repairs.push(start);
        }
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
    // three distinct missing words so repeated fillers count only once.
    let phrases: HashSet<_> = output.windows(3).collect();
    // Record the unique output position and source count. A word repeated
    // in either text cannot reliably tell us where to resume after an edit.
    let mut retained = HashMap::new();
    for (i, &word) in output.iter().enumerate() {
        retained
            .entry(word)
            .and_modify(|(pos, _)| *pos = None)
            .or_insert((Some(i), 0));
    }
    for word in &source {
        if let Some((_, count)) = retained.get_mut(word) {
            *count += 1;
        }
    }

    // A standalone command is eligible only for the long-window check.
    if sentences.len() < 2 {
        sentences.clear();
    }
    // A false start or repeated sentence can straddle a punctuation break.
    sentences.retain(|range| {
        let span = &source[range.clone()];
        !source[..range.start].ends_with(span) && !source[range.end..].starts_with(span)
    });

    // Reserve the matching ending first: "Do not send it. Send it tomorrow."
    // must not match the first "send it" against the surviving sentence.
    let suffix = source
        .iter()
        .rev()
        .zip(output.iter().rev())
        .take_while(|(a, b)| a == b)
        .count();
    let source_end = source.len() - suffix;
    let output = &output[..output.len() - suffix];

    // Only reconsider an isolated sentence between two unchanged passages.
    // A general rewrite can legitimately replace every word of a sentence.
    if let Some(range) = sentences
        .iter()
        .find(|r| r.start >= 3 && r.end == source_end && suffix >= 3)
    {
        if let Some(added) = output.strip_prefix(&source[..range.start]) {
            // An explicit correction survived intact, joined to the preceding
            // sentence. The speaker withdrew the intervening instruction.
            if added == ["and"] && repairs.contains(&source_end) {
                return false;
            }
            if added.len() >= range.len()
                && replaced_prohibition(&source[range.clone()], added, &original)
            {
                return true;
            }
        }
    }

    // Match in order, resuming after each edit. Treat the end as a match
    // to catch a dropped ending.
    let mut pending = sentences.iter().peekable();
    let mut shortened = vec![false; source.len()];
    let (mut left, mut right) = (0, 0);
    for i in 0..=source_end {
        let j = if i == source_end {
            output.len()
        } else if output.get(right) == Some(&source[i]) {
            right
        } else if let Some(&(Some(pos), 1)) = retained.get(source[i]) {
            if pos < right || pos >= output.len() {
                continue;
            }
            pos
        } else {
            continue;
        };
        // Only count absent words in gaps that actually shrank. Spelling
        // substitutions can break every three-word phrase in a window.
        let lost = (i - left).saturating_sub(j - right);
        if lost >= 3 {
            shortened[left..i].fill(true);
        }
        while let Some(range) = pending.next_if(|range| range.end <= i) {
            if range.start >= left && lost >= range.len() {
                return true;
            }
        }
        left = i + 1;
        right = j + 1;
    }

    let missing = |range: std::ops::Range<usize>| {
        let mut absent = HashSet::new();
        source[range.clone()]
            .windows(3)
            .all(|phrase| !phrases.contains(phrase))
            && range.filter(|&i| shortened[i]).any(|i| {
                let word = source[i];
                !retained.contains_key(word) && absent.insert(word) && absent.len() >= 3
            })
    };

    // Recognizers can omit punctuation entirely. Look for a sustained gap
    // there too, leaving short standalone commands and number formatting alone.
    sentences.into_iter().any(missing)
        || (source.len() >= 12 && (0..=source.len() - 10).any(|start| missing(start..start + 10)))
}

// A new instruction to inspect something cannot stand in for a ban on
// taking action. Abstain on other verb changes, which may be paraphrases.
fn replaced_prohibition(sentence: &[&str], added: &[&str], original: &str) -> bool {
    const ACTIONS: &[&str] = &["book", "buy", "cancel", "send", "publish", "delete"];
    const CHECKS: &[&str] = &["check", "review", "verify", "inspect"];
    let action = match sentence {
        ["do", "not", rest @ ..] | ["don't", rest @ ..] => rest,
        _ => return false,
    };
    if action.len() < 3
        || !ACTIONS.contains(&action[0])
        || !matches!(added, ["and", verb, ..] if CHECKS.contains(verb))
    {
        return false;
    }
    let added: HashSet<_> = added.iter().copied().collect();
    !action
        .iter()
        .any(|w| !matches!(*w, "a" | "an" | "the") && added.contains(w))
        && !added.iter().any(|w| {
            w.ends_with("n't") || matches!(*w, "no" | "not" | "never" | "without" | "avoid")
        })
        && !original
            .unicode_words()
            .any(|w| matches!(w, "sorry" | "mean" | "meant" | "actually" | "instead"))
}

/// .NET `char.IsLetterOrDigit`: the letter categories plus `Nd`, not `Nl`/`No`.
fn is_letter_or_digit(c: char) -> bool {
    static RE: std::sync::OnceLock<regex::Regex> = std::sync::OnceLock::new();
    if c.is_ascii() {
        return c.is_ascii_alphanumeric();
    }
    let mut buf = [0u8; 4];
    RE.get_or_init(|| regex::Regex::new(r"^[\p{L}\p{Nd}]$").unwrap())
        .is_match(c.encode_utf8(&mut buf))
}

#[cfg(test)]
mod tests {
    use super::{cleanup_dropped_content, evaluate_completion, CompletionFailure, CompletionState};
    use crate::Preset;

    #[test]
    fn app_marker_checks() {
        use CompletionFailure::{MalformedResponse, PromptLeakage};
        use CompletionState::{Complete, Unspecified};

        for (original, content, state, failure) in [
            (
                "hello world",
                "--TRANSCRIPT--\nhello world\n--ENDTRANSCRIPT--",
                Unspecified,
                PromptLeakage,
            ),
            ("hello", "Hello --EndTranscript--", Complete, PromptLeakage),
            (
                "hello",
                "<<CLEANED>><screen_context>sample</screen_context><<END>>",
                Complete,
                PromptLeakage,
            ),
            ("hello world", "<<", Unspecified, MalformedResponse),
            (
                "７",
                "<<CLEANED>> | / > <<END>>",
                Complete,
                MalformedResponse,
            ),
        ] {
            let result = evaluate_completion(original, content, state);
            assert!(!result.accepted, "{content}");
            assert_eq!(result.failure, failure);
            assert_eq!(result.text, original);
        }
        for (original, content) in [("<<", "<<"), ("question mark", "?"), ("thumbs up", "👍")] {
            let result = evaluate_completion(original, content, Complete);
            assert!(result.accepted, "{content}");
            assert_eq!(result.text, content);
            assert_eq!(result.failure, CompletionFailure::None);
        }
    }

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
    fn catches_a_lost_prohibition_when_the_previous_sentence_grows() {
        for (original, cleaned) in [
            (
                "Open the calendar. Do not book the tickets. Send the itinerary.",
                "Open the calendar and check all the details before lunch. Send the itinerary.",
            ),
            (
                "Find the draft. Don’t publish the article. Call me tomorrow.",
                "Find the draft and review the new figures. Call me tomorrow.",
            ),
        ] {
            for preset in [Preset::Hyper, Preset::Message] {
                assert!(cleanup_dropped_content(preset, "", original, cleaned));
            }
        }
    }

    #[test]
    fn allows_rewording_and_corrections_between_unchanged_sentences() {
        for (original, cleaned) in [
            (
                "Review every item before noon.",
                "check all the details by lunchtime.",
            ),
            (
                "Do not book the tickets.",
                "avoid making any reservations for now.",
            ),
            (
                "Do not book the tickets.",
                "check the dates without buying any passes.",
            ),
            (
                "Do not share the password.",
                "keep your login credentials private.",
            ),
            (
                "Do not overlook a thing.",
                "check every single detail carefully.",
            ),
            (
                "Check the colour and centre alignment.",
                "check the color and center alignment.",
            ),
            (
                "Do not book the tickets. Sorry, I mean check the dates.",
                "check the dates.",
            ),
            (
                "Do not book the tickets, sorry, I mean look it over.",
                "review all the details carefully before we leave.",
            ),
        ] {
            let original = format!("Open the calendar. {original} Send the itinerary.");
            let cleaned = format!("Open the calendar and {cleaned} Send the itinerary.");
            assert!(
                !cleanup_dropped_content(Preset::Hyper, "", &original, &cleaned),
                "{original}"
            );
        }
    }

    #[test]
    fn catches_short_sentences_and_unpunctuated_gaps() {
        for (original, cleaned) in [
            ("We need to talk. Actually wait. Call me tomorrow.", "We should talk. Call me tomorrow."),
            ("We need to talk. Actually wait.", "We should talk."),
            ("Wait for approval. Wait. Then send it tomorrow.", "Wait for confirmation. Then send it today."),
            ("We need to talk. Actually wait. We should wait for them.", "We should talk. We should wait on them."),
            ("Call me on one two three four five six seven eight nine zero tomorrow.", "Call me tomorrow."),
            ("Check the calendar. Cancel both reservations. Call me.", "Check the calendar. Call me."),
            ("Send the draft. Send the invoice to the accountant. File the receipt.", "Send the draft. File the receipt."),
            ("Finish the review. Stop. Wait.", "Finish the review."),
            ("Wait for approval. Wait. Then send it.", "Wait for approval. Then send it."),
            ("Finish the review. Do not send it. Send it tomorrow.", "Finish the review. Send it tomorrow."),
            ("check the calendar do not book anything until the passengers confirm their dates call me", "Check the calendar. Call me."),
            ("check the calendar do not book anything until the passengers confirm their dates call me", "Check the calendar and call me when you get to the office later this afternoon."),
            ("明天我们一起去公园。请带上雨伞。下午五点见。", "明天我们一起去公园。下午五点见。"),
            ("هل راجعت موعد الرحلة؟ هل اتصلت بمكتب الحجز؟ أخبرني بالنتيجة غدا", "هل راجعت موعد الرحلة؟ أخبرني بالنتيجة غدا"),
        ] {
            assert!(cleanup_dropped_content(Preset::Message, "", original, cleaned), "{original}");
        }
    }

    #[test]
    fn allows_reformatting_and_ordinary_corrections() {
        for (original, cleaned) in [
            ("um uh okay", "Okay."),
            ("Please check the colour in the centre of the catalogue before printing.", "Please check the color in the center of the catalog before printing."),
            ("Check the colour in the centre of the catalogue. Print it.", "Check the color in the center of the catalog. Print it."),
            (
                "So like I was like thinking like we could like meet like tomorrow like at noon",
                "So I was thinking we could meet tomorrow at noon",
            ),
            ("Um, uh, er. Send it.", "Send it."),
            ("I. I think we should go.", "I think we should go."),
            ("Please s-s-s-send the the draft. Call me.", "Please send the draft. Call me."),
            ("Let's meet on Monday. Sorry, I mean Tuesday. Bring the agenda.", "Let's meet on Tuesday. Bring the agenda."),
            ("Let's meet at the office, sorry I meant the cafe, sorry I mean the lobby.", "Let's meet at the lobby."),
            ("Call me on one two three four five six seven eight nine zero tomorrow.", "Call me on 1234567890 tomorrow."),
            ("Read one two three four five six seven eight nine zero aloud.", "Read 1,234,567,890 aloud."),
            ("Call me on one two three four five six seven eight nine zero tomorrow.", "Call me on (123) 456-7890 tomorrow."),
            ("Read ten eleven twelve thirteen fourteen fifteen sixteen seventeen eighteen nineteen aloud.", "Read 10 11 12 13 14 15 16 17 18 19 aloud."),
            ("Count twenty one twenty two twenty three twenty four twenty five twenty six twenty seven twenty eight twenty nine thirty.", "Count 21 22 23 24 25 26 27 28 29 30."),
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
