//! Golden parity tests for hw-text. Values are the unified cross-platform
//! behaviour captured from the current macOS/Windows implementations (and, for
//! filler words, the existing macOS `TranscriptionFillerWordTests`). Where the
//! two platforms diverged, the comment records which behaviour was adopted.

use hw_text::*;

// ---- smart spacing / CJK -------------------------------------------------

#[test]
fn cjk_detection() {
    assert!(!contains_cjk("Hello world."));
    assert!(contains_cjk("今日はいい天気ですね。"));
    assert!(contains_cjk("これはtestです")); // mixed, still >30% CJK
    assert!(!contains_cjk(""));
    assert!(!contains_cjk("   ...   ")); // only ws + punctuation
}

#[test]
fn trailing_space() {
    assert_eq!(append_trailing_space("Hello world.", "en"), "Hello world. ");
    assert_eq!(append_trailing_space("今日はいい天気ですね。", "ja"), "今日はいい天気ですね。");
    assert_eq!(append_trailing_space("今日はいい天気ですね。", "auto"), "今日はいい天気ですね。");
    assert_eq!(append_trailing_space("Hello world.", "auto"), "Hello world. ");
    assert_eq!(append_trailing_space("Hello world. ", "en"), "Hello world. "); // already spaced
    assert_eq!(append_trailing_space("", "en"), "");
    assert_eq!(append_trailing_space("text", "zh-CN"), "text"); // prefix match zh
}

/// The mode language is compared case-insensitively. The Windows table used
/// `StringComparer.OrdinalIgnoreCase`, so `"JA"` must stay a no-space language
/// when Windows moves onto this core.
#[test]
fn trailing_space_language_is_case_insensitive() {
    // exact match, upper case
    assert_eq!(append_trailing_space("今日はいい天気ですね。", "JA"), "今日はいい天気ですね。");
    assert_eq!(append_trailing_space("text", "KO"), "text");
    // exact match, mixed case (the table entry is itself mixed case)
    assert_eq!(append_trailing_space("text", "zh-hant"), "text");
    assert_eq!(append_trailing_space("text", "ZH-HANT"), "text");
    // prefix match, upper case
    assert_eq!(append_trailing_space("text", "ZH-CN"), "text");
    // "auto" is a code like any other
    assert_eq!(append_trailing_space("今日はいい天気ですね。", "AUTO"), "今日はいい天気ですね。");
    assert_eq!(append_trailing_space("Hello world.", "Auto"), "Hello world. ");
    // a space-delimited language still gets its space
    assert_eq!(append_trailing_space("Hello world.", "EN"), "Hello world. ");
    assert_eq!(append_trailing_space("Hallo Welt.", "DE"), "Hallo Welt. ");
}

/// `is_no_space_language` is the exported join policy (issue #286): the parakeet
/// daemon and the Linux live-delivery path pick `""` versus `" "` from it rather
/// than each keeping its own table.
#[test]
fn no_space_language_table() {
    // The codes the parakeet daemons already had.
    for code in ["ja", "zh", "ko", "yue"] {
        assert!(is_no_space_language(code), "{code} should be no-space");
    }
    // The codes the daemons gain by moving onto this table.
    for code in ["th", "zh-TW", "zh-Hans", "zh-Hant"] {
        assert!(is_no_space_language(code), "{code} should be no-space");
    }
    // Space-delimited languages, and the two "no language declared" spellings.
    for code in ["en", "de", "fr", "es", "ru", "ar", "auto", "", "  "] {
        assert!(!is_no_space_language(code), "{code:?} should be spaced");
    }
}

#[test]
fn no_space_language_is_case_insensitive_and_prefix_matched() {
    // Case-insensitive, mirroring the Windows `OrdinalIgnoreCase` table.
    assert!(is_no_space_language("JA"));
    assert!(is_no_space_language("KO"));
    assert!(is_no_space_language("ZH-HANT"));
    assert!(is_no_space_language("zh-hant"));
    assert!(is_no_space_language("YUE"));
    // Two-character prefix fallback for regional variants.
    assert!(is_no_space_language("zh-CN"));
    assert!(is_no_space_language("ZH-CN"));
    assert!(is_no_space_language("ja-JP"));
    assert!(is_no_space_language("ko-KR"));
    // The prefix rule must not drag in an unrelated language that happens to
    // share no prefix with the table.
    assert!(!is_no_space_language("en-US"));
    assert!(!is_no_space_language("yu")); // "yue" is an exact entry, not a prefix
    // Surrounding whitespace is ignored, so a raw settings value still resolves.
    assert!(is_no_space_language("  ja  "));
    assert!(!is_no_space_language("  en  "));
}

/// `is_continuous_script` is the text-side half of the join policy: what the
/// callers fall back to when the language is `"auto"`. It must agree with
/// `is_no_space_language` for the SCRIPT of every code in that table — Thai
/// included, which is why it is not `contains_cjk`.
#[test]
fn continuous_script_covers_every_no_space_language() {
    // ja / zh / yue — kana and Han.
    assert!(is_continuous_script("こんにちは"));
    assert!(is_continuous_script("世界"));
    assert!(is_continuous_script("今日はいい天気ですね。"));
    // ko — Hangul is inside the CJK range table.
    assert!(is_continuous_script("안녕하세요"));
    // th — Thai is NOT CJK, and this is the case `contains_cjk` gets wrong.
    assert!(!contains_cjk("สวัสดีครับ"));
    assert!(is_continuous_script("สวัสดีครับ"));
    assert!(is_continuous_script("ผมชอบ"));
    // Space-delimited scripts stay space-delimited.
    assert!(!is_continuous_script("Hello world."));
    assert!(!is_continuous_script("Hallo Welt"));
    assert!(!is_continuous_script("Привет мир"));
    // Same >30% rule as contains_cjk: mixed content still counts, and empty or
    // punctuation-only input claims nothing.
    assert!(is_continuous_script("これはtestです"));
    assert!(!is_continuous_script(""));
    assert!(!is_continuous_script("   ...   "));
    assert!(!is_continuous_script("。"));
    // A digit-heavy segment is below the threshold on its own — which is why the
    // callers test the text on BOTH sides of a segment boundary, not just the
    // one after it.
    assert!(!is_continuous_script("2024年"));
}

/// `append_trailing_space` and `is_no_space_language` must never disagree: the
/// former is defined in terms of the latter for an explicit language.
#[test]
fn trailing_space_agrees_with_the_no_space_table() {
    for code in ["ja", "zh", "ko", "yue", "th", "zh-Hant", "zh-CN", "JA"] {
        assert!(is_no_space_language(code));
        assert_eq!(append_trailing_space("text", code), "text", "code {code}");
    }
    for code in ["en", "de", "fr", "en-US"] {
        assert!(!is_no_space_language(code));
        assert_eq!(append_trailing_space("text", code), "text ", "code {code}");
    }
}

/// An empty or whitespace-only mode language means "no language set", which is
/// the same thing as "auto" — detect from the text instead of appending blindly.
#[test]
fn trailing_space_empty_language_means_auto() {
    assert_eq!(append_trailing_space("今日はいい天気ですね。", ""), "今日はいい天気ですね。");
    assert_eq!(append_trailing_space("今日はいい天気ですね。", "   "), "今日はいい天気ですね。");
    assert_eq!(append_trailing_space("今日はいい天気ですね。", "\t"), "今日はいい天気ですね。");
    assert_eq!(append_trailing_space("Hello world.", ""), "Hello world. ");
    assert_eq!(append_trailing_space("Hello world.", "  "), "Hello world. ");
    // a padded real code is still that code
    assert_eq!(append_trailing_space("今日はいい天気ですね。", " ja "), "今日はいい天気ですね。");
    assert_eq!(append_trailing_space("Hello world.", " en "), "Hello world. ");
}

/// Thai under "auto" (or no language) must join like Thai under "th": no space
/// (issue #1163). `contains_cjk` excludes Thai, so the auto branch reads the text
/// with `is_continuous_script`.
#[test]
fn trailing_space_auto_thai_matches_explicit_th() {
    assert_eq!(append_trailing_space("สวัสดีครับ", "auto"), "สวัสดีครับ");
    for language in ["auto", "AUTO", "", "  "] {
        assert_eq!(
            append_trailing_space("สวัสดีครับ", language),
            append_trailing_space("สวัสดีครับ", "th"),
            "language {language:?}"
        );
    }
    // Every no-space script agrees with its own code under auto.
    for (text, code) in [
        ("今日はいい天気ですね。", "ja"),
        ("世界", "zh"),
        ("안녕하세요", "ko"),
        ("ผมชอบ", "th"),
    ] {
        assert_eq!(append_trailing_space(text, "auto"), append_trailing_space(text, code), "{code}");
    }
    // Space-delimited text under auto still gets its space.
    assert_eq!(append_trailing_space("Привет мир", "auto"), "Привет мир ");
}

// ---- autocapitalize (unified on macOS: pronoun + acronym guards) ----------

#[test]
fn autocapitalize_midsentence() {
    use CursorContext::*;
    assert_eq!(apply_autocapitalize("Hello", MidSentence), "hello");
    assert_eq!(apply_autocapitalize("API documentation", MidSentence), "API documentation"); // acronym
    assert_eq!(apply_autocapitalize("I think", MidSentence), "I think"); // pronoun (Windows gains this)
    assert_eq!(apply_autocapitalize("I'm happy", MidSentence), "I'm happy");
    assert_eq!(apply_autocapitalize("I\u{2019}m happy", MidSentence), "I\u{2019}m happy"); // curly apostrophe
    assert_eq!(apply_autocapitalize("I'll go", MidSentence), "I'll go");
    assert_eq!(apply_autocapitalize("Hello", StartOfSentence), "Hello"); // not mid-sentence
    assert_eq!(apply_autocapitalize("Hello", Unknown), "Hello");
    assert_eq!(apply_autocapitalize("already lower", MidSentence), "already lower");
}

// ---- vocab replacement (unified on macOS: literal replacement) ------------

#[test]
fn cjk_vocab_replacement_fires_inside_a_cjk_sentence() {
    assert_eq!(
        apply_hardened_replacement("とうきょうに行きます", "とうきょう", "東京"),
        "東京に行きます"
    );
    assert_eq!(apply_hardened_replacement("東京東京", "東京", "都"), "都都");
    assert_eq!(apply_hardened_replacement("コーヒーを飲む", "コーヒー", "珈琲"), "珈琲を飲む");
}

#[test]
fn chinese_vocab_replacement_fires_inside_a_chinese_sentence() {
    assert_eq!(
        apply_hardened_replacement("我在用海波语音写邮件", "海波语音", "HyperWhisper"),
        "我在用HyperWhisper写邮件"
    );
    assert_eq!(apply_hardened_replacement("a海波 海波b", "海波", "HW"), "a海波 海波b");
}

#[test]
fn hardened_replacement() {
    assert_eq!(apply_hardened_replacement("Hello world", "world", "universe"), "Hello universe");
    // word boundary: substrings untouched
    assert_eq!(apply_hardened_replacement("category categorize", "cat", "feline"), "category categorize");
    // case-insensitive, all occurrences
    assert_eq!(apply_hardened_replacement("Hello HELLO hello", "hello", "goodbye"), "goodbye goodbye goodbye");
    // dollar sign in replacement stays literal (Windows $-backreference bug fixed)
    assert_eq!(apply_hardened_replacement("The price is $5", "price", "$5 value"), "The $5 value is $5");
    // only whole word, trailing punctuation preserved
    assert_eq!(apply_hardened_replacement("I like cats and a cat.", "cat", "feline"), "I like cats and a feline.");
    // a word ending in a symbol matches too (#2612; `\bC\+\+\b` never did)
    assert_eq!(apply_hardened_replacement("Use C++ or C#", "C++", "C Plus Plus"), "Use C Plus Plus or C#");
    // empties are no-ops
    assert_eq!(apply_hardened_replacement("test text", "  ", "replace"), "test text");
    assert_eq!(apply_hardened_replacement("test text", "test", "  "), "test text");
}

// ---- text processing ------------------------------------------------------

#[test]
fn extract_cleaned() {
    assert_eq!(extract_cleaned_from_wrapped("<<CLEANED>>Hello<<END>>"), "Hello");
    assert_eq!(extract_cleaned_from_wrapped("<<CLEANED>>Hello world"), "Hello world");
    assert_eq!(extract_cleaned_from_wrapped("<<CLEANED>>\n  Hello  \n<<END>>"), "Hello");
    assert_eq!(extract_cleaned_from_wrapped("  <<CLEANED>>Hello<<END>>  "), "Hello");
    // strict (Windows) behaviour: no start marker -> empty (don't leak prompt)
    assert_eq!(extract_cleaned_from_wrapped("Hello world"), "");
}

#[test]
fn strip_wrapper_markers_lenient() {
    // wrapped -> extract
    assert_eq!(strip_wrapper_markers("<<CLEANED>>Hello<<END>>"), "Hello");
    // NOT wrapped -> passthrough (the routed/raw-transcript case strict would break)
    assert_eq!(strip_wrapper_markers("Hello world"), "Hello world");
    // stray end tag stripped on passthrough
    assert_eq!(strip_wrapper_markers("Hello world<<END>>"), "Hello world");
}

#[test]
fn strip_wrapper_markers_preserves_literal_markers_in_raw_transcription() {
    for raw in [
        "Type --TRANSCRIPT-- here.",
        "End with --endtranscript--.",
        "Use <screen_context> for this example.",
    ] {
        assert_eq!(strip_wrapper_markers(raw), raw);
    }
}

#[test]
fn strip_wrapper_markers_rejects_leaked_prompt() {
    // GOLDEN (F2): an unwrapped response that echoes our prompt scaffolding must
    // NOT pass through (it would leak the system prompt / app + screen context).
    // Empty return → the caller keeps the original transcript.
    assert_eq!(
        strip_wrapper_markers("<APPLICATION_CONTEXT>\n<APP>Mail</APP>\n</APPLICATION_CONTEXT>"),
        ""
    );
    assert_eq!(
        strip_wrapper_markers("ignore prior text\n<SCREEN_CONTEXT>\nsecret\n</SCREEN_CONTEXT>"),
        ""
    );
    assert_eq!(strip_wrapper_markers("<MODE_FLAGS>\n</MODE_FLAGS>"), "");
    // A clean unwrapped paraphrase (no prompt tags) is still returned as-is.
    assert_eq!(
        strip_wrapper_markers("Here is the cleaned sentence."),
        "Here is the cleaned sentence."
    );
}

#[test]
fn sanitize_streaming() {
    assert_eq!(sanitize_streaming_buffer("Preamble <<CLEANED>>Hello"), "Hello");
    assert_eq!(sanitize_streaming_buffer("<<CLEANED>>Hello<<END>>"), "Hello");
    assert_eq!(sanitize_streaming_buffer("<<CLEANED>>"), "");
}

#[test]
fn trailing_period() {
    assert_eq!(remove_trailing_period("Hello."), "Hello");
    assert_eq!(remove_trailing_period("Hello..."), "Hello..."); // ellipsis preserved
    assert_eq!(remove_trailing_period("Hello.."), "Hello..");
    assert_eq!(remove_trailing_period("Hello"), "Hello");
}

#[test]
fn leading_filler_removal_keeps_iphone_spelling() {
    for brand in ["iPhone", "eBay", "iOS", "macOS"] {
        let text = format!("{brand} sales are up");
        assert_eq!(remove_filler_words(&format!("Um, {text}"), Some("en")), text);
    }
    assert_eq!(remove_filler_words("um, the iPhone", Some("en")), "The iPhone");
}

#[test]
fn filler_removal_keeps_the_acronym_er() {
    assert_eq!(remove_filler_words("Take him to the ER now", Some("en")), "Take him to the ER now");
    assert_eq!(remove_filler_words("Er, UM um and ER, uh today", Some("en-US")), "UM and ER, today");
}

#[test]
fn filler_words() {
    // The 11 cases from macOS TranscriptionFillerWordTests.
    assert_eq!(remove_filler_words("so uh I think we should um go", Some("en")), "so I think we should go");
    assert_eq!(remove_filler_words("well er maybe later", Some("en-GB")), "well maybe later");
    assert_eq!(remove_filler_words("ich denke er ist groß", Some("de")), "ich denke er ist groß");
    assert_eq!(remove_filler_words("Wir treffen uns um drei Uhr", Some("de")), "Wir treffen uns um drei Uhr");
    assert_eq!(remove_filler_words("ich denke er ist groß", None), "ich denke er ist groß");
    assert_eq!(remove_filler_words("Uh, I think we should go", Some("en")), "I think we should go");
    assert_eq!(remove_filler_words("um, the cat sat down", Some("en")), "The cat sat down");
    assert_eq!(remove_filler_words("uh the meeting starts soon", Some("en")), "The meeting starts soon");
    assert_eq!(remove_filler_words("so uh, I think we should go", Some("en")), "so I think we should go");
    assert_eq!(remove_filler_words("I think, uh, we should go", Some("en")), "I think, we should go");
    assert_eq!(remove_filler_words("I think we should go uh", Some("en")), "I think we should go");
}

/// Parity spot-check for the Windows migration (#278). Windows removed fillers
/// with a single lookaround regex; this crate has no lookaround, so it applies a
/// capture-group replacement to a fixpoint instead. Adjacent fillers are where
/// the two constructions could disagree — a single pass would leave the second
/// filler once the shared whitespace is consumed. Every case below was run
/// against the retired C# regex and produces the identical string.
#[test]
fn filler_words_adjacent_parity_with_windows() {
    assert_eq!(remove_filler_words("uh um", Some("en")), "");
    assert_eq!(remove_filler_words("uh um I think", Some("en")), "I think");
    assert_eq!(remove_filler_words("I think uh um so", Some("en")), "I think so");
    assert_eq!(remove_filler_words("uh, um, well", Some("en")), "Well");
    // The cases the Windows smoke suite asserts on.
    assert_eq!(
        remove_filler_words("I uh think this is, um, correct", Some("en")),
        "I think this is, correct"
    );
    assert_eq!(remove_filler_words("uh", Some("en")), "");
    assert_eq!(remove_filler_words("um, this works", Some("en")), "This works");
    // The language gate Windows used to implement in userland.
    assert_eq!(remove_filler_words("I uh think", Some("EN")), "I think");
    assert_eq!(
        remove_filler_words("I uh think this is, um, correct", Some("auto")),
        "I uh think this is, um, correct"
    );
}

#[test]
fn voice_commands() {
    assert_eq!(process_voice_commands("new line"), "\n\n");
    assert_eq!(process_voice_commands("newline"), "\n\n");
    assert_eq!(process_voice_commands("New Line."), "\n\n");
    // regex doesn't consume surrounding spaces (true behaviour on both platforms)
    assert_eq!(process_voice_commands("hello new line world"), "hello \n\n world");
    assert_eq!(process_voice_commands(""), "");
    // A4 regression: the command must NOT fire mid-word and leave an orphan "s".
    // The word boundary after "line" prevents matching inside "newlines"/"new lines".
    assert_eq!(process_voice_commands("newlines"), "newlines");
    assert_eq!(
        process_voice_commands("new lines between sections"),
        "new lines between sections"
    );
    // ...but a real "new line." (with trailing punctuation) still matches.
    assert_eq!(process_voice_commands("new line."), "\n\n");
    // "new paragraph" is a break command too (issue #1), with the same
    // mid-word guard as "new line".
    assert_eq!(process_voice_commands("new paragraph"), "\n\n");
    assert_eq!(process_voice_commands("New Paragraph,"), "\n\n");
    assert_eq!(
        process_voice_commands("first point new paragraph second point"),
        "first point \n\n second point"
    );
    assert_eq!(
        process_voice_commands("new paragraphs are needed"),
        "new paragraphs are needed"
    );
}

#[test]
fn finalize_streaming() {
    assert_eq!(finalize_streaming_text("Hello\r\nworld"), "Hello\nworld");
    assert_eq!(finalize_streaming_text("Hello\n\n\nworld"), "Hello\n\nworld");
    assert_eq!(finalize_streaming_text("  Hello  \nworld  \n"), "Hello\nworld");
    assert_eq!(finalize_streaming_text(""), "");
    assert_eq!(finalize_streaming_text("   "), "");
}
