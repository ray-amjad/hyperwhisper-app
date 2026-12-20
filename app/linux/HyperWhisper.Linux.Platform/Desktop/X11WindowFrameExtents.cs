using System.Runtime.InteropServices;
using HyperWhisper.Linux.Platform.Input;

namespace HyperWhisper.Linux.Platform.Desktop;

/// <summary>
/// #3236. Reads <c>_NET_FRAME_EXTENTS</c> (left, right, top, bottom) off one X11 window on a
/// private Display connection, so <see cref="LinuxWindowChromePolicy"/> can tell whether the
/// window manager drew a frame the window did not ask for.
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
        try { return Read(window); }
        catch { return null; }
    }

    private static IReadOnlyList<long>? Read(IntPtr window)
    {
        var display = XOpenDisplay(IntPtr.Zero);
        if (display == IntPtr.Zero) return null;
        try
        {
            var property = XInternAtom(display, "_NET_FRAME_EXTENTS", true);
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
    [DllImport("libX11.so.6", CharSet = CharSet.Ansi)]
    private static extern IntPtr XInternAtom(IntPtr display, string name, [MarshalAs(UnmanagedType.Bool)] bool onlyIfExists);
    [DllImport("libX11.so.6")]
    private static extern int XGetWindowProperty(IntPtr display, IntPtr window, IntPtr property, nint longOffset,
        nint longLength, [MarshalAs(UnmanagedType.Bool)] bool delete, IntPtr requestedType, out IntPtr actualType,
        out int actualFormat, out nuint itemCount, out nuint bytesAfter, out IntPtr data);
}
