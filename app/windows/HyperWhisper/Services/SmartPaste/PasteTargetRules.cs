namespace HyperWhisper.Services;

/// <summary>What UI Automation says about the element with the keyboard focus.</summary>
/// <param name="ControlType">The type name without its prefix, for example "Button"; null when unknown.</param>
/// <param name="HasTextPattern">The element gives access to text in it.</param>
/// <param name="HasWritableValue">The element has a value the user can type.</param>
/// <param name="HasCaret">Its window shows a text caret.</param>
internal readonly record struct FocusedElement(
    string? ControlType, bool HasTextPattern, bool HasWritableValue, bool HasCaret);

/// <summary>
/// The decisions about where a transcript may be pasted. They use no window, so
/// HyperWhisper.RecordingDelivery.Tests runs them on any system.
/// </summary>
internal static class PasteTargetRules
{
    /// <summary>
    /// Element types that never take typed text. Every other type is left out: many apps
    /// draw their own text fields and report a pane, a group, a table cell or nothing.
    /// </summary>
    private static readonly HashSet<string> NeverText = new(StringComparer.Ordinal)
    {
        "Button", "CheckBox", "Header", "HeaderItem", "Hyperlink", "List", "ListItem",
        "Menu", "MenuBar", "MenuItem", "ProgressBar", "RadioButton", "ScrollBar", "Separator",
        "Slider", "SplitButton", "StatusBar", "Tab", "TabItem", "Thumb", "TitleBar",
        "ToolBar", "ToolTip", "Tree", "TreeItem",
    };

    /// <summary>
    /// Apps that show another computer's screen. Windows sees one picture there, not the
    /// fields in it, and the copied text needs a moment to reach the other computer.
    /// </summary>
    private static readonly HashSet<string> RemoteDesktopProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "mstsc", "msrdc", "msrdcw", "RdClient.Windows", "RDCMan", "vmconnect", "mRemoteNG",
        "wfica32", "CDViewer", "vmware-view", "AnyDesk", "TeamViewer", "rustdesk", "parsecd",
    };

    /// <summary>How long a remote desktop app gets to forward the clipboard, as on macOS.</summary>
    internal static readonly TimeSpan RemoteClipboardDelay = TimeSpan.FromMilliseconds(150);

    internal static bool IsRemoteDesktop(string? processName) =>
        processName != null && RemoteDesktopProcesses.Contains(processName);

    /// <summary>
    /// True only when the focus is certainly not on a text field. When in doubt the paste
    /// goes ahead: a needless paste does nothing, a refused one makes the user paste by hand.
    /// </summary>
    internal static bool IsCertainlyNotText(FocusedElement focused) =>
        focused.ControlType is { } type
        && NeverText.Contains(type)
        && focused is { HasTextPattern: false, HasWritableValue: false, HasCaret: false };
}
