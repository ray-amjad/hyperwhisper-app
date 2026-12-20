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
///   bottom, in pixels), or null while the property has not appeared;</item>
/// <item>the frame as measured on the X server (left, right, top, bottom): how far the window sits
///   inside the top-level window the window manager reparented it into, or null when it could not
///   be measured. Used only when <c>_NET_FRAME_EXTENTS</c> is absent.</item>
/// </list>
///
/// Automatic rule: the window asks for no frame (Motif hints, <c>WindowDecorations="None"</c>).
/// A window manager that honours that reports zero extents, or a border of a pixel or two.
/// If any edge of the reported frame is at least <see cref="MinimumTitleBarExtent"/> pixels,
/// the window manager drew a title bar anyway, and native chrome is used so the window does not
/// show two title bars. Malformed extents keep the app's chrome.
///
/// A window manager that does not speak EWMH (twm) never writes <c>_NET_FRAME_EXTENTS</c> but may
/// still frame every window with its own title bar. So when the property is absent, the measured
/// frame decides with the same threshold: a window reparented with an edge of at least
/// <see cref="MinimumTitleBarExtent"/> pixels between it and its top-level frame is natively framed.
/// Mutter and KWin leave an undecorated window unreparented or at offset 0 in their frame, and with
/// no window manager at all the window is its own top-level (0,0,0,0), so both keep the app's
/// chrome. A measured edge above <see cref="MaximumPlausibleMeasuredFrame"/> is not a title bar
/// (a virtual root or desktop window, not a frame) and keeps the app's chrome.
///
/// Advertised EWMH support is deliberately not an input: with no window manager at all nothing is
/// advertised either, and native chrome there would leave the window with no title bar at all.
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

    /// <summary>
    /// A measured frame edge above this is not a frame: title bars are well under 100 px, while a
    /// window manager's virtual root or desktop window would put the window hundreds of pixels in.
    /// </summary>
    public const long MaximumPlausibleMeasuredFrame = 256;

    /// <summary>The forced mode, or null for automatic.</summary>
    public static LinuxWindowChromeMode? ParseOverride(string? value)
    {
        var trimmed = value?.Trim();
        if (string.Equals(trimmed, "app", StringComparison.OrdinalIgnoreCase)) return LinuxWindowChromeMode.App;
        if (string.Equals(trimmed, "native", StringComparison.OrdinalIgnoreCase)) return LinuxWindowChromeMode.Native;
        return null;
    }

    public static LinuxWindowChromeDecision Decide(string? overrideValue, IReadOnlyList<long>? frameExtents,
        IReadOnlyList<long>? measuredFrame = null)
    {
        switch (ParseOverride(overrideValue))
        {
            case LinuxWindowChromeMode.App:
                return new(LinuxWindowChromeMode.App, $"{OverrideVariable}=app", true);
            case LinuxWindowChromeMode.Native:
                return new(LinuxWindowChromeMode.Native, $"{OverrideVariable}=native", true);
        }

        if (frameExtents is null) return DecideFromMeasuredFrame(measuredFrame);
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

    /// <summary>No <c>_NET_FRAME_EXTENTS</c>: the frame the window was reparented into decides.</summary>
    private static LinuxWindowChromeDecision DecideFromMeasuredFrame(IReadOnlyList<long>? measured)
    {
        const string none = "the window manager reports no frame extents";
        if (measured is null) return new(LinuxWindowChromeMode.App, none, false);
        if (measured.Count != 4 || measured.Any(edge => edge is < 0 or > MaximumPlausibleMeasuredFrame))
        {
            var shown = measured.Count == 4
                ? Describe(measured)
                : $"{measured.Count.ToString(CultureInfo.InvariantCulture)} values";
            return new(LinuxWindowChromeMode.App, $"{none}, and the measured frame is not one ({shown})", false);
        }
        return measured.Max() >= MinimumTitleBarExtent
            ? new(LinuxWindowChromeMode.Native,
                $"the window manager framed the window with its own title bar but reports no frame extents (measured {Describe(measured)})",
                true)
            : new(LinuxWindowChromeMode.App, $"{none} and drew no title bar (measured {Describe(measured)})", false);
    }

    private static string Describe(IReadOnlyList<long> extents) =>
        $"left {extents[0].ToString(CultureInfo.InvariantCulture)}, right {extents[1].ToString(CultureInfo.InvariantCulture)}, "
        + $"top {extents[2].ToString(CultureInfo.InvariantCulture)}, bottom {extents[3].ToString(CultureInfo.InvariantCulture)}";
}
