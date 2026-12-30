using System.Runtime.InteropServices;
using HyperWhisper.Linux.Platform.Input;

namespace HyperWhisper.Linux.Platform.Desktop;

/// <summary>
/// #3236. Reads <c>_NET_FRAME_EXTENTS</c> (left, right, top, bottom) off one X11 window on a
/// private Display connection, so <see cref="LinuxWindowChromePolicy"/> can tell whether the
/// window manager drew a frame the window did not ask for; and, for window managers that never set
/// that property (twm and other non-EWMH ones), measures the frame directly with
/// <see cref="TryMeasureFrame"/>.
///
/// Best-effort and never throws: no libX11, no X display, a zero window id, a window that has
/// gone, or a property the window manager never set all read as null ("unknown").
/// </summary>
public static class X11WindowFrameExtents
{
    private const int Success = 0;
    private const int AnyPropertyType = 0;
    private const int MaximumItems = 16;

    /// <summary>The raw values the window manager wrote, or null when they cannot be read.</summary>
    public static IReadOnlyList<long>? TryRead(IntPtr window)
    {
        if (window == IntPtr.Zero) return null;
        try { return Read(window, "_NET_FRAME_EXTENTS", out _); }
        catch { return null; }
    }

    /// <summary>
    /// How far the window sits inside the top-level window that holds it, as left, right, top,
    /// bottom in pixels (the top-level window's own X border included), or null when it cannot be
    /// measured. The top-level window is the ancestor that is a direct child of the root: the window
    /// manager's frame when it reparented the window, the window itself when nothing did (then
    /// 0,0,0,0). A title bar shows up as a top (or other) edge of its height.
    /// </summary>
    public static IReadOnlyList<long>? TryMeasureFrame(IntPtr window)
    {
        if (window == IntPtr.Zero) return null;
        try { return Measure(window); }
        catch { return null; }
    }

    private const int MaximumTreeDepth = 32;

    private static IReadOnlyList<long>? Measure(IntPtr window)
    {
        var display = XOpenDisplay(IntPtr.Zero);
        if (display == IntPtr.Zero) return null;
        try
        {
            lock (X11HotkeyConnection.ErrorHandlerGate)
            {
                var failed = false;
                X11HotkeyNative.XErrorHandler handler = (_, _) => { failed = true; return 0; };
                var previous = X11HotkeyNative.XSetErrorHandler(Marshal.GetFunctionPointerForDelegate(handler));
                try
                {
                    // Walk up to the ancestor whose parent is the root.
                    var topLevel = window;
                    var reachedRoot = false;
                    for (var depth = 0; depth < MaximumTreeDepth; depth++)
                    {
                        var children = IntPtr.Zero;
                        var status = XQueryTree(display, topLevel, out var root, out var parent, out children, out _);
                        if (children != IntPtr.Zero) _ = XFree(children);
                        if (failed || status == 0 || root == IntPtr.Zero) return null;
                        if (parent == root || parent == IntPtr.Zero) { reachedRoot = true; break; }
                        topLevel = parent;
                    }
                    if (!reachedRoot) return null;
                    if (topLevel == window) return [0, 0, 0, 0];

                    if (XGetGeometry(display, window, out _, out _, out _, out var width, out var height, out _, out _) == 0
                        || XGetGeometry(display, topLevel, out _, out _, out _, out var frameWidth, out var frameHeight,
                            out var frameBorder, out _) == 0
                        || !XTranslateCoordinates(display, window, topLevel, 0, 0, out var x, out var y, out _))
                        return null;
                    _ = XSync(display, false);
                    if (failed) return null;
                    long border = frameBorder;
                    return
                    [
                        border + x,
                        border + (long)frameWidth - x - width,
                        border + y,
                        border + (long)frameHeight - y - height,
                    ];
                }
                finally
                {
                    X11HotkeyNative.XSetErrorHandler(previous);
                    GC.KeepAlive(handler);
                }
            }
        }
        finally { _ = XCloseDisplay(display); }
    }

    /// <summary>KWin can mark the window hidden before Avalonia receives its state change.</summary>
    public static bool IsHidden(IntPtr window)
    {
        if (window == IntPtr.Zero) return false;
        try
        {
            var states = Read(window, "_NET_WM_STATE", out var hidden);
            return hidden != 0 && states?.Contains(hidden) == true;
        }
        catch { return false; }
    }

    private static IReadOnlyList<long>? Read(IntPtr window, string name, out long hidden)
    {
        hidden = 0;
        var display = XOpenDisplay(IntPtr.Zero);
        if (display == IntPtr.Zero) return null;
        try
        {
            var property = XInternAtom(display, name, true);
            if (name == "_NET_WM_STATE") hidden = XInternAtom(display, "_NET_WM_STATE_HIDDEN", true).ToInt64();
            // "only if exists": no window manager on this server ever created the atom.
            if (property == IntPtr.Zero) return null;

            // A window id that is no longer valid raises BadWindow, and Xlib's default handler
            // exits the process. Catch it the way X11HotkeyConnection.Grab does.
            lock (X11HotkeyConnection.ErrorHandlerGate)
            {
                var failed = false;
                X11HotkeyNative.XErrorHandler handler = (_, _) => { failed = true; return 0; };
                var previous = X11HotkeyNative.XSetErrorHandler(Marshal.GetFunctionPointerForDelegate(handler));
                var data = IntPtr.Zero;
                try
                {
                    var status = XGetWindowProperty(display, window, property, 0, MaximumItems, false,
                        (IntPtr)AnyPropertyType, out var actualType, out var actualFormat, out var count,
                        out _, out data);
                    _ = XSync(display, false);
                    if (failed || status != Success || actualType == IntPtr.Zero || data == IntPtr.Zero)
                        return null;
                    // Format 32 items are C longs in client memory (8 bytes on x86_64). Any other
                    // format is not a CARDINAL[4]; report an empty list so the policy calls it
                    // malformed rather than unknown.
                    if (actualFormat != 32) return [];
                    var items = (int)Math.Min((ulong)count, MaximumItems);
                    var values = new long[items];
                    for (var index = 0; index < items; index++)
                        values[index] = Marshal.ReadIntPtr(data, index * IntPtr.Size).ToInt64();
                    return values;
                }
                finally
                {
                    if (data != IntPtr.Zero) _ = XFree(data);
                    X11HotkeyNative.XSetErrorHandler(previous);
                    GC.KeepAlive(handler);
                }
            }
        }
        finally { _ = XCloseDisplay(display); }
    }

    [DllImport("libX11.so.6")] private static extern IntPtr XOpenDisplay(IntPtr displayName);
    [DllImport("libX11.so.6")] private static extern int XCloseDisplay(IntPtr display);
    [DllImport("libX11.so.6")] private static extern int XSync(IntPtr display, [MarshalAs(UnmanagedType.Bool)] bool discard);
    [DllImport("libX11.so.6")] private static extern int XFree(IntPtr data);
    [DllImport("libX11.so.6")]
    private static extern int XQueryTree(IntPtr display, IntPtr window, out IntPtr root, out IntPtr parent,
        out IntPtr children, out uint childCount);
    [DllImport("libX11.so.6")]
    private static extern int XGetGeometry(IntPtr display, IntPtr drawable, out IntPtr root, out int x, out int y,
        out uint width, out uint height, out uint borderWidth, out uint depth);
    [DllImport("libX11.so.6")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool XTranslateCoordinates(IntPtr display, IntPtr source, IntPtr destination, int sourceX,
        int sourceY, out int destinationX, out int destinationY, out IntPtr child);
    [DllImport("libX11.so.6", CharSet = CharSet.Ansi)]
    private static extern IntPtr XInternAtom(IntPtr display, string name, [MarshalAs(UnmanagedType.Bool)] bool onlyIfExists);
    [DllImport("libX11.so.6")]
    private static extern int XGetWindowProperty(IntPtr display, IntPtr window, IntPtr property, nint longOffset,
        nint longLength, [MarshalAs(UnmanagedType.Bool)] bool delete, IntPtr requestedType, out IntPtr actualType,
        out int actualFormat, out nuint itemCount, out nuint bytesAfter, out IntPtr data);
}
