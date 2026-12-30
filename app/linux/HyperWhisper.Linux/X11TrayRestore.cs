using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Threading;
using HyperWhisper.Linux.Platform.Desktop;

namespace HyperWhisper.Linux;

/// <summary>Pairs tray Show with the native minimise already in flight, even if Avalonia
/// coalesces the WM's hide and restore into a single unchanged state.</summary>
internal sealed class X11TrayRestore : IDisposable
{
    private const int ClientMessage = 33, MapNotify = 19, PropertyNotify = 28, IconicState = 3;
    private const long SubstructureNotifyMask = 1L << 19, StructureNotifyMask = 1L << 17, PropertyChangeMask = 1L << 22;
    private readonly IntPtr _display, _window, _changeState, _netState;
    private readonly IDisposable? _drain;
    private bool _requested, _hidden;
    private WindowState? _restore;

    public X11TrayRestore(IntPtr window)
    {
        _window = window;
        _display = XOpenDisplay(IntPtr.Zero);
        if (_display == IntPtr.Zero) return;
        _changeState = XInternAtom(_display, "WM_CHANGE_STATE", false);
        _netState = XInternAtom(_display, "_NET_WM_STATE", false);
        // XIconifyWindow sends WM_CHANGE_STATE to the root, with the client XID in the message.
        XSelectInput(_display, XDefaultRootWindow(_display), SubstructureNotifyMask);
        XSelectInput(_display, window, StructureNotifyMask | PropertyChangeMask);
        XSync(_display, false);
        // Bound the private event queue while idle. Both decisions below drain synchronously.
        _drain = DispatcherTimer.Run(() => { Drain(sync: false); return true; }, TimeSpan.FromSeconds(1));
    }

    public void Show(WindowState state)
    {
        Drain(sync: true);
        _hidden = X11WindowFrameExtents.IsHidden(_window);
        _restore = _requested || _hidden ? state : null;
    }

    public WindowState? TakeRestore()
    {
        Drain(sync: true);
        var state = _restore;
        Reset();
        return state;
    }

    private void Drain(bool sync)
    {
        if (_display == IntPtr.Zero) return;
        if (sync) XSync(_display, false);
        var stateChanged = false;
        for (var count = XPending(_display); count > 0; count--)
        {
            XNextEvent(_display, out var e);
            if (e.Type == ClientMessage && e.Window == _window && e.Atom == _changeState && e.Data == IconicState)
            {
                Reset();
                _requested = true;
            }
            // The WM can finish restoring before Avalonia delivers the old Minimized.
            // Keep Show until TakeRestore consumes it or a new minimise supersedes it.
            else if (e.Type == MapNotify && e.MappedWindow == _window)
                _requested = _hidden = false;
            else if (e.Type == PropertyNotify && e.Window == _window && e.Atom == _netState)
                stateChanged = true;
        }
        // A WM can also remove HIDDEN without mapping the client again.
        if (stateChanged && _restore.HasValue)
        {
            var hidden = X11WindowFrameExtents.IsHidden(_window);
            if (_hidden && !hidden) _requested = false;
            // A native title-bar minimise can set HIDDEN without WM_CHANGE_STATE.
            if (hidden && !_hidden && !_requested) _restore = null;
            _hidden = hidden;
        }
    }

    private void Reset()
    {
        _requested = _hidden = false;
        _restore = null;
    }

    public void Dispose()
    {
        _drain?.Dispose();
        if (_display != IntPtr.Zero) XCloseDisplay(_display);
    }

    [StructLayout(LayoutKind.Explicit, Size = 192)]
    private struct XEvent
    {
        [FieldOffset(0)] public int Type;
        [FieldOffset(32)] public IntPtr Window;
        [FieldOffset(40)] public IntPtr Atom;
        [FieldOffset(40)] public IntPtr MappedWindow;
        [FieldOffset(56)] public long Data;
    }

    [DllImport("libX11.so.6")] private static extern IntPtr XOpenDisplay(IntPtr name);
    [DllImport("libX11.so.6")] private static extern int XCloseDisplay(IntPtr display);
    [DllImport("libX11.so.6")] private static extern IntPtr XDefaultRootWindow(IntPtr display);
    [DllImport("libX11.so.6")] private static extern int XSelectInput(IntPtr display, IntPtr window, long mask);
    [DllImport("libX11.so.6")] private static extern int XSync(IntPtr display, [MarshalAs(UnmanagedType.Bool)] bool discard);
    [DllImport("libX11.so.6")] private static extern int XPending(IntPtr display);
    [DllImport("libX11.so.6")] private static extern int XNextEvent(IntPtr display, out XEvent e);
    [DllImport("libX11.so.6")] private static extern IntPtr XInternAtom(IntPtr display, string name, [MarshalAs(UnmanagedType.Bool)] bool onlyIfExists);
}
