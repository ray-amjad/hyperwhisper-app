using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HyperWhisper.Linux;
using HyperWhisper.Linux.Platform.Desktop;

// Issue #3236. The real MainWindow's title bar under Xvfb, with FakeX11WindowManager answering the
// window-state requests, driven through the same handlers a click, a double-click and Tab reach:
// - app chrome: three named, tab-reachable caption buttons; maximise/restore swaps WindowState, its
//   screen-reader name and the grips; a double-click on the title row toggles maximise and a single
//   press does not; minimise; eight grips that are neither tab stops nor in the accessibility tree;
//   the window grows past its old fixed 1000x680;
// - fallback: once _NET_FRAME_EXTENTS shows a title bar (written here the way a window manager that
//   ignores the no-frame hint would), the window takes native decorations and hides its own caption
//   buttons and grips; the reader survives a window id that does not exist;
// - HYPERWHISPER_LINUX_WINDOW_CHROME=native: native chrome from the first frame;
// - a window manager without EWMH (twm): FakeX11WindowManager in framing mode reparents the window
//   under a 23 px title strip and writes no _NET_FRAME_EXTENTS; the window's own timed probes
//   measure that frame and switch to native chrome with no help from the test.
static class WindowChromeRenderTests
{
    public const string ProbeArgument = "--probe-window-chrome";
    public const string NativeProbeArgument = "--probe-window-chrome-native";
    public const string FramedProbeArgument = "--probe-window-chrome-framed";

    public static Task RunAsync() =>
        XvfbProbe.RunAsync(ProbeArgument, "the #3236 window chrome probe", "en", "1920x1080");

    public static Task RunNativeAsync() =>
        XvfbProbe.RunAsync(NativeProbeArgument, "the #3236 forced native chrome probe", "en", "1920x1080");

    public static Task RunFramedAsync() =>
        XvfbProbe.RunAsync(FramedProbeArgument, "the #3236 non-EWMH framed window probe", "en", "1920x1080");

    public static int RunProbe(bool forceNative, bool framed = false)
    {
        try
        {
            if (forceNative) Environment.SetEnvironmentVariable(LinuxWindowChromePolicy.OverrideVariable, "native");
            // Bare Xvfb has no window manager, so a WindowState request would never come back as a
            // state change. The fake one answers the EWMH requests the way a real one does.
            using var windowManager = forceNative ? null : FakeX11WindowManager.Start(frame: framed)
                ?? throw new InvalidOperationException("could not take the window-manager role on the Xvfb display");
            AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont().SetupWithoutStarting();
            var services = new LinuxDesktopServices();
            Directory.CreateDirectory(services.Paths.ConfigDirectory);
            File.WriteAllText(Path.Combine(services.Paths.ConfigDirectory, "settings.json"),
                """{"selectedModeId":"00000000-0000-0000-0000-000000000001","onboarding.skipped":true,"onboarding.completed":true}""");

            var window = new MainWindow(services);
            var failures = new List<string>();
            var exit = 2;
            using var done = new CancellationTokenSource(TimeSpan.FromSeconds(55));
            Dispatcher.UIThread.Post(async () =>
            {
                try
                {
                    if (forceNative) ExpectNative("before the first show", window, failures);
                    window.Show();
                    await StartUpFinished(window);
                    await Settle();
                    if (forceNative) ExpectNative("after the window opened", window, failures);
                    else if (framed) await RunFramed(window, failures);
                    else await RunAppChrome(window, failures);
                    exit = failures.Count == 0 ? 0 : 1;
                }
                catch (Exception exception) { Console.Error.WriteLine(exception); exit = 2; }
                finally { done.Cancel(); }
            });
            Dispatcher.UIThread.MainLoop(done.Token);
            foreach (var failure in failures) Console.Error.WriteLine($"FAIL {failure}");
            return exit;
        }
        catch (Exception exception) { Console.Error.WriteLine(exception); return 2; }
    }

    private static async Task RunAppChrome(MainWindow window, List<string> failures)
    {
        void Check(bool condition, string message) { if (!condition) failures.Add(message); }

        Check(window.ChromeMode == LinuxWindowChromeMode.App, $"chrome is {window.ChromeMode} with no window manager");
        Check(window.WindowDecorations == WindowDecorations.None, $"decorations are {window.WindowDecorations}");
        Check(window.CanResize, "the window cannot be resized");
        Check(double.IsPositiveInfinity(window.MaxWidth) && double.IsPositiveInfinity(window.MaxHeight),
            $"the window still has a maximum size {window.MaxWidth}x{window.MaxHeight}");

        var minimize = Named<Button>(window, "WindowMinimizeButton");
        var maximize = Named<Button>(window, "WindowMaximizeButton");
        var close = Named<Button>(window, "WindowCloseButton");
        var titleBar = Named<Border>(window, "TitleBar");
        var grips = Named<Grid>(window, "WindowResizeGrips");
        var edge = Named<Border>(window, "WindowEdge");

        foreach (var (button, name) in new[] { (minimize, "Minimize"), (maximize, "Maximize"), (close, "Close") })
        {
            Check(button.IsEffectivelyVisible, $"{button.Name} is not visible");
            Check(AutomationProperties.GetName(button) == name,
                $"{button.Name} is named '{AutomationProperties.GetName(button)}', expected '{name}'");
            Check(button.IsTabStop && button.Focusable, $"{button.Name} is not a tab stop");
            Check(ToolTip.GetTip(button) as string == name, $"{button.Name} tooltip is '{ToolTip.GetTip(button)}'");
        }
        // Tab walks minimise -> maximise -> close, through the window's own keyboard navigation.
        minimize.Focus(NavigationMethod.Tab);
        await Settle();
        Check(minimize.IsFocused, "minimise does not take keyboard focus");
        PressTab(minimize);
        await Settle();
        Check(maximize.IsFocused, "Tab from minimise does not reach maximise");
        Check(maximize.Classes.Contains(":focus-visible"), "keyboard focus on maximise is not :focus-visible");
        PressTab(maximize);
        await Settle();
        Check(close.IsFocused, "Tab from maximise does not reach close");

        var gripBorders = grips.Children.OfType<Border>().ToList();
        Check(gripBorders.Count == 8, $"{gripBorders.Count} resize grips, expected 8");
        Check(grips.IsEffectivelyVisible, "the resize grips are hidden on a normal window");
        foreach (var grip in gripBorders)
        {
            Check(!grip.Focusable, $"grip {grip.Tag} is focusable");
            Check(AutomationProperties.GetAccessibilityView(grip) == AccessibilityView.Raw,
                $"grip {grip.Tag} is in the accessibility tree");
            Check(grip.Background is not null, $"grip {grip.Tag} cannot be hit");
            Check(grip.Cursor is not null, $"grip {grip.Tag} has no resize cursor");
        }
        Check(edge.IsVisible, "the 1px edge is hidden on a normal window");

        // Maximise and restore through the button.
        Click(maximize);
        await Eventually(() => window.WindowState == WindowState.Maximized);
        Check(window.WindowState == WindowState.Maximized, $"the maximise button left the window {window.WindowState}");
        Check(window.Bounds.Width > 1900, $"the maximised window is {window.Bounds.Width} wide on a 1920 screen");
        Check(AutomationProperties.GetName(maximize) == "Restore",
            $"a maximised window's button is named '{AutomationProperties.GetName(maximize)}', expected 'Restore'");
        Check(ToolTip.GetTip(maximize) as string == "Restore", $"maximised tooltip is '{ToolTip.GetTip(maximize)}'");
        Check(Named<Avalonia.Controls.Shapes.Path>(window, "WindowRestoreGlyph").IsVisible
              && !Named<Avalonia.Controls.Shapes.Path>(window, "WindowMaximizeGlyph").IsVisible,
            "a maximised window does not show the restore glyph");
        Check(!grips.IsVisible, "the resize grips stay on a maximised window");
        Check(!edge.IsVisible, "the 1px edge stays on a maximised window");
        Click(maximize);
        await Eventually(() => window.WindowState == WindowState.Normal);
        Check(window.WindowState == WindowState.Normal, $"the restore button left the window {window.WindowState}");
        Check(AutomationProperties.GetName(maximize) == "Maximize",
            $"a restored window's button is named '{AutomationProperties.GetName(maximize)}'");
        Check(grips.IsVisible && edge.IsVisible, "the grips or the edge did not come back after restore");

        // A single press on the title row starts a move, not a maximise; a double-click toggles.
        PressTitle(window, titleBar, 1);
        await Settle();
        await Task.Delay(300);
        Check(window.WindowState == WindowState.Normal, $"a single press on the title row left the window {window.WindowState}");
        PressTitle(window, titleBar, 1);
        var second = PressTitle(window, titleBar, 2);
        await Eventually(() => window.WindowState == WindowState.Maximized);
        Check(window.WindowState == WindowState.Maximized, $"a double-click on the title row left the window {window.WindowState}");
        Check(second.Handled, "the double-click's second press was not handled (a move drag could start)");
        PressTitle(window, titleBar, 1);
        PressTitle(window, titleBar, 2);
        await Eventually(() => window.WindowState == WindowState.Normal);
        Check(window.WindowState == WindowState.Normal, $"a second double-click left the window {window.WindowState}");

        // The old fixed size is gone: the window grows, and the 232px sidebar does not.
        window.Width = 1500;
        window.Height = 950;
        await Eventually(() => Math.Abs(window.Bounds.Width - 1500) < 1 && Math.Abs(window.Bounds.Height - 950) < 1);
        await Settle();
        Check(Math.Abs(window.Bounds.Width - 1500) < 1 && Math.Abs(window.Bounds.Height - 950) < 1,
            $"the window did not grow: {window.Bounds.Width}x{window.Bounds.Height}");
        var sidebarWidth = ((Grid)titleBar.Parent!).ColumnDefinitions[0].ActualWidth;
        Check(Math.Abs(sidebarWidth - 232) < 0.5, $"the sidebar is {sidebarWidth} wide at 1500");
        Check(close.TranslatePoint(new Point(close.Bounds.Width, 0), window) is { } closeCorner
              && closeCorner.X > 1450, "the caption buttons did not follow the right edge");
        window.Width = 1000;
        window.Height = 680;
        await Eventually(() => Math.Abs(window.Bounds.Width - 1000) < 1);

        // Minimise.
        Click(minimize);
        await Eventually(() => window.WindowState == WindowState.Minimized);
        Check(window.WindowState == WindowState.Minimized, $"the minimise button left the window {window.WindowState}");
        window.WindowState = WindowState.Normal;
        await Eventually(() => window.WindowState == WindowState.Normal);
        Check(window.WindowState == WindowState.Normal, $"the window did not come back from minimised ({window.WindowState})");

        // The fallback: a window manager that drew a 30px title bar anyway.
        var xid = window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        Check(xid != IntPtr.Zero, "the window has no X11 handle");
        // Before that: a window nobody reparented is its own top-level window, so the measured frame
        // is empty and a probe keeps the app chrome (no window manager, or one that drew no frame).
        var measured = X11WindowFrameExtents.TryMeasureFrame(xid);
        Check(measured is [0, 0, 0, 0], $"an unframed window measured {Show(measured)}, expected 0,0,0,0");
        Check(X11WindowFrameExtents.TryMeasureFrame((IntPtr)0x7ffff001) is null, "a window that does not exist measured as a frame");
        window.ProbeWindowChrome();
        Check(window.ChromeMode == LinuxWindowChromeMode.App, $"chrome became {window.ChromeMode} on an unframed window");
        Check(SetFrameExtents(xid, [4, 4, 30, 4]), "could not write _NET_FRAME_EXTENTS");
        Check(X11WindowFrameExtents.TryRead(xid) is [4, 4, 30, 4], "the reader did not read back 4,4,30,4");
        // The atom exists now, so this reaches XGetWindowProperty and its BadWindow, which must not exit.
        Check(X11WindowFrameExtents.TryRead((IntPtr)0x7ffff001) is null, "a window that does not exist read as a frame");
        window.ProbeWindowChrome();
        await Settle();
        Check(window.ChromeMode == LinuxWindowChromeMode.Native, $"chrome stayed {window.ChromeMode} under a 30px frame");
        Check(window.WindowDecorations == WindowDecorations.Full, $"decorations are {window.WindowDecorations} under the fallback");
        Check(!minimize.IsEffectivelyVisible && !maximize.IsEffectivelyVisible && !close.IsEffectivelyVisible,
            "the app's caption buttons are still visible under the window manager's frame");
        Check(!grips.IsEffectivelyVisible, "the resize grips are still visible under the window manager's frame");
        Check(titleBar.IsEffectivelyVisible, "the title row's header space is gone");
        PressTitle(window, titleBar, 1);
        PressTitle(window, titleBar, 2);
        await Settle();
        await Task.Delay(300);
        Check(window.WindowState == WindowState.Normal, "a double-click on the header maximised a natively framed window");
        // Decided for good: the frame going away again does not flip the chrome back.
        SetFrameExtents(xid, [0, 0, 0, 0]);
        window.ProbeWindowChrome();
        Check(window.ChromeMode == LinuxWindowChromeMode.Native, "the native decision was not final");
        Console.WriteLine("app chrome, maximise/restore, double-click, minimise, grips, resize and the native fallback checked");
    }

    /// <summary>twm-like: framed under a title strip, no _NET_FRAME_EXTENTS. Nothing here calls
    /// ProbeWindowChrome; the window's own probes after Opened must find the frame.</summary>
    private static async Task RunFramed(MainWindow window, List<string> failures)
    {
        void Check(bool condition, string message) { if (!condition) failures.Add(message); }
        var xid = window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        Check(xid != IntPtr.Zero, "the window has no X11 handle");
        var clock = Stopwatch.StartNew();
        while (window.ChromeMode != LinuxWindowChromeMode.Native && clock.Elapsed < TimeSpan.FromSeconds(8)) await Settle();
        Check(X11WindowFrameExtents.TryRead(xid) is null, "the framing window manager wrote _NET_FRAME_EXTENTS");
        var measured = X11WindowFrameExtents.TryMeasureFrame(xid);
        Check(measured is [FakeX11WindowManager.FrameEdge, FakeX11WindowManager.FrameEdge, FakeX11WindowManager.FrameTop, FakeX11WindowManager.FrameEdge],
            $"the frame measured {Show(measured)}, expected {FakeX11WindowManager.FrameEdge},{FakeX11WindowManager.FrameEdge},{FakeX11WindowManager.FrameTop},{FakeX11WindowManager.FrameEdge}");
        ExpectNative("framed with a title bar and no frame extents", window, failures);
        Check(!Named<Button>(window, "WindowMinimizeButton").IsEffectivelyVisible
            && !Named<Button>(window, "WindowMaximizeButton").IsEffectivelyVisible
            && !Named<Button>(window, "WindowCloseButton").IsEffectivelyVisible,
            "the app's caption buttons are visible under the window manager's frame");
    }

    private static string Show(IReadOnlyList<long>? values) => values is null ? "null" : string.Join(',', values);

    private static void ExpectNative(string step, MainWindow window, List<string> failures)
    {
        void Check(bool condition, string message) { if (!condition) failures.Add($"{step}: {message}"); }
        Check(window.ChromeMode == LinuxWindowChromeMode.Native, $"chrome is {window.ChromeMode}");
        Check(window.WindowDecorations == WindowDecorations.Full, $"decorations are {window.WindowDecorations}");
        Check(!Named<StackPanel>(window, "WindowCaptionButtons").IsVisible, "the caption buttons are visible");
        Check(!Named<Grid>(window, "WindowResizeGrips").IsVisible, "the resize grips are visible");
        Check(!Named<Border>(window, "WindowEdge").IsVisible, "the 1px edge is drawn inside a native frame");
        Check(Named<Border>(window, "TitleBar").IsVisible, "the title row's header space is gone");
        Console.WriteLine($"{step}: native chrome, no app caption buttons or grips");
    }

    private static T Named<T>(Window window, string name) where T : Control =>
        window.FindControl<T>(name)
        ?? window.GetVisualDescendants().OfType<T>().FirstOrDefault(control => control.Name == name)
        ?? throw new InvalidOperationException($"the window has no {typeof(T).Name} {name}");

    private static void PressTab(Control focused) =>
        focused.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Tab, Source = focused });

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static readonly Avalonia.Input.Pointer Mouse = new(Avalonia.Input.Pointer.GetNextFreeId(), PointerType.Mouse, true);

    private static PointerPressedEventArgs PressTitle(Window window, Border titleBar, int clickCount)
    {
        var point = titleBar.TranslatePoint(new Point(titleBar.Bounds.Width / 2, titleBar.Bounds.Height / 2), window)
            ?? new Point(500, 20);
        var args = new PointerPressedEventArgs(titleBar, Mouse, window, point, (ulong)Environment.TickCount64,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
            KeyModifiers.None, clickCount);
        titleBar.RaiseEvent(args);
        return args;
    }

    /// <summary>Polls (at most 3 s) until the condition holds; the caller checks it afterwards.</summary>
    private static async Task Eventually(Func<bool> condition)
    {
        var clock = Stopwatch.StartNew();
        while (!condition() && clock.Elapsed < TimeSpan.FromSeconds(3)) await Settle();
        await Settle();
    }

    private static async Task Settle()
    {
        for (var pass = 0; pass < 3; pass++)
        {
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            await Task.Delay(30);
        }
    }

    private static async Task StartUpFinished(MainWindow window)
    {
        var gate = typeof(MainWindow).GetField("_startup", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
        bool Field(string name) => (bool)gate.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(gate)!;
        var clock = Stopwatch.StartNew();
        while (!(Field("_attempted") && !Field("_running")))
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(20)) throw new TimeoutException("the window's start-up never finished");
            await Task.Delay(50);
        }
    }

    /// <summary>Writes _NET_FRAME_EXTENTS on the window, as a window manager does after reparenting it.</summary>
    private static bool SetFrameExtents(IntPtr window, long[] extents)
    {
        var display = XOpenDisplay(IntPtr.Zero);
        if (display == IntPtr.Zero) return false;
        var data = Marshal.AllocHGlobal(extents.Length * IntPtr.Size);
        try
        {
            for (var index = 0; index < extents.Length; index++)
                Marshal.WriteIntPtr(data, index * IntPtr.Size, (IntPtr)extents[index]);
            var property = XInternAtom(display, "_NET_FRAME_EXTENTS", false);
            const int cardinal = 6, replace = 0;
            _ = XChangeProperty(display, window, property, (IntPtr)cardinal, 32, replace, data, extents.Length);
            _ = XSync(display, false);
            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(data);
            _ = XCloseDisplay(display);
        }
    }

    [DllImport("libX11.so.6")] private static extern IntPtr XOpenDisplay(IntPtr name);
    [DllImport("libX11.so.6")] private static extern int XCloseDisplay(IntPtr display);
    [DllImport("libX11.so.6")] private static extern int XSync(IntPtr display, [MarshalAs(UnmanagedType.Bool)] bool discard);
    [DllImport("libX11.so.6", CharSet = CharSet.Ansi)]
    private static extern IntPtr XInternAtom(IntPtr display, string name, [MarshalAs(UnmanagedType.Bool)] bool onlyIfExists);
    [DllImport("libX11.so.6")]
    private static extern int XChangeProperty(IntPtr display, IntPtr window, IntPtr property, IntPtr type, int format,
        int mode, IntPtr data, int elementCount);
}
