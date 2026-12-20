using System.Runtime.InteropServices;

/// <summary>
/// #3236. The smallest window manager that lets a WindowState request round-trip under a bare Xvfb:
/// it maps and configures windows as asked, and answers the EWMH requests Avalonia's X11 backend
/// sends to the root window by writing _NET_WM_STATE back on the window, which is how the backend
/// learns the new state. _NET_WM_STATE add/remove/toggle of MAXIMIZED_VERT/HORZ also resizes the
/// window to the screen and back; WM_CHANGE_STATE(Iconic) adds _NET_WM_STATE_HIDDEN and unmaps; a
/// later map request removes HIDDEN. No frames, no focus policy, no stacking.
///
/// It runs on its own thread with its own Display, so no Xlib call shares Avalonia's connection.
/// </summary>
sealed class FakeX11WindowManager : IDisposable
{
    private const long SubstructureNotifyMask = 1L << 19;
    private const long SubstructureRedirectMask = 1L << 20;
    private const int MapRequest = 20, ConfigureRequest = 23, ClientMessage = 33;
    private const int IconicState = 3;

    private readonly IntPtr _display;
    private readonly IntPtr _root;
    private readonly Thread _thread;
    private readonly Dictionary<IntPtr, (int X, int Y, int Width, int Height)> _restore = [];
    private readonly Dictionary<IntPtr, HashSet<IntPtr>> _states = [];
    private volatile bool _stop;
    private readonly IntPtr _netWmState, _maxVert, _maxHorz, _hidden, _changeState, _atom;
    private readonly int _screenWidth, _screenHeight;

    private FakeX11WindowManager(IntPtr display)
    {
        _display = display;
        _root = XDefaultRootWindow(display);
        var screen = XDefaultScreen(display);
        _screenWidth = XDisplayWidth(display, screen);
        _screenHeight = XDisplayHeight(display, screen);
        _netWmState = XInternAtom(display, "_NET_WM_STATE", false);
        _maxVert = XInternAtom(display, "_NET_WM_STATE_MAXIMIZED_VERT", false);
        _maxHorz = XInternAtom(display, "_NET_WM_STATE_MAXIMIZED_HORZ", false);
        _hidden = XInternAtom(display, "_NET_WM_STATE_HIDDEN", false);
        _changeState = XInternAtom(display, "WM_CHANGE_STATE", false);
        _atom = XInternAtom(display, "ATOM", false);
        _thread = new Thread(Run) { IsBackground = true, Name = "fake-x11-wm" };
    }

    /// <summary>Takes the window-manager role on $DISPLAY, or returns null when another one holds it.</summary>
    public static FakeX11WindowManager? Start()
    {
        var display = XOpenDisplay(IntPtr.Zero);
        if (display == IntPtr.Zero) return null;
        var manager = new FakeX11WindowManager(display);
        var failed = false;
        XErrorHandler handler = (_, _) => { failed = true; return 0; };
        var previous = XSetErrorHandler(Marshal.GetFunctionPointerForDelegate(handler));
        _ = XSelectInput(display, manager._root, (IntPtr)(SubstructureRedirectMask | SubstructureNotifyMask));
        _ = XSync(display, false);
        XSetErrorHandler(previous);
        GC.KeepAlive(handler);
        if (failed) { _ = XCloseDisplay(display); return null; }
        manager._thread.Start();
        return manager;
    }

    private void Run()
    {
        var buffer = Marshal.AllocHGlobal(192);
        try
        {
            while (!_stop)
            {
                if (XPending(_display) == 0) { Thread.Sleep(5); continue; }
                _ = XNextEvent(_display, buffer);
                switch (Marshal.ReadInt32(buffer, 0))
                {
                    case MapRequest:
                        var mapped = Marshal.ReadIntPtr(buffer, 40);
                        if (State(mapped).Remove(_hidden)) WriteState(mapped);
                        _ = XMapWindow(_display, mapped);
                        break;
                    case ConfigureRequest:
                        var changes = new XWindowChanges
                        {
                            X = Marshal.ReadInt32(buffer, 48), Y = Marshal.ReadInt32(buffer, 52),
                            Width = Marshal.ReadInt32(buffer, 56), Height = Marshal.ReadInt32(buffer, 60),
                            BorderWidth = Marshal.ReadInt32(buffer, 64), Sibling = Marshal.ReadIntPtr(buffer, 72),
                            StackMode = Marshal.ReadInt32(buffer, 80),
                        };
                        _ = XConfigureWindow(_display, Marshal.ReadIntPtr(buffer, 40),
                            (uint)Marshal.ReadInt64(buffer, 88), ref changes);
                        break;
                    case ClientMessage:
                        OnClientMessage(Marshal.ReadIntPtr(buffer, 32), Marshal.ReadIntPtr(buffer, 40),
                            [Marshal.ReadInt64(buffer, 56), Marshal.ReadInt64(buffer, 64), Marshal.ReadInt64(buffer, 72)]);
                        break;
                }
                _ = XFlush(_display);
            }
        }
        catch { /* The probe reports what it saw; a dead fake WM shows up as a failed check. */ }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private HashSet<IntPtr> State(IntPtr window) =>
        _states.TryGetValue(window, out var set) ? set : _states[window] = [];

    private void OnClientMessage(IntPtr window, IntPtr type, long[] data)
    {
        if (type == _changeState && data[0] == IconicState)
        {
            State(window).Add(_hidden);
            WriteState(window);
            _ = XUnmapWindow(_display, window);
            return;
        }
        if (type != _netWmState) return;
        var state = State(window);
        var wasMaximized = state.Contains(_maxVert) && state.Contains(_maxHorz);
        foreach (var atom in new[] { (IntPtr)data[1], (IntPtr)data[2] })
        {
            if (atom == IntPtr.Zero) continue;
            var add = data[0] switch { 0 => false, 1 => true, _ => !state.Contains(atom) };
            if (add) state.Add(atom); else state.Remove(atom);
        }
        var isMaximized = state.Contains(_maxVert) && state.Contains(_maxHorz);
        if (isMaximized && !wasMaximized)
        {
            if (XGetGeometry(_display, window, out _, out var x, out var y, out var width, out var height, out _, out _) != 0)
                _restore[window] = (x, y, (int)width, (int)height);
            _ = XMoveResizeWindow(_display, window, 0, 0, (uint)_screenWidth, (uint)_screenHeight);
        }
        else if (!isMaximized && wasMaximized && _restore.Remove(window, out var before))
            _ = XMoveResizeWindow(_display, window, before.X, before.Y, (uint)before.Width, (uint)before.Height);
        WriteState(window);
    }

    private void WriteState(IntPtr window)
    {
        var atoms = State(window).ToArray();
        var data = Marshal.AllocHGlobal(Math.Max(1, atoms.Length) * IntPtr.Size);
        try
        {
            for (var index = 0; index < atoms.Length; index++) Marshal.WriteIntPtr(data, index * IntPtr.Size, atoms[index]);
            _ = XChangeProperty(_display, window, _netWmState, _atom, 32, 0, data, atoms.Length);
        }
        finally { Marshal.FreeHGlobal(data); }
    }

    public void Dispose()
    {
        _stop = true;
        _thread.Join(TimeSpan.FromSeconds(2));
        _ = XCloseDisplay(_display);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XWindowChanges
    {
        public int X, Y, Width, Height, BorderWidth;
        public IntPtr Sibling;
        public int StackMode;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int XErrorHandler(IntPtr display, IntPtr errorEvent);
    [DllImport("libX11.so.6")] private static extern IntPtr XOpenDisplay(IntPtr name);
    [DllImport("libX11.so.6")] private static extern int XCloseDisplay(IntPtr display);
    [DllImport("libX11.so.6")] private static extern IntPtr XDefaultRootWindow(IntPtr display);
    [DllImport("libX11.so.6")] private static extern int XDefaultScreen(IntPtr display);
    [DllImport("libX11.so.6")] private static extern int XDisplayWidth(IntPtr display, int screen);
    [DllImport("libX11.so.6")] private static extern int XDisplayHeight(IntPtr display, int screen);
    [DllImport("libX11.so.6")] private static extern int XSelectInput(IntPtr display, IntPtr window, IntPtr mask);
    [DllImport("libX11.so.6")] private static extern int XSync(IntPtr display, [MarshalAs(UnmanagedType.Bool)] bool discard);
    [DllImport("libX11.so.6")] private static extern int XFlush(IntPtr display);
    [DllImport("libX11.so.6")] private static extern int XPending(IntPtr display);
    [DllImport("libX11.so.6")] private static extern int XNextEvent(IntPtr display, IntPtr eventReturn);
    [DllImport("libX11.so.6")] private static extern int XMapWindow(IntPtr display, IntPtr window);
    [DllImport("libX11.so.6")] private static extern int XUnmapWindow(IntPtr display, IntPtr window);
    [DllImport("libX11.so.6")] private static extern int XConfigureWindow(IntPtr display, IntPtr window, uint valueMask, ref XWindowChanges changes);
    [DllImport("libX11.so.6")] private static extern int XMoveResizeWindow(IntPtr display, IntPtr window, int x, int y, uint width, uint height);
    [DllImport("libX11.so.6")]
    private static extern int XGetGeometry(IntPtr display, IntPtr drawable, out IntPtr root, out int x, out int y,
        out uint width, out uint height, out uint borderWidth, out uint depth);
    [DllImport("libX11.so.6")] private static extern IntPtr XSetErrorHandler(IntPtr handler);
    [DllImport("libX11.so.6", CharSet = CharSet.Ansi)]
    private static extern IntPtr XInternAtom(IntPtr display, string name, [MarshalAs(UnmanagedType.Bool)] bool onlyIfExists);
    [DllImport("libX11.so.6")]
    private static extern int XChangeProperty(IntPtr display, IntPtr window, IntPtr property, IntPtr type, int format,
        int mode, IntPtr data, int elementCount);
}
