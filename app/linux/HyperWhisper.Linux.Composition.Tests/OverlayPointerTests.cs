using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Input;
using Avalonia.Threading;
using HyperWhisper.Linux;
using HyperWhisper.Linux.Overlay;

// Issue #3350. Hyprland does not answer the X11 request to move a window, so the overlay moves itself there.
// No window manager runs in the probe's Xvfb, so a request to move the window leaves it where it is.
//
// Issue #3349. On Hyprland the pointer gives the overlay the keyboard focus, so the overlay must be gone before
// a paste. The probe moves the real X pointer of its own Xvfb over the overlay.
static class OverlayPointerTests
{
    public const string ProbeArgument = "--probe-overlay-pointer";

    public static Task RunAsync() =>
        XvfbProbe.RunAsync(ProbeArgument, "the overlay pointer probe", "en", "1280x800");

    public static int RunProbe()
    {
        try
        {
            AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont().SetupWithoutStarting();
            var failures = new List<string>();
            var exit = 2;
            using var done = new CancellationTokenSource(TimeSpan.FromSeconds(50));
            Dispatcher.UIThread.Post(async () =>
            {
                try
                {
                    await CheckRelease("Hyprland", releases: true, failures);
                    foreach (var desktop in new[] { "GNOME", "KDE", "COSMIC" })
                        await CheckRelease(desktop, releases: false, failures);
                    foreach (var (desktop, moves) in new[] { ("Hyprland", true), ("COSMIC", true), ("GNOME", false), ("KDE", false) })
                        await CheckDrag(desktop, moves, failures);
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

    private static async Task CheckRelease(string desktop, bool releases, List<string> failures)
    {
        MovePointer(5, 5);
        var window = await ShowOverlay(desktop);
        if (window.ReleaseFocusBestEffort() || !window.IsVisible)
            failures.Add($"{desktop}: the overlay went away before a paste although the pointer never touched it");
        MovePointer(window.Position.X + 60, window.Position.Y + 20);
        await Task.Delay(300);
        var released = window.ReleaseFocusBestEffort();
        Console.WriteLine($"{desktop}: released={released}, visible={window.IsVisible}");
        if (released != releases || window.IsVisible == releases)
            failures.Add($"{desktop}: released={released}, visible={window.IsVisible} with the pointer on the overlay");
        window.Close();
    }

    private static async Task CheckDrag(string desktop, bool moves, List<string> failures)
    {
        var placement = new NoPlacement();
        var window = await ShowOverlay(desktop, placement);
        // The first show may save the place it opened at.
        await Task.Delay(1_000);
        var (before, savedBefore) = (window.Position, placement.Saved);
        var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, isPrimary: true);
        var held = new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed);
        window.RaiseEvent(new PointerPressedEventArgs(window, pointer, window, new Point(130, 20), 0, held, KeyModifiers.None));
        window.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, window, pointer, window,
            new Point(80, -130), 0, held, KeyModifiers.None));
        // Past the save delay.
        await Task.Delay(1_000);
        var moved = window.Position - before;
        var saved = placement.Saved != savedBefore;
        Console.WriteLine($"{desktop}: dragged by {moved}, saved={saved}");
        if (moved != (moves ? new PixelPoint(-50, -150) : default)) failures.Add($"{desktop}: a drag by -50,-150 moved the overlay by {moved}");
        if (saved != moves) failures.Add($"{desktop}: new position saved after the drag: {saved}");
        window.Close();
    }

    private static async Task<LinuxRecordingOverlayWindow> ShowOverlay(string desktop, NoPlacement? placement = null)
    {
        Environment.SetEnvironmentVariable("XDG_CURRENT_DESKTOP", desktop);
        var window = new LinuxRecordingOverlayWindow(new LinuxRecordingOverlayViewModel(), placement ?? new NoPlacement());
        window.Show();
        await Task.Delay(300);
        return window;
    }

    private static void MovePointer(int x, int y)
    {
        var display = XOpenDisplay(IntPtr.Zero);
        if (display == IntPtr.Zero) throw new InvalidOperationException("the probe has no X display");
        _ = XWarpPointer(display, IntPtr.Zero, XDefaultRootWindow(display), 0, 0, 0, 0, x, y);
        _ = XCloseDisplay(display);
    }

    private sealed class NoPlacement : ILinuxOverlayPlacementStore
    {
        public LinuxOverlayPlacement? Saved { get; private set; }
        public LinuxOverlayPlacement? Load() => null;
        public void Save(LinuxOverlayPlacement placement) => Saved = placement;
    }

    [DllImport("libX11.so.6")] private static extern IntPtr XOpenDisplay(IntPtr name);
    [DllImport("libX11.so.6")] private static extern int XCloseDisplay(IntPtr display);
    [DllImport("libX11.so.6")] private static extern IntPtr XDefaultRootWindow(IntPtr display);
    [DllImport("libX11.so.6")]
    private static extern int XWarpPointer(IntPtr display, IntPtr source, IntPtr destination, int sourceX, int sourceY,
        uint sourceWidth, uint sourceHeight, int x, int y);
}
