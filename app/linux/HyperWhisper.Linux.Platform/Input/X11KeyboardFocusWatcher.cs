using System.Runtime.InteropServices;

namespace HyperWhisper.Linux.Platform.Input;

/// <summary>
/// Tells whether one of our windows has the keyboard, by asking the X server (#3297). Avalonia's
/// Activated and Deactivated cannot be used for that: under a window manager that publishes
/// _NET_ACTIVE_WINDOW they follow that property, and Avalonia 12.1.1 reads its value at launch and
/// skips a write that repeats it (X11ActiveWindowTracker.SetActiveWindow). Openbox leaves the id of
/// the last closed window there, and the X server gives a relaunched app the same ids again, so the
/// first activation, and with it the first deactivation, is never raised.
/// The app's windows are X11 windows under Wayland too, and Xwayland moves the X focus with the
/// Wayland one. Event driven: the thread sleeps in poll() until the server reports a focus change.
/// </summary>
public sealed class X11KeyboardFocusWatcher : IDisposable
{
    private const short PollIn = 0x1;
    private const int EINTR = 4;
    private const int EfdNonBlock = 0x800;
    private const int EfdCloexec = 0x80000;
    private const nint FocusChangeMask = 1 << 21;
    private readonly IntPtr _window;
    private readonly IntPtr _display;
    private readonly int _wakeFd = -1;
    private readonly Thread? _thread;
    private volatile bool _hasFocus;
    private volatile bool _stopping;

    /// <summary>
    /// When the server cannot be watched <see cref="HasFocus"/> stays true and nothing is raised: a
    /// focused recorder box then counts as having the keyboard until the user leaves it.
    /// </summary>
    public X11KeyboardFocusWatcher(IntPtr window)
    {
        _window = window;
        _display = XOpenDisplay(IntPtr.Zero);
        if (_display == IntPtr.Zero) { _hasFocus = true; return; }
        _wakeFd = eventfd(0, EfdNonBlock | EfdCloexec);
        if (_wakeFd < 0) { _ = XCloseDisplay(_display); _display = IntPtr.Zero; _hasFocus = true; return; }
        // Selected before the first question, so no change can fall between the two.
        _ = XSelectInput(_display, window, FocusChangeMask);
        _hasFocus = Ask();
        _thread = new Thread(EventLoop) { IsBackground = true, Name = "HyperWhisper X11 focus" };
        _thread.Start();
    }

    public bool HasFocus => _hasFocus;

    /// <summary>Raised on the watcher's own thread after <see cref="HasFocus"/> changed.</summary>
    public event EventHandler? Changed;

    // The events only say "look again". Their own fields also report keyboard grabs and pointer
    // moves, which do not change who has the keyboard.
    private bool Ask()
    {
        _ = XGetInputFocus(_display, out var focused, out _);
        return focused == _window;
    }

    private void EventLoop()
    {
        var pollFds = new PollFd[2];
        while (!_stopping)
        {
            var pending = false;
            while (XPending(_display) > 0) { _ = XNextEvent(_display, out _); pending = true; }
            if (pending)
            {
                // The answer may queue the next event, so go round again before sleeping.
                var focus = Ask();
                if (focus == _hasFocus) continue;
                _hasFocus = focus;
                Changed?.Invoke(this, EventArgs.Empty);
                continue;
            }
            pollFds[0] = new PollFd { fd = XConnectionNumber(_display), events = PollIn };
            pollFds[1] = new PollFd { fd = _wakeFd, events = PollIn };
            // A real poll failure must not turn the loop into a busy spin.
            if (poll(pollFds, 2, -1) < 0 && Marshal.GetLastPInvokeError() != EINTR) Thread.Sleep(10);
        }
    }

    public void Dispose()
    {
        if (_stopping || _thread is null) return;
        _stopping = true;
        ulong one = 1;
        _ = write(_wakeFd, ref one, sizeof(ulong));
        // A thread that did not exit may still use the display and the fd, so it keeps them.
        if (!_thread.Join(TimeSpan.FromSeconds(2))) return;
        _ = close(_wakeFd);
        _ = XCloseDisplay(_display);
    }

    [StructLayout(LayoutKind.Sequential)] private struct PollFd { public int fd; public short events; public short revents; }
    [StructLayout(LayoutKind.Sequential, Size = 192)] private struct XEvent { public int type; }

    [DllImport("libc", SetLastError = true)] private static extern int poll([In, Out] PollFd[] fds, nuint nfds, int timeout);
    [DllImport("libc", SetLastError = true)] private static extern int eventfd(uint initval, int flags);
    [DllImport("libc", SetLastError = true)] private static extern nint write(int fd, ref ulong value, nint count);
    [DllImport("libc", SetLastError = true)] private static extern int close(int fd);
    [DllImport("libX11.so.6")] private static extern IntPtr XOpenDisplay(IntPtr displayName);
    [DllImport("libX11.so.6")] private static extern int XCloseDisplay(IntPtr display);
    [DllImport("libX11.so.6")] private static extern int XConnectionNumber(IntPtr display);
    [DllImport("libX11.so.6")] private static extern int XSelectInput(IntPtr display, IntPtr window, nint eventMask);
    [DllImport("libX11.so.6")] private static extern int XGetInputFocus(IntPtr display, out IntPtr focus, out int revertTo);
    [DllImport("libX11.so.6")] private static extern int XPending(IntPtr display);
    [DllImport("libX11.so.6")] private static extern int XNextEvent(IntPtr display, out XEvent eventReturn);
}
