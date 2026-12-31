using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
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
        XvfbProbe.RunAsync(ProbeArgument, "the overlay pointer probe", "de", "1280x800");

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
                    await CheckButtons(failures);
                    await CheckScreenInUse(failures);
                    await CheckEveryWorkspace(failures);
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

    // Each button of the bar has a name and the button role for a screen reader, shows no type name, fits
    // in the bar and does its own thing. The probe runs in German, where the words are longer.
    private static async Task CheckButtons(List<string> failures)
    {
        var viewModel = new LinuxRecordingOverlayViewModel();
        var window = new LinuxRecordingOverlayWindow(viewModel, new NoPlacement());
        var raised = "";
        window.StopRequested += (_, _) => raised += "stop ";
        window.DismissCancelRequested += (_, _) => raised += "no ";
        window.ConfirmCancelRequested += (_, _) => raised += "yes ";
        window.CopyRequested += (_, _) => raised += "copy ";
        window.RetryRequested += (_, _) => raised += "retry ";
        window.CloseRequested += (_, _) => raised += "close ";
        window.Show();
        foreach (var (state, expected) in new[]
        {
            (LinuxRecordingOverlayState.Recording, "stop "), (LinuxRecordingOverlayState.CancelConfirmation, "no yes "),
            (LinuxRecordingOverlayState.Copied, "copy close "), (LinuxRecordingOverlayState.SecureField, "copy close "),
            (LinuxRecordingOverlayState.Retry, "retry close "), (LinuxRecordingOverlayState.Pasted, ""),
        })
        {
            viewModel.Apply(new(state, true, "Status", "Default", "00:03", CopyText: "Kopieren"));
            await Task.Delay(150);
            raised = "";
            foreach (var button in window.GetVisualDescendants().OfType<Button>().Where(button => button.IsEffectivelyVisible))
            {
                var peer = ControlAutomationPeer.CreatePeerForElement(button);
                if (peer.GetAutomationControlType() != AutomationControlType.Button || string.IsNullOrWhiteSpace(peer.GetName()))
                    failures.Add($"{state}: {button.Name} is '{peer.GetName()}', a {peer.GetAutomationControlType()}, to a screen reader");
                if (button.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text?.Contains("Avalonia") == true))
                    failures.Add($"{state}: {button.Name} shows a type name");
                // White words need a coloured or see-through button; the app's own button style is white in dark mode.
                if (button.Background is not ISolidColorBrush { Color: var fill } || fill is { A: > 128, R: > 200, G: > 200, B: > 200 })
                    failures.Add($"{state}: the words of {button.Name} cannot be read on its colour");
                var left = button.TranslatePoint(default, window)?.X ?? -1;
                if (left < 8 || left + button.Bounds.Width > window.Width - 8)
                    failures.Add($"{state}: {button.Name} leaves the bar, {left} to {left + button.Bounds.Width}");
                (peer as IInvokeProvider)?.Invoke();
            }
            await Task.Delay(50);
            if (raised != expected) failures.Add($"{state}: the buttons did '{raised}', not '{expected}'");
        }
        window.Close();
    }

    // The window in front names the screen; without one, the mouse pointer does. A Wayland app in front has
    // no X window, and the pointer position XWayland knows is an old one.
    private static async Task CheckScreenInUse(List<string> failures)
    {
        MovePointer(1200, 700);
        var window = new Window { Width = 200, Height = 100, Position = new(100, 60), WindowDecorations = WindowDecorations.None };
        window.Show();
        await Task.Delay(300);
        SetActiveWindow(0);
        Check(LinuxActiveScreen.PointInUse(isWayland: false) == new PixelPoint(1200, 700), "without a window in front it is not the pointer's screen");
        Check(LinuxActiveScreen.PointInUse(isWayland: true) is null, "a Wayland app in front still gave the pointer's old place");
        SetActiveWindow(window.TryGetPlatformHandle()!.Handle);
        foreach (var isWayland in new[] { false, true })
            Check(LinuxActiveScreen.PointInUse(isWayland) == window.Position + new PixelPoint(100, 50),
                $"the window in front at {window.Position} gave {LinuxActiveScreen.PointInUse(isWayland)}");
        SetActiveWindow(0);
        window.Close();
        void Check(bool condition, string message) { if (!condition) failures.Add(message); }
    }

    private static async Task CheckEveryWorkspace(List<string> failures)
    {
        // The root window hears the message a window manager acts on once the bar is on the screen.
        var listener = XOpenDisplay(IntPtr.Zero);
        try
        {
            _ = XSelectInput(listener, XDefaultRootWindow(listener), 1 << 19);
            _ = XSync(listener, false);
            var window = await ShowOverlay("GNOME");
            var handle = window.TryGetPlatformHandle()!.Handle;
            if (ReadProperty(handle, "_NET_WM_DESKTOP") is not [var desktop] || (desktop & 0xFFFFFFFF) != 0xFFFFFFFF)
                failures.Add("the bar does not ask to be on every workspace when it opens");
            var asked = false;
            var message = new nint[24];
            while (XPending(listener) > 0)
            {
                _ = XNextEvent(listener, message);
                asked |= (int)message[0] == 33 && message[4] == handle && (message[7] & 0xFFFFFFFF) == 0xFFFFFFFF
                    && message[5] == XInternAtom(listener, "_NET_WM_DESKTOP", false);
            }
            if (!asked) failures.Add("the open bar does not ask the window manager to be on every workspace");

            // A window manager takes the property away when the bar hides.
            window.HideBestEffort();
            _ = XDeleteProperty(listener, handle, XInternAtom(listener, "_NET_WM_DESKTOP", false));
            _ = XSync(listener, false);
            window.ShowBestEffort();
            if (ReadProperty(handle, "_NET_WM_DESKTOP") is not [_])
                failures.Add("the bar does not ask to be on every workspace the second time");
            window.Close();
        }
        finally { _ = XCloseDisplay(listener); }
    }

    private static void SetActiveWindow(nint window)
    {
        var display = XOpenDisplay(IntPtr.Zero);
        _ = XChangeProperty(display, XDefaultRootWindow(display), XInternAtom(display, "_NET_ACTIVE_WINDOW", false),
            XInternAtom(display, "WINDOW", false), 32, 0, [window], 1);
        _ = XCloseDisplay(display);
    }

    private static nint[] ReadProperty(nint window, string name)
    {
        var display = XOpenDisplay(IntPtr.Zero);
        try
        {
            _ = XGetWindowProperty(display, window, XInternAtom(display, name, false), 0, 16, false, 0,
                out _, out _, out var count, out _, out var data);
            if (data == IntPtr.Zero) return [];
            var values = new nint[count];
            Marshal.Copy(data, values, 0, values.Length);
            _ = XFree(data);
            return values;
        }
        finally { _ = XCloseDisplay(display); }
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
    [DllImport("libX11.so.6")] private static extern int XSelectInput(IntPtr display, nint window, nint mask);
    [DllImport("libX11.so.6")] private static extern int XSync(IntPtr display, bool discard);
    [DllImport("libX11.so.6")] private static extern int XPending(IntPtr display);
    [DllImport("libX11.so.6")] private static extern int XNextEvent(IntPtr display, [Out] nint[] message);
    [DllImport("libX11.so.6")] private static extern int XDeleteProperty(IntPtr display, nint window, nint property);
    [DllImport("libX11.so.6")] private static extern int XFree(IntPtr data);
    [DllImport("libX11.so.6", CharSet = CharSet.Ansi)]
    private static extern nint XInternAtom(IntPtr display, string name, bool onlyIfExists);
    [DllImport("libX11.so.6")]
    private static extern int XChangeProperty(IntPtr display, nint window, nint property, nint type, int format, int mode, nint[] data, int count);
    [DllImport("libX11.so.6")] private static extern int XGetWindowProperty(IntPtr display, nint window, nint property,
        nint offset, nint length, bool delete, nint requestedType, out nint type, out int format, out nint count,
        out nint bytesAfter, out IntPtr data);
    [DllImport("libX11.so.6")] private static extern int XCloseDisplay(IntPtr display);
    [DllImport("libX11.so.6")] private static extern IntPtr XDefaultRootWindow(IntPtr display);
    [DllImport("libX11.so.6")]
    private static extern int XWarpPointer(IntPtr display, IntPtr source, IntPtr destination, int sourceX, int sourceY,
        uint sourceWidth, uint sourceHeight, int x, int y);
}
