// TEXT FIELD CONTEXT HELPER
//
// UIA-based probe for the focused text field's cursor context.
// Used by Autocapitalize Insert to decide whether the caret is at the start
// of a sentence (leave text alone) or mid-sentence (lowercase first letter).
//
// Mirrors macOS AccessibilityHelper.cursorContextOfFocusedElement().
// On any UIA failure or unsupported app, returns Unknown so the caller
// passes the text through unchanged.

using System;
using System.Windows.Automation;
using System.Windows.Automation.Text;
using HyperWhisper.Services;
using HyperWhisper.Services.Platform;

namespace HyperWhisper.Utilities;

/// <summary>
/// Where the caret sits relative to sentence boundaries, as read by the UIA
/// probe below. Mirrors the shared core's <c>CursorContext</c>; the mapping
/// lives in <see cref="TranscriptionTextProcessing.ApplyAutocapitalize"/>,
/// because the generated binding's enum is internal to this assembly.
/// </summary>
public enum TextFieldContext
{
    StartOfSentence,
    MidSentence,
    Unknown
}

public static class TextFieldContextHelper
{
    /// <summary>
    /// Sentence-terminal characters. If the last non-whitespace character
    /// before the caret is one of these, the caret is treated as
    /// start-of-sentence.
    /// </summary>
    private static readonly char[] SentenceTerminators =
        { '.', '!', '?', '…', '¡', '¿', ';' };

    /// <summary>
    /// Line breaks, the same set as Swift's <c>Character.isNewline</c>. They are
    /// whitespace, so <see cref="ClassifyPreceding"/> checks them first (#3118).
    /// </summary>
    private static readonly char[] LineBreaks =
        { '\n', '\r', '\v', '\f', '\u0085', '\u2028', '\u2029' };

    /// <summary>
    /// Probe the focused text element for cursor context.
    /// Runs the UIA calls on <see cref="UiaProbeHost"/>'s STA thread with a
    /// 200ms timeout.
    ///
    /// NOT on the WPF dispatcher (issue #672). The caller is the UI thread, and
    /// a UIA call that hangs there freezes the keyboard for the whole desktop —
    /// both WH_KEYBOARD_LL hooks are delivered to that same thread. A
    /// Dispatcher.Invoke timeout does not bound a delegate that has already
    /// started, so the probe has to run somewhere it is allowed to hang.
    ///
    /// Returns Unknown on any failure: no STA thread, timeout, no focused
    /// element, non-text element, no TextPattern, or read failure. Callers
    /// should treat Unknown as "leave the text alone".
    /// </summary>
    public static TextFieldContext GetFocusedElementContext()
        => UiaProbeHost.Probe(
            "TextFieldContextHelper.GetFocusedElementContext",
            ProbeFocusedElement,
            fallback: TextFieldContext.Unknown);

    private static TextFieldContext ProbeFocusedElement()
    {
        try
        {
            var focused = AutomationElement.FocusedElement;
            if (focused == null)
            {
                LoggingService.Debug("TextFieldContextHelper: No focused element");
                return TextFieldContext.Unknown;
            }

            var controlType = focused.Current.ControlType;
            bool isTextField = controlType.Id == ControlType.Edit.Id ||
                               controlType.Id == ControlType.Document.Id;
            if (!isTextField)
            {
                LoggingService.Debug($"TextFieldContextHelper: Focused element is not a text field (controlType={controlType.ProgrammaticName})");
                return TextFieldContext.Unknown;
            }

            if (!focused.TryGetCurrentPattern(TextPattern.Pattern, out var patternObj) ||
                patternObj is not TextPattern textPattern)
            {
                LoggingService.Debug("TextFieldContextHelper: TextPattern unavailable on focused element");
                return TextFieldContext.Unknown;
            }

            var selections = textPattern.GetSelection();
            if (selections == null || selections.Length == 0)
            {
                LoggingService.Debug("TextFieldContextHelper: No selection range available");
                return TextFieldContext.Unknown;
            }

            var caret = selections[0];
            var probeRange = caret.Clone();
            // Collapse range to its Start endpoint (insertion-point semantics:
            // if there's a real selection, paste replaces it, and the effective
            // caret is the selection's start).
            probeRange.MoveEndpointByRange(TextPatternRangeEndpoint.End, probeRange, TextPatternRangeEndpoint.Start);
            // Move start backward by up to 64 characters; the end stays at the
            // caret. We only need the last non-whitespace character before the
            // caret, so 64 chars is plenty of slack for trailing whitespace.
            probeRange.MoveEndpointByUnit(TextPatternRangeEndpoint.Start, TextUnit.Character, -64);

            var preceding = probeRange.GetText(-1) ?? string.Empty;

            LoggingService.Debug($"TextFieldContextHelper: UIA accessible (preceding length={preceding.Length})");
            return ClassifyPreceding(preceding);
        }
        catch (Exception ex)
        {
            LoggingService.Debug($"TextFieldContextHelper: UIA probe failed: {ex.Message}");
            return TextFieldContext.Unknown;
        }
    }

    /// <summary>
    /// Pure helper exposed for testability. Walks back over whitespace; a line
    /// break or the first non-whitespace char decides:
    /// - line break           -> StartOfSentence
    /// - sentence terminator -> StartOfSentence
    /// - any other char       -> MidSentence
    /// - only whitespace      -> StartOfSentence
    /// </summary>
    public static TextFieldContext ClassifyPreceding(string preceding)
    {
        if (string.IsNullOrEmpty(preceding)) return TextFieldContext.StartOfSentence;

        for (int i = preceding.Length - 1; i >= 0; i--)
        {
            char c = preceding[i];
            if (Array.IndexOf(LineBreaks, c) >= 0) return TextFieldContext.StartOfSentence;
            if (char.IsWhiteSpace(c)) continue;
            if (Array.IndexOf(SentenceTerminators, c) >= 0)
            {
                return TextFieldContext.StartOfSentence;
            }
            return TextFieldContext.MidSentence;
        }
        return TextFieldContext.StartOfSentence;
    }
}
