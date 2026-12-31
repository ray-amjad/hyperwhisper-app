using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;

namespace HyperWhisper.Linux.Overlay;

/// <summary>
/// The screen the user works on: the one with the window in front, else the one with the mouse
/// pointer (macOS NSScreen.main). Null where X11 cannot tell, as when a Wayland app is in front:
/// XWayland then knows neither its window nor where the pointer is now.
/// </summary>
internal static class LinuxActiveScreen
{
    private static readonly bool IsWayland =
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));

    public static Screen? Of(Window window)
    {
        try
        {
            return PointInUse(IsWayland) is { } point ? window.Screens.ScreenFromPoint(point) : null;
        }
        catch { return null; }
    }

    internal static PixelPoint? PointInUse(bool isWayland)
    {
        var display = XOpenDisplay(IntPtr.Zero);
        if (display == IntPtr.Zero) return null;
        try
        {
            var root = XDefaultRootWindow(display);
            if (ActiveWindow(display, root) is { } active && active != 0)
            {
                if (!IsDesktop(display, active)
                    && XGetGeometry(display, active, out _, out _, out _, out var width, out var height, out _, out _) != 0
                    && XTranslateCoordinates(display, active, root, 0, 0, out var x, out var y, out _) != 0)
                    return new((int)(x + width / 2), (int)(y + height / 2));
            }
            else if (isWayland) return null;
            return XQueryPointer(display, root, out _, out _, out var pointerX, out var pointerY, out _, out _, out _) != 0
                ? new(pointerX, pointerY) : null;
        }
        finally { _ = XCloseDisplay(display); }
    }

    private static nint? ActiveWindow(IntPtr display, nint root) =>
        Longs(display, root, "_NET_ACTIVE_WINDOW") is [var window, ..] ? window : null;

    /// <summary>The desktop is one window across every screen, so it names none.</summary>
    private static bool IsDesktop(IntPtr display, nint window) =>
        Longs(display, window, "_NET_WM_WINDOW_TYPE").Contains(XInternAtom(display, "_NET_WM_WINDOW_TYPE_DESKTOP", false));

    private static nint[] Longs(IntPtr display, nint window, string property)
    {
        if (XGetWindowProperty(display, window, XInternAtom(display, property, false), 0, 16, false, 0,
                out _, out var format, out var count, out _, out var data) != 0 || data == IntPtr.Zero) return [];
        try
        {
            if (format != 32) return [];
            var values = new nint[count];
            Marshal.Copy(data, values, 0, values.Length);
            return values;
        }
        finally { _ = XFree(data); }
    }

    [DllImport("libX11.so.6")] private static extern IntPtr XOpenDisplay(IntPtr name);
    [DllImport("libX11.so.6")] private static extern int XCloseDisplay(IntPtr display);
    [DllImport("libX11.so.6")] private static extern int XFree(IntPtr data);
    [DllImport("libX11.so.6")] private static extern nint XDefaultRootWindow(IntPtr display);
    [DllImport("libX11.so.6", CharSet = CharSet.Ansi)]
    private static extern nint XInternAtom(IntPtr display, string name, bool onlyIfExists);
    [DllImport("libX11.so.6")] private static extern int XGetWindowProperty(IntPtr display, nint window, nint property,
        nint offset, nint length, bool delete, nint requestedType, out nint type, out int format, out nint count,
        out nint bytesAfter, out IntPtr data);
    [DllImport("libX11.so.6")] private static extern int XGetGeometry(IntPtr display, nint drawable, out nint root,
        out int x, out int y, out uint width, out uint height, out uint border, out uint depth);
    [DllImport("libX11.so.6")] private static extern int XTranslateCoordinates(IntPtr display, nint source, nint destination,
        int x, int y, out int destinationX, out int destinationY, out nint child);
    [DllImport("libX11.so.6")] private static extern int XQueryPointer(IntPtr display, nint window, out nint root,
        out nint child, out int rootX, out int rootY, out int x, out int y, out uint mask);
}
