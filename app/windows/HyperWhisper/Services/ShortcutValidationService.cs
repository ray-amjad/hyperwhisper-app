// SHORTCUT VALIDATION SERVICE
// Validates keyboard shortcuts for duplicates and maps Win32 error codes
// to user-friendly messages.
//
// USAGE:
// - Call ValidateDuplicate() before saving a shortcut to check for conflicts
// - Call GetRegistrationErrorMessage() to map Win32 errors to friendly messages
//
// WIN32 ERROR CODES:
// - 1409: ERROR_HOTKEY_ALREADY_REGISTERED (in use by another app)
// - 1413: ERROR_HOTKEY_NOT_REGISTERED (reserved by Windows)

using HyperWhisper.Localization;
using HyperWhisper.Models;
using HyperWhisper.SharedCore;

namespace HyperWhisper.Services;

public static class ShortcutValidationService
{
    /// <summary>
    /// Validates that a shortcut is suitable for action shortcuts (Toggle, Cancel, ChangeMode).
    /// Multi-modifier chords like Ctrl+Win are intentional global shortcuts; single
    /// bare modifiers are unsafe because they steal normal typing/system behavior.
    ///
    /// A key with NO modifier at all is refused too, unless typing never produces it
    /// (issue #1631, the Linux rule from #628 / PR #661,
    /// <c>LinuxShortcutRecorderRules.Evaluate</c>). Bare Tab was saved as the global
    /// Toggle shortcut by a keyboard user trying to leave the field, and a bare letter,
    /// digit, Space or Enter would fire the action on every press of that key while
    /// the user types. F1-F24 and Esc stay legal: the shipped Cancel default is a bare
    /// Esc, and a bare F-key is a working shortcut on main.
    ///
    /// Every recorder box reaches this - Commit calls it, and so does
    /// <see cref="ValidateDuplicate"/> - so the rule holds for all seven boxes in all
    /// three hosts, push-to-talk's custom key included.
    ///
    /// The rule is the shared core's (<c>hw_input::shortcut_rules</c>, pinned by
    /// <c>shared-conformance/shortcut-rules-vectors.json</c>); this head keeps the messages.
    /// </summary>
    public static string? ValidateActionShortcut(KeyboardShortcut shortcut) =>
        SharedCoreBridge.ShortcutVerdict(shortcut.ModifierCount, CoreKeyName(shortcut)) switch
        {
            PortableShortcutVerdict.SingleModifier => Loc.S("settings.shortcuts.error.singleModifier"),
            PortableShortcutVerdict.TypingKey => Loc.S("settings.shortcuts.error.typingKey"),
            // Accept, or Ignore: empty is okay (unassigned).
            _ => null,
        };

    /// <summary>
    /// A STORED action shortcut that must not stay live (issue #2114): anything
    /// <see cref="ValidateActionShortcut"/> refuses, plus Tab with no Ctrl, Alt or Win.
    /// The recorder never records that last one (<c>ShortcutRecorderBox.ClassifyKeyDown</c>
    /// passes Tab and Shift+Tab through as focus navigation), so a stored Shift+Tab
    /// can only come from a build before #2110 or from a backup. Shift+A and the
    /// other Shift chords stay legal, as #2110 decided.
    ///
    /// Empty (Unassigned) is not unsafe. The caller resets an unsafe value to the
    /// role's default.
    /// </summary>
    public static bool IsUnsafeStoredActionShortcut(KeyboardShortcut shortcut) =>
        SharedCoreBridge.ShortcutIsUnsafeStored(ToCoreChord(shortcut));

    /// <summary>
    /// The core's spelling of the shortcut's key: the WPF <see cref="System.Windows.Input.Key"/>
    /// name (<c>Escape</c>, <c>Tab</c>, <c>F1</c>..<c>F24</c>, <c>A</c>, <c>D1</c>...), empty
    /// when only modifiers are held. The core reads Escape, Tab and F1-F24 (keys ordinary typing
    /// never produces, the same two classes Linux allows).
    /// </summary>
    internal static string CoreKeyName(KeyboardShortcut shortcut) =>
        shortcut.Key is { } key ? key.ToString() : string.Empty;

    /// <summary>The shortcut as the shared core's chord. Win is the core's meta.</summary>
    internal static PortableShortcutChord ToCoreChord(KeyboardShortcut shortcut) =>
        new(shortcut.Control, shortcut.Alt, shortcut.Shift, shortcut.Win, CoreKeyName(shortcut));

    /// <summary>
    /// The four action roles, each with the resource key for the label the
    /// Shortcuts page already prints above its row. The duplicate message names
    /// a row, so it has to name it the way the user sees it.
    ///
    /// The role strings themselves ("Toggle", "Cancel", "ChangeMode",
    /// "Streaming") are call-site identifiers and settings keys, NOT display
    /// text: they are never translated. Only the label is.
    ///
    /// A table rather than four branches: once the four sentences became one
    /// template, the four checks differed only by these two fields, and a
    /// copy-paste slip between them would silently name the wrong row in every
    /// language while still compiling and still reading correctly.
    /// </summary>
    private static readonly (string Role, string LabelKey)[] ActionRoles =
    {
        ("Toggle", "settings.shortcuts.toggle.label"),
        ("Cancel", "settings.shortcuts.cancel.label"),
        ("ChangeMode", "settings.shortcuts.changeMode.label"),
        ("Streaming", "settings.shortcuts.streaming.label"),
        ("QuickCapture", "settings.shortcuts.quickCapture.enable.title"),
    };

    /// <summary>
    /// Validates shortcut against HyperWhisper action shortcuts.
    /// Returns error message if duplicate found, null if valid.
    /// </summary>
    public static string? ValidateDuplicate(
        KeyboardShortcut shortcut,
        string currentRole,  // "Toggle", "Cancel", "ChangeMode", "Streaming" or "QuickCapture"
        KeyboardShortcut toggleShortcut,
        KeyboardShortcut cancelShortcut,
        KeyboardShortcut changeModeShortcut,
        KeyboardShortcut streamingShortcut,
        KeyboardShortcut? quickCaptureShortcut = null)
    {
        if (shortcut.IsEmpty) return null;

        // Check if valid for action shortcuts
        var actionError = ValidateActionShortcut(shortcut);
        if (actionError != null) return actionError;

        // Check against each of the four action shortcuts, skipping the one the
        // caller is setting. Order is the page's order, which is the order this
        // used to test them in. The lookup is the shared core's (#1474).
        var assigned = new[]
        {
            toggleShortcut, cancelShortcut, changeModeShortcut, streamingShortcut,
            quickCaptureShortcut ?? new KeyboardShortcut(),
        };
        var bindings = ActionRoles.Select((role, i) => new PortableShortcutBinding(
            role.Role,
            assigned[i] is { IsEmpty: false } saved ? ToCoreChord(saved) : null));
        if (SharedCoreBridge.ShortcutFirstConflict(ToCoreChord(shortcut), currentRole, bindings) is not { } owner)
        {
            return null; // No duplicates
        }

        var index = Array.FindIndex(ActionRoles, role => role.Role == owner);
        return Loc.S("settings.shortcuts.error.duplicate",
            Loc.S(ActionRoles[index].LabelKey), assigned[index].ToDisplayString());
    }

    /// <summary>
    /// Pulls the Win32 code back out of a KeyboardShortcutService registration
    /// failure ("...Win32 error=1409"), which is the only place it survives.
    /// Returns 0 when the message carries none, which
    /// <see cref="GetRegistrationErrorMessage"/> renders as the generic arm.
    ///
    /// Lives here rather than at a call site because two screens now need it: the
    /// main window's conflict banner and the onboarding permissions row. The
    /// message and the code it is built from belong to the same class.
    /// </summary>
    public static int ExtractWin32ErrorCode(string? errorMessage)
    {
        if (string.IsNullOrEmpty(errorMessage)) return 0;

        var match = System.Text.RegularExpressions.Regex.Match(errorMessage, @"Win32 error=(\d+)");
        return match.Success && int.TryParse(match.Groups[1].Value, out int code) ? code : 0;
    }

    /// <summary>
    /// Maps Win32 RegisterHotKey error codes to user-friendly messages.
    /// </summary>
    public static string GetRegistrationErrorMessage(int win32ErrorCode, KeyboardShortcut shortcut)
    {
        var display = shortcut.ToDisplayString();

        if (shortcut.IsSingleBareModifier)
        {
            return Loc.S("settings.shortcuts.error.bareModifier", display);
        }

        return win32ErrorCode switch
        {
            1409 => Loc.S("settings.shortcuts.error.inUse", display),
            1413 => Loc.S("settings.shortcuts.error.reserved", display),
            _ => Loc.S("settings.shortcuts.error.registerFailed", display, win32ErrorCode)
        };
    }
}
