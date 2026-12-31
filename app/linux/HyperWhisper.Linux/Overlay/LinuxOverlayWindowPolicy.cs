using System.Runtime.InteropServices;
using Avalonia.Controls;

namespace HyperWhisper.Linux.Overlay;

internal static class LinuxOverlayWindowPolicy
{
    private const long InputHint = 1L;
    private const int PropertyReplace = 0;
    private const long AllDesktops = 0xFFFFFFFFL;

    // In order of preference (EWMH): every window manager takes the first type it knows, NOTIFICATION. Hyprland
    // looks at the whole list, and NOTIFICATION alone does not stop it from focusing a managed window when it
    // maps; UTILITY does. It ignores the "no input" hint for that choice (#3339).
    private static readonly string[] WindowTypes =
        ["_NET_WM_WINDOW_TYPE_NOTIFICATION", "_NET_WM_WINDOW_TYPE_UTILITY"];

    // Call it before the first Show as well as in Opened: Hyprland decides about focus when the window maps and
    // never looks again. Avalonia creates the X window in the Window constructor, so the XID already exists.
    public static void TryApply(Window window, bool clickThrough = false)
    {
        IntPtr display = IntPtr.Zero;
        try
        {
            var handle = window.TryGetPlatformHandle();
            if (handle is null || handle.Handle == IntPtr.Zero
                || !string.Equals(handle.HandleDescriptor, "XID", StringComparison.OrdinalIgnoreCase)) return;
            display = XOpenDisplay(IntPtr.Zero);
            if (display == IntPtr.Zero) return;
            SetAtomProperty(display, handle.Handle, "_NET_WM_WINDOW_TYPE", WindowTypes);
            SetAtomProperty(display, handle.Handle, "_NET_WM_STATE",
                ["_NET_WM_STATE_ABOVE", "_NET_WM_STATE_SKIP_TASKBAR", "_NET_WM_STATE_SKIP_PAGER", "_NET_WM_STATE_STICKY"]);
            // On every workspace, so it stays in view when the user goes to another one while recording.
            SetProperty(display, handle.Handle, "_NET_WM_DESKTOP", "CARDINAL", [new IntPtr(AllDesktops)]);
            RequestAllDesktops(display, handle.Handle);
            var hints = new XWindowManagerHints { Flags = InputHint, Input = 0 };
            _ = XSetWMHints(display, handle.Handle, ref hints);
            if (clickThrough)
                _ = XShapeCombineRectangles(display, handle.Handle, ShapeInput, 0, 0,
                    IntPtr.Zero, 0, ShapeSet, Unsorted);
            _ = XFlush(display);
        }
        catch { /* Window-manager hints are best-effort. */ }
        finally { if (display != IntPtr.Zero) _ = XCloseDisplay(display); }
    }

    // Must run before the first Show: X11 reads override-redirect when the window is mapped. Avalonia creates
    // the X window in the Window constructor, so the XID already exists here. Returns false when the
    // window is not an X11 window or the X server refused, and the caller keeps the managed-window path.
    public static bool TryMakeOverrideRedirect(Window window)
    {
        IntPtr display = IntPtr.Zero;
        try
        {
            var handle = window.TryGetPlatformHandle();
            if (handle is null || handle.Handle == IntPtr.Zero
                || !string.Equals(handle.HandleDescriptor, "XID", StringComparison.OrdinalIgnoreCase)) return false;
            display = XOpenDisplay(IntPtr.Zero);
            if (display == IntPtr.Zero) return false;
            var attributes = new XSetWindowAttributes { OverrideRedirect = 1 };
            _ = XChangeWindowAttributes(display, handle.Handle, CWOverrideRedirect, ref attributes);
            // XSync, not XFlush: the attribute must reach the server before Avalonia maps the window
            // on its own connection.
            _ = XSync(display, false);
            return XGetWindowAttributes(display, handle.Handle, out var current) != 0 && current.OverrideRedirect != 0;
        }
        catch { return false; }
        finally { if (display != IntPtr.Zero) _ = XCloseDisplay(display); }
    }

    private static void SetAtomProperty(IntPtr display, IntPtr window, string propertyName,
        IReadOnlyList<string> values) =>
        SetProperty(display, window, propertyName, "ATOM", [.. values.Select(value => XInternAtom(display, value, false))]);

    private static void SetProperty(IntPtr display, IntPtr window, string propertyName, string type,
        IReadOnlyList<IntPtr> values)
    {
        var property = XInternAtom(display, propertyName, false);
        var atomType = XInternAtom(display, type, false);
        if (property == IntPtr.Zero || atomType == IntPtr.Zero) return;
        var native = Marshal.AllocHGlobal(values.Count * IntPtr.Size);
        try
        {
            for (var index = 0; index < values.Count; index++)
                Marshal.WriteIntPtr(native, index * IntPtr.Size, values[index]);
            _ = XChangeProperty(display, window, property, atomType, 32, PropertyReplace, native, values.Count);
        }
        finally { Marshal.FreeHGlobal(native); }
    }

    // A window manager reads the property when the window maps. After that it only listens to this message (EWMH).
    private static void RequestAllDesktops(IntPtr display, IntPtr window)
    {
        var message = new XClientMessage
        {
            Type = ClientMessage, Window = window, Format = 32,
            MessageType = XInternAtom(display, "_NET_WM_DESKTOP", false),
            Desktop = new IntPtr(AllDesktops), Source = new IntPtr(1),
        };
        _ = XSendEvent(display, XDefaultRootWindow(display), false, SubstructureNotify | SubstructureRedirect, ref message);
    }

    private const int ClientMessage = 33;
    private const long SubstructureNotify = 1L << 19;
    private const long SubstructureRedirect = 1L << 20;

    // The size is the one of XEvent, which Xlib copies whole.
    [StructLayout(LayoutKind.Sequential, Size = 192)]
    private struct XClientMessage
    {
        public int Type;
        public IntPtr Serial;
        public int SendEvent;
        public IntPtr Display;
        public IntPtr Window;
        public IntPtr MessageType;
        public int Format;
        public IntPtr Desktop;
        public IntPtr Source;
    }

    [DllImport("libX11.so.6")] private static extern IntPtr XDefaultRootWindow(IntPtr display);
    [DllImport("libX11.so.6")] private static extern int XSendEvent(IntPtr display, IntPtr window, bool propagate,
        long eventMask, ref XClientMessage message);

    [StructLayout(LayoutKind.Sequential)]
    private struct XWindowManagerHints
    {
        public long Flags;
        public int Input;
        public int InitialState;
        public IntPtr IconPixmap;
        public IntPtr IconWindow;
        public int IconX;
        public int IconY;
        public IntPtr IconMask;
        public IntPtr WindowGroup;
    }

    private const ulong CWOverrideRedirect = 1UL << 9;

    [StructLayout(LayoutKind.Sequential)]
    private struct XSetWindowAttributes
    {
        public IntPtr BackgroundPixmap;
        public IntPtr BackgroundPixel;
        public IntPtr BorderPixmap;
        public IntPtr BorderPixel;
        public int BitGravity;
        public int WinGravity;
        public int BackingStore;
        public IntPtr BackingPlanes;
        public IntPtr BackingPixel;
        public int SaveUnder;
        public IntPtr EventMask;
        public IntPtr DoNotPropagateMask;
        public int OverrideRedirect;
        public IntPtr Colormap;
        public IntPtr Cursor;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XWindowAttributes
    {
        public int X;
        public int Y;
        public int Width;
        public int Height;
        public int BorderWidth;
        public int Depth;
        public IntPtr Visual;
        public IntPtr Root;
        public int Class;
        public int BitGravity;
        public int WinGravity;
        public int BackingStore;
        public IntPtr BackingPlanes;
        public IntPtr BackingPixel;
        public int SaveUnder;
        public IntPtr Colormap;
        public int MapInstalled;
        public int MapState;
        public IntPtr AllEventMasks;
        public IntPtr YourEventMask;
        public IntPtr DoNotPropagateMask;
        public int OverrideRedirect;
        public IntPtr Screen;
    }

    [DllImport("libX11.so.6")]
    private static extern int XChangeWindowAttributes(IntPtr display, IntPtr window,
        ulong valueMask, ref XSetWindowAttributes attributes);
    [DllImport("libX11.so.6")]
    private static extern int XGetWindowAttributes(IntPtr display, IntPtr window,
        out XWindowAttributes attributes);
    [DllImport("libX11.so.6")] private static extern int XSync(IntPtr display, bool discard);
    [DllImport("libX11.so.6")] private static extern IntPtr XOpenDisplay(IntPtr displayName);
    [DllImport("libX11.so.6")] private static extern int XCloseDisplay(IntPtr display);
    [DllImport("libX11.so.6", CharSet = CharSet.Ansi)]
    private static extern IntPtr XInternAtom(IntPtr display, string name, bool onlyIfExists);
    [DllImport("libX11.so.6")] private static extern int XChangeProperty(IntPtr display, IntPtr window,
        IntPtr property, IntPtr type, int format, int mode, IntPtr data, int elementCount);
    [DllImport("libX11.so.6")] private static extern int XSetWMHints(IntPtr display, IntPtr window,
        ref XWindowManagerHints hints);
    [DllImport("libX11.so.6")] private static extern int XFlush(IntPtr display);
    private const int ShapeInput = 2;
    private const int ShapeSet = 0;
    private const int Unsorted = 0;
    [DllImport("libXext.so.6")]
    private static extern int XShapeCombineRectangles(IntPtr display, IntPtr window, int destinationKind,
        int xOffset, int yOffset, IntPtr rectangles, int count, int operation, int ordering);
}
