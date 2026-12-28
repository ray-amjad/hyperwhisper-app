namespace HyperWhisper.Linux.Overlay;

internal enum LinuxOverlayStacking
{
    // _NET_WM_WINDOW_TYPE_NOTIFICATION + _NET_WM_STATE_ABOVE, read by Mutter, KWin and X11 window managers.
    WindowManagerHints,

    // The X11 window is mapped override-redirect, so no window manager handles it. cosmic-comp ignores
    // _NET_WM_STATE_ABOVE and window types for stacking, but draws override-redirect windows above
    // every normal, sticky and fullscreen window (src/shell/focus/order.rs, Stage::OverrideRedirect).
    OverrideRedirect,
}

internal static class LinuxOverlayStackingPolicy
{
    public static LinuxOverlayStacking FromEnvironment() =>
        Choose(Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP"));

    public static LinuxOverlayStacking Choose(string? currentDesktop) =>
        !string.IsNullOrWhiteSpace(currentDesktop)
        && currentDesktop.Split(':').Any(entry => entry.Contains("COSMIC", StringComparison.OrdinalIgnoreCase))
            ? LinuxOverlayStacking.OverrideRedirect
            : LinuxOverlayStacking.WindowManagerHints;

    // With no window manager, _NET_WM_MOVERESIZE (BeginMoveDrag) has nobody to answer it, so the overlay
    // moves itself: window origin plus how far the pointer moved, all in screen pixels.
    public static LinuxOverlayPixelPoint DragTo(LinuxOverlayPixelPoint windowAtPress,
        LinuxOverlayPixelPoint pointerAtPress, LinuxOverlayPixelPoint pointerNow) =>
        new(windowAtPress.X + pointerNow.X - pointerAtPress.X, windowAtPress.Y + pointerNow.Y - pointerAtPress.Y);
}
