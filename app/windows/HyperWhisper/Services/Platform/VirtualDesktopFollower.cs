using System.Runtime.InteropServices;

namespace HyperWhisper.Services.Platform;

/// <summary>The three questions to Windows about virtual desktops. Null means Windows did not say.</summary>
internal interface IVirtualDesktops
{
    bool? IsOnCurrentDesktop(IntPtr window);
    Guid? DesktopOf(IntPtr window);
    bool Move(IntPtr window, Guid desktop);
}

/// <summary>
/// Brings a window along when the user goes to another virtual desktop, as the macOS bar
/// joins every Space. Windows tells nobody about a switch, so this looks twice a second
/// while the window shows. It looks off the UI thread, which also serves the keyboard
/// hooks: these calls go to Explorer, and Explorer can hang.
/// </summary>
internal sealed class VirtualDesktopFollower(
    Func<IVirtualDesktops?> desktops, Func<IntPtr> foregroundWindow, TimeSpan? interval = null) : IDisposable
{
    private static readonly TimeSpan DefaultInterval = TimeSpan.FromMilliseconds(500);

    private readonly object _lock = new();
    private CancellationTokenSource? _running;

    internal static VirtualDesktopFollower ForWindows() => new(ShellVirtualDesktops.TryCreate, GetForegroundWindow);

    internal void Start(IntPtr window)
    {
        lock (_lock)
        {
            if (_running != null || window == IntPtr.Zero) return;
            _running = new CancellationTokenSource();
            _ = FollowAsync(window, _running.Token);
        }
    }

    internal void Stop()
    {
        lock (_lock)
        {
            _running?.Cancel();
            _running = null;
        }
    }

    public void Dispose() => Stop();

    /// <summary>
    /// Moves <paramref name="window"/> to the desktop of the window in front when it is not on
    /// the current one. True when it moved. While Windows still switches, the window in front
    /// can be the old one, on the same desktop: then the next look decides.
    /// </summary>
    internal static bool FollowOnce(IVirtualDesktops desktops, IntPtr window, IntPtr front)
    {
        if (desktops.IsOnCurrentDesktop(window) != false || front == IntPtr.Zero || front == window) return false;
        if (desktops.DesktopOf(front) is not { } target || target == Guid.Empty) return false;
        return desktops.DesktopOf(window) != target && desktops.Move(window, target);
    }

    private async Task FollowAsync(IntPtr window, CancellationToken token)
    {
        try
        {
            // Off the caller's thread from the first look on.
            await Task.Delay(interval ?? DefaultInterval, token).ConfigureAwait(false);
            if (desktops() is not { } shell) return;

            while (!token.IsCancellationRequested)
            {
                if (FollowOnce(shell, window, foregroundWindow()))
                    LoggingService.Debug("VirtualDesktopFollower: The recording bar moved to the current desktop");
                await Task.Delay(interval ?? DefaultInterval, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // The window was hidden.
        }
        catch (Exception ex)
        {
            LoggingService.Debug($"VirtualDesktopFollower: Stopped: {ex.Message}");
        }
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    /// <summary>The documented shell object. Every failed call answers "unknown".</summary>
    private sealed class ShellVirtualDesktops(IVirtualDesktopManager manager) : IVirtualDesktops
    {
        internal static IVirtualDesktops? TryCreate()
        {
            if (!OperatingSystem.IsWindows()) return null;
            if (Type.GetTypeFromCLSID(new Guid("aa509086-5ca9-4c25-8f95-589d3c07b48a")) is not { } type) return null;
            return Activator.CreateInstance(type) is IVirtualDesktopManager manager ? new ShellVirtualDesktops(manager) : null;
        }

        public bool? IsOnCurrentDesktop(IntPtr window) =>
            manager.IsWindowOnCurrentVirtualDesktop(window, out var on) >= 0 ? on != 0 : null;

        public Guid? DesktopOf(IntPtr window) =>
            manager.GetWindowDesktopId(window, out var id) >= 0 ? id : null;

        public bool Move(IntPtr window, Guid desktop) =>
            manager.MoveWindowToDesktop(window, ref desktop) >= 0;
    }

    [ComImport, Guid("a5cd92ff-29be-454c-8d04-d82879fb3f1b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IVirtualDesktopManager
    {
        [PreserveSig] int IsWindowOnCurrentVirtualDesktop(IntPtr window, out int onCurrentDesktop);
        [PreserveSig] int GetWindowDesktopId(IntPtr window, out Guid desktopId);
        [PreserveSig] int MoveWindowToDesktop(IntPtr window, ref Guid desktopId);
    }
}
