//
//  AutocapitalizeInsert.swift
//  hyperwhisper
//
//  Adjusts the first word of inserted transcript text to match the cursor's
//  surrounding context: lowercase mid-sentence, untouched at sentence start.
//
//  The pure case-adjustment logic now lives in the shared Rust core
//  (`hw-text`, exposed as `applyAutocapitalize`) so macOS and Windows stay in
//  lockstep. `CursorContext` is the UniFFI-generated enum (same cases as the
//  old native one). Only the Accessibility cursor probe stays native here.
//

import Foundation
import ApplicationServices

/// Sentence-terminal characters. If the last non-whitespace character before
/// the caret is one of these, the caret is treated as start-of-sentence. A line
/// break is one too, but it is whitespace, so `classifyPreceding` checks it first.
fileprivate let autocapitalizeSentenceTerminators: Set<Character> = [
    ".", "!", "?", "…", "¡", "¿", ";"
]

enum AutocapitalizeInsert {

    /// Apply case adjustment to a transcript fragment based on cursor context.
    /// Thin wrapper over the shared core's `applyAutocapitalize`.
    static func apply(_ text: String, context: CursorContext) -> String {
        applyAutocapitalize(text: text, context: context)
    }
}

extension AccessibilityHelper {

    /// Probe the focused text element for cursor context.
    ///
    /// Returns `.unknown` if AX permission is missing, no element is focused,
    /// the element isn't a text input, or the AX read fails. Callers should
    /// treat `.unknown` as "leave the text alone".
    func cursorContextOfFocusedElement() -> CursorContext {
        guard AXIsProcessTrusted() else { return .unknown }

        let system = AXUIElementCreateSystemWide()
        var focused: CFTypeRef?
        let focusResult = AXUIElementCopyAttributeValue(
            system,
            kAXFocusedUIElementAttribute as CFString,
            &focused
        )
        guard focusResult == .success, let axElement = AXCast.element(focused) else { return .unknown }

        var rangeValue: CFTypeRef?
        let rangeResult = AXUIElementCopyAttributeValue(
            axElement,
            kAXSelectedTextRangeAttribute as CFString,
            &rangeValue
        )
        guard rangeResult == .success, let rangeRef = AXCast.value(rangeValue) else { return .unknown }
        var range = CFRange(location: 0, length: 0)
        guard AXValueGetValue(rangeRef, .cfRange, &range) else { return .unknown }

        // Caret at very start of field → sentence start.
        if range.location <= 0 { return .startOfSentence }

        // Read just the slice immediately preceding the caret. Cap at 64 chars
        // — we only need the last non-whitespace character.
        let probeStart = max(0, range.location - 64)
        let probeLen = range.location - probeStart
        var probeRange = CFRange(location: probeStart, length: probeLen)
        guard let probeAXValue = AXValueCreate(.cfRange, &probeRange) else { return .unknown }

        var preTextRef: CFTypeRef?
        let stringResult = AXUIElementCopyParameterizedAttributeValue(
            axElement,
            kAXStringForRangeParameterizedAttribute as CFString,
            probeAXValue,
            &preTextRef
        )

        let preceding: String
        if stringResult == .success, let s = preTextRef as? String {
            preceding = s
        } else {
            // Fallback: read whole value and slice. Some apps don't support the
            // parameterized string-for-range attribute.
            var valueRef: CFTypeRef?
            let valueResult = AXUIElementCopyAttributeValue(
                axElement,
                kAXValueAttribute as CFString,
                &valueRef
            )
            guard valueResult == .success, let full = valueRef as? String else { return .unknown }
            preceding = Self.textBeforeCaret(full, utf16Offset: range.location)
        }

        return Self.classifyPreceding(preceding)
    }

    /// AX offsets count UTF-16 units. Counting characters instead reads past the caret when
    /// an emoji stands before it, and a line break found there would decide wrongly (#3118).
    static func textBeforeCaret(_ text: String, utf16Offset: Int) -> String {
        let text = text as NSString
        return text.substring(to: max(0, min(utf16Offset, text.length)))
    }

    /// Pure helper exposed for unit testing.
    static func classifyPreceding(_ preceding: String) -> CursorContext {
        // Walk back over whitespace; a line break or the first non-whitespace
        // char decides. The caret on a new line starts a sentence (#3118).
        for char in preceding.reversed() {
            if char.isNewline { return .startOfSentence }
            if char.isWhitespace { continue }
            if autocapitalizeSentenceTerminators.contains(char) {
                return .startOfSentence
            }
            return .midSentence
        }
        // Only whitespace before caret.
        return .startOfSentence
    }
}
