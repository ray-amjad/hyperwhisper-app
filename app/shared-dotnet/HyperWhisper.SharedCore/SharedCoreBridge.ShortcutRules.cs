using uniffi.hyperwhisper_core;

namespace HyperWhisper.SharedCore;

/// <summary>The recorder's verdict on a captured chord.</summary>
public enum PortableShortcutVerdict
{
    /// <summary>Save it.</summary>
    Accept,
    /// <summary>Nothing is held: not a capture yet (an empty shortcut is unassigned).</summary>
    Ignore,
    /// <summary>One modifier alone would steal ordinary typing.</summary>
    SingleModifier,
    /// <summary>A key ordinary typing produces, with no modifier held.</summary>
    TypingKey,
}

/// <summary>
/// One chord. <see cref="Key"/> is the head's own key name with <c>Escape</c>, <c>Tab</c> and
/// <c>F1</c>..<c>F24</c> spelled that way, empty when only modifiers are held. <see cref="Meta"/>
/// is Win on Windows and Super on Linux.
/// </summary>
public readonly record struct PortableShortcutChord(bool Ctrl, bool Alt, bool Shift, bool Meta, string Key);

/// <summary>One action's saved combo, in the Shortcuts page's order; null when it has none.</summary>
public readonly record struct PortableShortcutBinding(string Action, PortableShortcutChord? Chord);

public static partial class SharedCoreBridge
{
    /// <summary>
    /// True for a key typing never produces, so it may be a shortcut with no modifier: Escape and
    /// F1-F24. The core's <c>hw_input::shortcut_rules</c>, pinned by
    /// <c>shared-conformance/shortcut-rules-vectors.json</c>.
    /// </summary>
    public static bool ShortcutIsDedicatedKey(string key) =>
        HyperwhisperCoreMethods.ShortcutIsDedicatedKey(key);

    /// <summary>The verdict on <paramref name="modifierCount"/> held modifiers plus <paramref name="key"/> (empty for none).</summary>
    public static PortableShortcutVerdict ShortcutVerdict(int modifierCount, string key) =>
        HyperwhisperCoreMethods.ShortcutVerdict((uint)Math.Max(0, modifierCount), key) switch
        {
            HwShortcutVerdict.Accept => PortableShortcutVerdict.Accept,
            HwShortcutVerdict.Ignore => PortableShortcutVerdict.Ignore,
            HwShortcutVerdict.SingleModifier => PortableShortcutVerdict.SingleModifier,
            _ => PortableShortcutVerdict.TypingKey,
        };

    /// <summary>
    /// True when a STORED action shortcut must not stay live (#2114): anything the recorder
    /// refuses, plus Tab with no Ctrl, Alt or Meta. Empty (unassigned) is not unsafe.
    /// </summary>
    public static bool ShortcutIsUnsafeStored(PortableShortcutChord chord) =>
        HyperwhisperCoreMethods.ShortcutIsUnsafeStored(ToHw(chord));

    /// <summary>
    /// The first action other than <paramref name="editing"/> whose saved combo is
    /// <paramref name="candidate"/>, or null when the combo is free. An empty candidate never
    /// conflicts.
    /// </summary>
    public static string? ShortcutFirstConflict(
        PortableShortcutChord candidate,
        string? editing,
        IEnumerable<PortableShortcutBinding> bindings) =>
        HyperwhisperCoreMethods.ShortcutFirstConflict(
            ToHw(candidate),
            editing,
            bindings.Select(b => new HwShortcutBinding(b.Action, b.Chord is { } c ? ToHw(c) : null)).ToList());

    private static HwShortcutChord ToHw(PortableShortcutChord chord) =>
        new(chord.Ctrl, chord.Alt, chord.Shift, chord.Meta, chord.Key ?? string.Empty);
}
