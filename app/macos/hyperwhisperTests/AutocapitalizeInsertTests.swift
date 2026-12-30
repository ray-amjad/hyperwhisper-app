//
//  AutocapitalizeInsertTests.swift
//  hyperwhisperTests
//

import Testing
@testable import HyperWhisper

@MainActor
struct AutocapitalizeInsertTests {
    @Test func lowercasesRegularWordMidSentence() {
        #expect(AutocapitalizeInsert.apply("Then we go", context: .midSentence) == "then we go")
        #expect(AutocapitalizeInsert.apply("It is", context: .midSentence) == "it is")
        #expect(AutocapitalizeInsert.apply("Internet access", context: .midSentence) == "internet access")
    }

    @Test func preservesAcronymMidSentence() {
        #expect(AutocapitalizeInsert.apply("API is up", context: .midSentence) == "API is up")
    }

    @Test func passesThroughAtSentenceStart() {
        #expect(AutocapitalizeInsert.apply("Then we go", context: .startOfSentence) == "Then we go")
    }

    @Test func preservesStandalonePronounMidSentence() {
        #expect(AutocapitalizeInsert.apply("I think we should", context: .midSentence) == "I think we should")
    }

    @Test func preservesPronounContractionsMidSentence() {
        #expect(AutocapitalizeInsert.apply("I'm done", context: .midSentence) == "I'm done")
        #expect(AutocapitalizeInsert.apply("I'll go", context: .midSentence) == "I'll go")
        #expect(AutocapitalizeInsert.apply("I've seen it", context: .midSentence) == "I've seen it")
        #expect(AutocapitalizeInsert.apply("I'd like that", context: .midSentence) == "I'd like that")
    }

    @Test func preservesPronounWithCurlyApostrophe() {
        #expect(AutocapitalizeInsert.apply("I\u{2019}m here", context: .midSentence) == "I\u{2019}m here")
    }

    @Test func preservesOneWordPronounFragmentWithTerminator() {
        #expect(AutocapitalizeInsert.apply("I.", context: .midSentence) == "I.")
    }

    @Test func leavesLowercasePronounUntouched() {
        #expect(AutocapitalizeInsert.apply("i think", context: .midSentence) == "i think")
    }

    /// #3118: a line break is whitespace, so it used to be skipped and the last
    /// character of the previous line decided.
    @Test(arguments: ["Hi Sam,\n", "Hi Sam,\n\n", "Groceries\r\n", "Groceries\r", "Groceries\u{2028}", "- milk\n  "])
    func aCaretOnANewLineIsASentenceStart(preceding: String) {
        #expect(AccessibilityHelper.classifyPreceding(preceding) == .startOfSentence)
    }

    @Test func theSameLineIsStillJudgedByItsLastCharacter() {
        #expect(AccessibilityHelper.classifyPreceding("hello ") == .midSentence)
        #expect(AccessibilityHelper.classifyPreceding("Hi Sam,\nthanks for ") == .midSentence)
        #expect(AccessibilityHelper.classifyPreceding("Done. ") == .startOfSentence)
        #expect(AccessibilityHelper.classifyPreceding("   ") == .startOfSentence)
        #expect(AccessibilityHelper.classifyPreceding("") == .startOfSentence)
    }

    @Test func anEmojiBeforeTheCaretDoesNotLetTheNextLineDecide() {
        // Caret after "hi": 4 UTF-16 units, 3 characters.
        let before = AccessibilityHelper.textBeforeCaret("\u{1F600}hi\nthere", utf16Offset: 4)
        #expect(before == "\u{1F600}hi")
        #expect(AccessibilityHelper.classifyPreceding(before) == .midSentence)
        #expect(AccessibilityHelper.textBeforeCaret("hi", utf16Offset: 9) == "hi")
    }
}
