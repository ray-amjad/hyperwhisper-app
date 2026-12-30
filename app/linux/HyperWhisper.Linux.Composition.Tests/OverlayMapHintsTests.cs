using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using HyperWhisper.Linux;
using HyperWhisper.Linux.Overlay;

// Issue #3339. Hyprland decides whether a new X11 window gets the keyboard while it handles that window's
// MapRequest, so hints written after Show are too late. The probe reads the properties once before Show, and
// once at the MapRequest as a tiny window manager, which catches Avalonia writing its own values over them.
static class OverlayMapHintsTests
{
    public const string ProbeArgument = "--probe-overlay-map-hints";

    public static Task RunAsync() =>
        XvfbProbe.RunAsync(ProbeArgument, "the #3339 overlay map-hints probe", "en", "1280x800");

    public static int RunProbe()
    {
        try
        {
            Environment.SetEnvironmentVariable("XDG_CURRENT_DESKTOP", "Hyprland");
            using var manager = new ProbeWindowManager();
            AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont().SetupWithoutStarting();
            var failures = new List<string>();
            var exit = 2;
            using var done = new CancellationTokenSource(TimeSpan.FromSeconds(50));
            Dispatcher.UIThread.Post(async () =>
            {
                try
                {
                    await CheckManaged(manager, "recording overlay", Overlay(), failures);
                    await CheckTopEdge(manager, failures);
                    await CheckManaged(manager, "error toast", new LinuxErrorToastWindow(), failures);
                    await CheckManaged(manager, "mode toast", new LinuxModeChangeToastWindow(), failures);
                    await CheckManaged(manager, "file progress", new LinuxFileTranscriptionProgressWindow(), failures);
                    Environment.SetEnvironmentVariable("XDG_CURRENT_DESKTOP", "COSMIC");
                    await CheckOverrideRedirect(manager, Overlay(), failures);
                    exit = failures.Count == 0 ? 0 : 1;
                }
                catch (Exception exception) { Console.Error.WriteLine(exception); }
                finally { done.Cancel(); }
            });
            Dispatcher.UIThread.MainLoop(done.Token);
            foreach (var failure in failures) Console.Error.WriteLine($"FAIL {failure}");
            return exit;
        }
        catch (Exception exception) { Console.Error.WriteLine(exception); return 2; }
    }

    private static LinuxRecordingOverlayWindow Overlay() => new(new LinuxRecordingOverlayViewModel(), new Placement(null));

    private static async Task CheckTopEdge(ProbeWindowManager manager, List<string> failures)
    {
        var overlay = new LinuxRecordingOverlayWindow(new LinuxRecordingOverlayViewModel(), new Placement(new(0, 0)));
        overlay.Show();
        var screen = overlay.Screens.ScreenFromWindow(overlay) ?? overlay.Screens.Primary!;
        var work = screen.WorkingArea;
        var scale = screen.Scaling;
        var target = LinuxModeChangeToastWindow.TargetAbove(overlay,
            (int)Math.Round(200 * scale), (int)Math.Round(36 * scale), scale, work);
        if (overlay.AnchorPosition.Y != work.Y || target.Y != work.Y || target.X < work.X)
            failures.Add($"mode toast at {target} for a saved top-left overlay in {work}");
        await manager.NextAsync(overlay.TryGetPlatformHandle()!.Handle);
        overlay.Close();
    }

    private static async Task CheckManaged(ProbeWindowManager manager, string name, Window window, List<string> failures)
    {
        Check(name + ", before show", ProbeWindowManager.ReadNow(window.TryGetPlatformHandle()!.Handle), failures);
        // Twice: the overlays are hidden and shown again, and every Show is a new MapRequest.
        for (var show = 1; show <= 2; show++)
        {
            window.Show();
            // Before pumping X events, Position can still be (0,0) on the first map (#3269).
            if (show == 1 && window is LinuxRecordingOverlayWindow overlay)
            {
                var screen = overlay.Screens.ScreenFromWindow(overlay) ?? overlay.Screens.Primary!;
                var scale = screen.Scaling;
                var work = screen.WorkingArea;
                // A stale notification can arrive before X11 acknowledges the requested move.
                typeof(WindowBase).GetMethod("HandlePositionChanged", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(overlay, [new PixelPoint(0, 0)]);
                var target = LinuxModeChangeToastWindow.TargetAbove(overlay,
                    (int)Math.Round(200 * scale), (int)Math.Round(36 * scale), scale, work);
                var expected = new PixelPoint(work.X + work.Width / 2 - (int)Math.Round(100 * scale),
                    work.Bottom - (int)Math.Round((20 + overlay.Height + 12 + 36) * scale));
                if (target != expected) failures.Add($"first mode toast at {target}, expected {expected}");

                var anchor = overlay.AnchorPosition;
                for (var i = 0; i < 100 && overlay.Position != anchor; i++) await Task.Delay(10);
                if (overlay.Position != anchor) failures.Add("overlay never reached the requested position");
                var next = new PixelPoint(anchor.X, anchor.Y - 50);
                overlay.Position = next;
                for (var i = 0; i < 100 && overlay.Position != next; i++) await Task.Delay(10);
                if (overlay.AnchorPosition != next) failures.Add("mode toast did not follow the overlay after restore");
            }
            var seen = await manager.NextAsync(window.TryGetPlatformHandle()!.Handle);
            Check($"{name}, show {show}", seen, failures);
            window.Hide();
        }
        window.Close();
    }

    private static void Check(string step, Mapped seen, List<string> failures)
    {
        Console.WriteLine($"{step}: {seen}");
        if (seen.OverrideRedirect) failures.Add($"{step}: mapped override-redirect");
        // NOTIFICATION first: the type every other window manager acts on must not change.
        if (seen.Types.FirstOrDefault() != "_NET_WM_WINDOW_TYPE_NOTIFICATION")
            failures.Add($"{step}: the first type is not NOTIFICATION");
        // The type that makes Hyprland skip the initial focus of a managed window.
        if (!seen.Types.Contains("_NET_WM_WINDOW_TYPE_UTILITY"))
            failures.Add($"{step}: no UTILITY type, so Hyprland focuses the window");
        if (seen.AcceptsInput) failures.Add($"{step}: WM_HINTS did not refuse input");
    }

    private static async Task CheckOverrideRedirect(ProbeWindowManager manager, Window window, List<string> failures)
    {
        window.Show();
        var seen = await manager.NextAsync(window.TryGetPlatformHandle()!.Handle);
        Console.WriteLine($"recording overlay on COSMIC: {seen}");
        if (!seen.OverrideRedirect) failures.Add("the COSMIC overlay was not mapped override-redirect");
        window.Close();
    }

    private sealed class Placement(LinuxOverlayPlacement? saved) : ILinuxOverlayPlacementStore
    {
        public LinuxOverlayPlacement? Load() => saved;
        public void Save(LinuxOverlayPlacement placement) { }
    }

    private sealed record Mapped(bool OverrideRedirect, string[] Types, bool AcceptsInput)
    {
        public override string ToString() =>
            $"override-redirect={OverrideRedirect}, types=[{string.Join(", ", Types)}], accepts input={AcceptsInput}";
    }

    private sealed class ProbeWindowManager : IDisposable
    {
        private const int MapNotify = 19, MapRequest = 20, ConfigureRequest = 23;
        private const long SubstructureNotifyMask = 1L << 19, SubstructureRedirectMask = 1L << 20;
        private const long InputHint = 1;

        private readonly ConcurrentQueue<(IntPtr Window, Mapped Mapped)> _maps = new();
        private readonly CancellationTokenSource _stop = new();
        private readonly IntPtr _display;
        private readonly Thread _thread;

        public ProbeWindowManager()
        {
            _display = XOpenDisplay(IntPtr.Zero);
            if (_display == IntPtr.Zero) throw new InvalidOperationException("the probe has no X display");
            _ = XSelectInput(_display, XDefaultRootWindow(_display), SubstructureNotifyMask | SubstructureRedirectMask);
            _ = XSync(_display, false);
            _thread = new Thread(Run) { IsBackground = true, Name = "probe window manager" };
            _thread.Start();
        }

        public async Task<Mapped> NextAsync(IntPtr window)
        {
            for (var attempt = 0; attempt < 200; attempt++)
            {
                while (_maps.TryDequeue(out var map))
                    if (map.Window == window) return map.Mapped;
                await Task.Delay(50);
            }
            throw new TimeoutException($"window 0x{window:x} was never mapped");
        }

        /// <summary>The properties as they are now, on a connection of its own: _display belongs to the thread.</summary>
        public static Mapped ReadNow(IntPtr window)
        {
            var display = XOpenDisplay(IntPtr.Zero);
            if (display == IntPtr.Zero) throw new InvalidOperationException("the probe has no X display");
            try { return Read(display, window, overrideRedirect: false); }
            finally { _ = XCloseDisplay(display); }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _thread.Join();
            _ = XCloseDisplay(_display);
            _stop.Dispose();
        }

        // Every call on _display after the constructor is made on this thread.
        private void Run()
        {
            while (!_stop.IsCancellationRequested)
            {
                if (XPending(_display) == 0) { Thread.Sleep(5); continue; }
                _ = XNextEvent(_display, out var ev);
                switch (ev.Type)
                {
                    case MapRequest:
                        _maps.Enqueue((ev.Window, Read(_display, ev.Window, overrideRedirect: false)));
                        _ = XMapWindow(_display, ev.Window);
                        break;
                    // Only an override-redirect window maps without asking.
                    case MapNotify when (int)ev.Word6 != 0:
                        _maps.Enqueue((ev.Window, Read(_display, ev.Window, overrideRedirect: true)));
                        break;
                    case ConfigureRequest:
                        _ = XMoveResizeWindow(_display, ev.Window, (int)ev.Word6, (int)(ev.Word6 >> 32),
                            (uint)ev.Word7, (uint)(ev.Word7 >> 32));
                        break;
                }
            }
        }

        private static Mapped Read(IntPtr display, IntPtr window, bool overrideRedirect)
        {
            var types = new List<string>();
            if (XGetWindowProperty(display, window, XInternAtom(display, "_NET_WM_WINDOW_TYPE", false), 0, 32, false,
                    XInternAtom(display, "ATOM", false), out _, out _, out var count, out _, out var data) == 0
                && data != IntPtr.Zero)
            {
                for (var index = 0; index < (int)count; index++)
                {
                    var name = XGetAtomName(display, Marshal.ReadIntPtr(data, index * IntPtr.Size));
                    types.Add(Marshal.PtrToStringAnsi(name) ?? "");
                    _ = XFree(name);
                }
                _ = XFree(data);
            }
            // XWMHints starts with `long flags; Bool input;`. No input hint means the window accepts input.
            var acceptsInput = true;
            var hints = XGetWMHints(display, window);
            if (hints != IntPtr.Zero)
            {
                acceptsInput = (Marshal.ReadInt64(hints) & InputHint) == 0 || Marshal.ReadInt32(hints, 8) != 0;
                _ = XFree(hints);
            }
            return new(overrideRedirect, [.. types], acceptsInput);
        }

        // The 64-bit XEvent (192 bytes). MapRequest, MapNotify and ConfigureRequest agree up to the window;
        // Word6 is then MapNotify's override_redirect or ConfigureRequest's x and y, and Word7 its size.
        [StructLayout(LayoutKind.Explicit, Size = 192)]
        private struct XEvent
        {
            [FieldOffset(0)] public int Type;
            [FieldOffset(40)] public IntPtr Window;
            [FieldOffset(48)] public long Word6;
            [FieldOffset(56)] public long Word7;
        }

        [DllImport("libX11.so.6")] private static extern IntPtr XOpenDisplay(IntPtr name);
        [DllImport("libX11.so.6")] private static extern int XCloseDisplay(IntPtr display);
        [DllImport("libX11.so.6")] private static extern IntPtr XDefaultRootWindow(IntPtr display);
        [DllImport("libX11.so.6")] private static extern int XSelectInput(IntPtr display, IntPtr window, long mask);
        [DllImport("libX11.so.6")] private static extern int XSync(IntPtr display, bool discard);
        [DllImport("libX11.so.6")] private static extern int XPending(IntPtr display);
        [DllImport("libX11.so.6")] private static extern int XNextEvent(IntPtr display, out XEvent ev);
        [DllImport("libX11.so.6")] private static extern int XMapWindow(IntPtr display, IntPtr window);
        [DllImport("libX11.so.6")]
        private static extern int XMoveResizeWindow(IntPtr display, IntPtr window, int x, int y, uint width, uint height);
        [DllImport("libX11.so.6", CharSet = CharSet.Ansi)]
        private static extern IntPtr XInternAtom(IntPtr display, string name, bool onlyIfExists);
        [DllImport("libX11.so.6")] private static extern IntPtr XGetAtomName(IntPtr display, IntPtr atom);
        [DllImport("libX11.so.6")] private static extern IntPtr XGetWMHints(IntPtr display, IntPtr window);
        [DllImport("libX11.so.6")] private static extern int XFree(IntPtr data);
        [DllImport("libX11.so.6")]
        private static extern int XGetWindowProperty(IntPtr display, IntPtr window, IntPtr property, long offset,
            long length, bool delete, IntPtr requestedType, out IntPtr actualType, out int actualFormat,
            out nuint count, out nuint bytesAfter, out IntPtr data);
    }
}
