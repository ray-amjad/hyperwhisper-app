using System.Globalization;

namespace HyperWhisper.Linux.Platform.Desktop;

/// <summary>Who draws the main window's title bar and its buttons.</summary>
public enum LinuxWindowChromeMode
{
    /// <summary>
    /// The app's own title row is the only title bar: the window asks the window manager for no
    /// frame, and the row carries minimise, maximise/restore and close, the move drag and the
    /// resize grips.
    /// </summary>
    App,

    /// <summary>
    /// The window manager's frame is the title bar. The app hides its own caption buttons and
    /// resize grips so there is never a second row of them.
    /// </summary>
    Native,
}

/// <summary>What <see cref="LinuxWindowChromePolicy.Decide"/> chose and why, for the log line.</summary>
/// <param name="Mode">The chrome to use.</param>
/// <param name="Reason">A short English line for the log. Never shown to the user.</param>
/// <param name="IsFinal">
/// True when no later observation can change the answer (an override, or a frame already seen).
/// The caller keeps re-checking the window while this is false.
/// </param>
public readonly record struct LinuxWindowChromeDecision(LinuxWindowChromeMode Mode, string Reason, bool IsFinal);

/// <summary>
/// #3236. Decides whether the main window keeps its own title row (the default since #3186) or
/// hands the title bar to the window manager. Pure, so it is tested without an X server.
///
/// Inputs:
/// <list type="bullet">
/// <item>the <see cref="OverrideVariable"/> value: <c>app</c> or <c>native</c> force a mode
///   (case and surrounding blanks ignored); anything else, or unset, means automatic;</item>
/// <item>the window's <c>_NET_FRAME_EXTENTS</c> as the window manager set it (left, right, top,
///   bottom, in pixels), or null while the property has not appeared.</item>
/// </list>
///
/// Automatic rule: the window asks for no frame (Motif hints, <c>WindowDecorations="None"</c>).
/// A window manager that honours that reports zero extents, or a border of a pixel or two.
/// If any edge of the reported frame is at least <see cref="MinimumTitleBarExtent"/> pixels,
/// the window manager drew a title bar anyway, and native chrome is used so the window does not
/// show two title bars. Missing or malformed extents keep the app's chrome: that is what every
/// window manager tested with #3186 gives, and a missing property is the common case on a
/// window manager that does not implement the hint at all (then it draws no frame either).
/// </summary>
public static class LinuxWindowChromePolicy
{
    /// <summary>The environment variable a user sets to force one mode.</summary>
    public const string OverrideVariable = "HYPERWHISPER_LINUX_WINDOW_CHROME";

    /// <summary>
    /// The smallest frame edge read as a title bar. A title bar is at least about 18 px on every
    /// desktop; a border with no title is 0 to 4 px. 10 sits between the two, so a thin border a
    /// window manager keeps around an undecorated window does not switch the chrome.
    /// </summary>
    public const long MinimumTitleBarExtent = 10;

    /// <summary>Extents above this are not a frame; the property is treated as malformed.</summary>
    public const long MaximumPlausibleExtent = 4096;

    /// <summary>The forced mode, or null for automatic.</summary>
    public static LinuxWindowChromeMode? ParseOverride(string? value)
    {
        var trimmed = value?.Trim();
        if (string.Equals(trimmed, "app", StringComparison.OrdinalIgnoreCase)) return LinuxWindowChromeMode.App;
        if (string.Equals(trimmed, "native", StringComparison.OrdinalIgnoreCase)) return LinuxWindowChromeMode.Native;
        return null;
    }

    public static LinuxWindowChromeDecision Decide(string? overrideValue, IReadOnlyList<long>? frameExtents)
    {
        switch (ParseOverride(overrideValue))
        {
            case LinuxWindowChromeMode.App:
                return new(LinuxWindowChromeMode.App, $"{OverrideVariable}=app", true);
            case LinuxWindowChromeMode.Native:
                return new(LinuxWindowChromeMode.Native, $"{OverrideVariable}=native", true);
        }

        if (frameExtents is null)
            return new(LinuxWindowChromeMode.App, "the window manager reports no frame extents", false);
        if (frameExtents.Count != 4)
            return new(LinuxWindowChromeMode.App,
                $"the window manager's frame extents are malformed ({frameExtents.Count.ToString(CultureInfo.InvariantCulture)} values)",
                false);
        foreach (var extent in frameExtents)
        {
            if (extent is < 0 or > MaximumPlausibleExtent)
                return new(LinuxWindowChromeMode.App,
                    $"the window manager's frame extents are malformed ({Describe(frameExtents)})", false);
        }

        var largest = frameExtents.Max();
        return largest >= MinimumTitleBarExtent
            ? new(LinuxWindowChromeMode.Native,
                $"the window manager drew its own frame although none was asked for (extents {Describe(frameExtents)})",
                true)
            : new(LinuxWindowChromeMode.App, $"the window manager drew no title bar (extents {Describe(frameExtents)})",
                false);
    }

    private static string Describe(IReadOnlyList<long> extents) =>
        $"left {extents[0].ToString(CultureInfo.InvariantCulture)}, right {extents[1].ToString(CultureInfo.InvariantCulture)}, "
        + $"top {extents[2].ToString(CultureInfo.InvariantCulture)}, bottom {extents[3].ToString(CultureInfo.InvariantCulture)}";
}
