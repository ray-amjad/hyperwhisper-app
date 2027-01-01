using System.Globalization;
using System.Windows.Input;
using HyperWhisper.Localization;

namespace HyperWhisper.Models;

public enum ShortcutButton { Mouse4 = 4, Mouse5 = 5 }

/// <summary>
/// Represents a normalized keyboard or mouse shortcut.
/// Stored in settings as a string (e.g., "Ctrl+Alt+S", "Ctrl+Win").
/// Supports modifier-only shortcuts for push-to-talk.
/// </summary>
public class KeyboardShortcut
{
    public bool Control { get; set; }
    public bool Alt { get; set; }
    public bool Shift { get; set; }
    public bool Win { get; set; }
    public Key? Key { get; set; }
    public ShortcutButton? Button { get; set; }

    internal bool IsMouseShortcut => Key == null && Button is ShortcutButton.Mouse4 or ShortcutButton.Mouse5;

    public bool IsEmpty => !Control && !Alt && !Shift && !Win && Key == null && Button == null;
    public bool IsModifierOnly => Key == null && Button == null && (Control || Alt || Shift || Win);
    public int ModifierCount => (Control ? 1 : 0) + (Alt ? 1 : 0) + (Shift ? 1 : 0) + (Win ? 1 : 0);
    public bool IsSingleBareModifier => IsModifierOnly && ModifierCount == 1;

    public KeyboardShortcut Clone() => new()
    {
        Control = Control,
        Alt = Alt,
        Shift = Shift,
        Win = Win,
        Key = Key,
        Button = Button
    };

    public override string ToString() => ToDisplayString();

    /// <summary>
    /// Returns a human-friendly string in a consistent order.
    /// </summary>
    public string ToDisplayString() => Format(display: true);

    private string Format(bool display)
    {
        if (IsEmpty) return "Unassigned";

        List<string> parts = new();
        if (Control) parts.Add("Ctrl");
        if (Alt) parts.Add("Alt");
        if (Shift) parts.Add("Shift");
        if (Win) parts.Add("Win");
        if (Key.HasValue) parts.Add(NormalizeKeyName(Key.Value));
        if (Button is { } button)
            parts.Add(display ? Loc.S("settings.shortcuts.mouseButton", (int)button) : button.ToString());

        return string.Join("+", parts);
    }

    public string ToPersistedString() => IsEmpty ? string.Empty : Format(display: false);

    public static KeyboardShortcut FromPersistedString(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return new KeyboardShortcut();

        var shortcut = new KeyboardShortcut();
        var parts = value.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var part in parts)
        {
            switch (part.ToLowerInvariant())
            {
                case "ctrl":
                case "control":
                    shortcut.Control = true;
                    break;
                case "alt":
                    shortcut.Alt = true;
                    break;
                case "shift":
                    shortcut.Shift = true;
                    break;
                case "win":
                case "windows":
                case "cmd":
                case "command":
                    shortcut.Win = true;
                    break;
                case "mouse4":
                case "mouse5":
                    shortcut.Button = part[^1] == '4' ? ShortcutButton.Mouse4 : ShortcutButton.Mouse5;
                    break;
                default:
                    shortcut.Key = ParseKey(part);
                    break;
            }
        }
        return shortcut;
    }

    private static Key? ParseKey(string raw)
    {
        try
        {
            // Common aliases that don't match the Key enum name
            if (raw.Equals("Esc", StringComparison.OrdinalIgnoreCase))
                return System.Windows.Input.Key.Escape;

            // Oem punctuation keys: "." and "," persist as symbols, not enum names
            if (raw == ".") return System.Windows.Input.Key.OemPeriod;
            if (raw == ",") return System.Windows.Input.Key.OemComma;

            // Enum.TryParse reads "1" as the numeric value for Cancel. The
            // persisted shortcut uses it for the top-row D1 key.
            if (raw.Length == 1 && char.IsAsciiDigit(raw[0]))
                raw = $"D{raw}";

            if (Enum.TryParse<Key>(raw, true, out var key))
            {
                return key;
            }
        }
        catch
        {
            // Fall through and return null
        }
        return null;
    }

    private static string NormalizeKeyName(System.Windows.Input.Key key)
    {
        // Normalize digit keys to just the digit (e.g., D1 -> 1)
        if (key >= System.Windows.Input.Key.D0 && key <= System.Windows.Input.Key.D9)
        {
            int digit = key - System.Windows.Input.Key.D0;
            return digit.ToString(CultureInfo.InvariantCulture);
        }

        // Display "Esc" instead of "Escape" (conventional short form)
        if (key == System.Windows.Input.Key.Escape)
            return "Esc";

        // Display Oem punctuation as symbols (e.g., OemPeriod -> ".", OemComma -> ",")
        if (key == System.Windows.Input.Key.OemPeriod) return ".";
        if (key == System.Windows.Input.Key.OemComma) return ",";

        return key.ToString();
    }

    // =========================================================================
    // EQUALITY COMPARISON
    // Enables duplicate detection for keyboard shortcuts.
    // Two shortcuts are equal if all modifiers and key match.
    // =========================================================================

    public bool Equals(KeyboardShortcut? other)
    {
        if (other == null) return false;
        return Control == other.Control
            && Alt == other.Alt
            && Shift == other.Shift
            && Win == other.Win
            && Key == other.Key
            && Button == other.Button;
    }

    public override bool Equals(object? obj)
        => obj is KeyboardShortcut other && Equals(other);

    public override int GetHashCode()
    {
        return HashCode.Combine(Control, Alt, Shift, Win, Key, Button);
    }

    public static bool operator ==(KeyboardShortcut? left, KeyboardShortcut? right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left is null || right is null) return false;
        return left.Equals(right);
    }

    public static bool operator !=(KeyboardShortcut? left, KeyboardShortcut? right)
        => !(left == right);
}
