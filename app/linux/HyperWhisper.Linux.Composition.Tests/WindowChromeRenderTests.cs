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
// - a settled resize repaints the whole window twice, so GNOME on X11 cannot keep the old picture:
//   maximise and restore each schedule it, and it overwrites a colour drawn straight onto the X
//   window over the app's own picture, corner to corner, which an idle window otherwise keeps;
// - fallback: once _NET_FRAME_EXTENTS shows a title bar (written here the way a window manager that
//   ignores the no-frame hint would), the window takes native decorations and hides its own caption
//   buttons and grips; the reader survives a window id that does not exist;
// - the inactive look: a second X window taking the input focus (XSetInputFocus, as a window manager
//   does on a click elsewhere) deactivates the window and dims its title row; focus coming back
//   restores it, with the caption buttons' names and the focus ring untouched;
// - native chrome collapses the title row to 0 px (no empty strip under the window manager's bar)
//   and shows no inactive look of its own;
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
                """{"selectedModeId":"00000000-0000-0000-0000-000000000001","onboarding.skipped":true,"onboarding.completed":true,"minimizeToTray":true}""");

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
                    else await RunAppChrome(window, windowManager!, failures);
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

    private static async Task RunAppChrome(MainWindow window, FakeX11WindowManager manager, List<string> failures)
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

        Check(titleBar.IsVisible && Math.Abs(titleBar.Bounds.Height - MainWindow.TitleRowHeight) < 0.5,
            $"the app title row is {titleBar.Bounds.Height} px high, expected {MainWindow.TitleRowHeight}");
        await CheckActiveLook(window, failures);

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
        var repaints = window.SettledRepaints;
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
        await Eventually(() => window.SettledRepaints >= repaints + 2);
        Check(window.SettledRepaints == repaints + 2,
            $"{window.SettledRepaints - repaints} settled repaints after maximise, expected 2");
        await CheckWholeWindowRepaint(window, failures);
        repaints = window.SettledRepaints;
        Click(maximize);
        await Eventually(() => window.WindowState == WindowState.Normal);
        Check(window.WindowState == WindowState.Normal, $"the restore button left the window {window.WindowState}");
        Check(AutomationProperties.GetName(maximize) == "Maximize",
            $"a restored window's button is named '{AutomationProperties.GetName(maximize)}'");
        Check(grips.IsVisible && edge.IsVisible, "the grips or the edge did not come back after restore");
        await Eventually(() => window.SettledRepaints >= repaints + 2);
        Check(window.SettledRepaints == repaints + 2,
            $"{window.SettledRepaints - repaints} settled repaints after restore, expected 2");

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

        // KWin owns the pointer through the release. A final position change can be all we get.
        var work = window.Screens.ScreenFromWindow(window)!.WorkingArea;
        var left = work.X + 120;
        window.Position = new PixelPoint(left, work.Y - 40);
        await Eventually(() => window.Position == new PixelPoint(left, work.Y));
        Check(window.Position == new PixelPoint(left, work.Y), $"the title row stayed off screen at {window.Position}");

        // Minimise without a tray, even on a host that happens to have one.
        var tray = typeof(MainWindow).GetField("_trayAvailable", BindingFlags.Instance | BindingFlags.NonPublic)!;
        tray.SetValue(window, false);
        Click(minimize);
        await Eventually(() => window.WindowState == WindowState.Minimized);
        Check(window.WindowState == WindowState.Minimized, $"the minimise button left the window {window.WindowState}");
        window.WindowState = WindowState.Normal;
        await Eventually(() => window.WindowState == WindowState.Normal);
        Check(window.WindowState == WindowState.Normal, $"the window did not come back from minimised ({window.WindowState})");

        // With the tray available, minimise hides immediately, without an iconic state for
        // the window manager to report after Show (#3252).
        tray.SetValue(window, true);
        Click(minimize);
        Check(!window.IsVisible && window.WindowState == WindowState.Normal, "minimise to tray requested a native minimise");
        window.ShowFromTray();
        await Settle();
        Check(window.IsVisible && window.WindowState == WindowState.Normal, "the first tray Show did not restore the window");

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
        ExpectCollapsedTitleRow("under the fallback", window, failures);
        using (var thief = FocusThief.Create())
        {
            thief?.Focus(thief.Window);
            await Eventually(() => !window.IsActive);
            Check(!window.ShowsInactiveLook, "a natively framed window drew the app's inactive look");
        }
        PressTitle(window, titleBar, 1);
        PressTitle(window, titleBar, 2);
        await Settle();
        await Task.Delay(300);
        Check(window.WindowState == WindowState.Normal, "a double-click on the header maximised a natively framed window");
        // Decided for good: the frame going away again does not flip the chrome back.
        SetFrameExtents(xid, [0, 0, 0, 0]);
        window.ProbeWindowChrome();
        Check(window.ChromeMode == LinuxWindowChromeMode.Native, "the native decision was not final");

        // Request a native minimise without pumping X events. Show runs while Avalonia
        // still sees Normal, before the fake WM's Minimized notification (#3252).
        // Avalonia can coalesce the two notifications. The fake WM removes HIDDEN
        // only on a map request, so check the restore on both sides.
        bool Restored() => window.IsVisible && window.WindowState == WindowState.Normal
            && !X11WindowFrameExtents.IsHidden(xid);
        void SetNativeMinimized(bool minimized)
        {
            var display = XOpenDisplay(IntPtr.Zero);
            if (display == IntPtr.Zero) throw new InvalidOperationException("could not open the probe display");
            try
            {
                if (minimized) _ = XIconifyWindow(display, xid, 0);
                else _ = XMapWindow(display, xid);
            }
            finally { _ = XCloseDisplay(display); }
        }
        // The request is already on the X server, but the WM has not written HIDDEN yet.
        manager.Minimized.Reset();
        manager.AllowMinimize.Reset();
        try
        {
            SetNativeMinimized(true);
            Check(!X11WindowFrameExtents.IsHidden(xid), "the WM hid the window before the early Show");
            window.ShowFromTray();
        }
        finally { manager.AllowMinimize.Set(); }
        Check(manager.Minimized.Wait(TimeSpan.FromSeconds(2)), "the WM did not commit the pending minimise after the early Show");
        await Eventually(Restored);
        Check(Restored(), "Show before HIDDEN lost to the pending native minimise");

        SetNativeMinimized(true);
        // Wait for the WM to commit the minimise, leaving Avalonia's notification queued.
        Check(SpinWait.SpinUntil(() => X11WindowFrameExtents.IsHidden(xid), TimeSpan.FromSeconds(2)),
            "the WM did not mark the window hidden");
        Check(window.WindowState == WindowState.Normal, "native minimise arrived before tray Show");
        window.ShowFromTray();
        typeof(WindowBase).GetMethod("HandleActivated", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(window, null);
        await Eventually(Restored);
        Check(Restored(), "a late native minimise defeated tray Show");

        // The WM restores before Avalonia delivers a state change. Model a delayed
        // Minimized callback on a second observer while the real window coalesces both events.
        using var delayed = new X11TrayRestore(xid);
        var sawMinimized = false;
        window.PropertyChanged += (_, e) =>
        {
            if (e.Property == Window.WindowStateProperty && window.WindowState == WindowState.Minimized)
                sawMinimized = true;
        };
        SetNativeMinimized(true);
        Check(SpinWait.SpinUntil(() => X11WindowFrameExtents.IsHidden(xid), TimeSpan.FromSeconds(2)),
            "the WM did not hide the window before the coalesced restore");
        delayed.Show(window.WindowState);
        window.ShowFromTray();
        SetNativeMinimized(false);
        Check(SpinWait.SpinUntil(() => !X11WindowFrameExtents.IsHidden(xid), TimeSpan.FromSeconds(2)),
            "the WM did not complete the coalesced restore");
        delayed.Show(window.WindowState);
        window.ShowFromTray();
        Check(delayed.TakeRestore() == WindowState.Normal, "a second Show erased the restore before the late Minimized callback");
        Check(delayed.TakeRestore() is null, "a second Show left an extra restore pending");
        await Settle();
        Check(!sawMinimized && window.IsVisible && window.WindowState == WindowState.Normal,
            "expected a WM restore without an Avalonia state change");
        SetNativeMinimized(true);
        await Eventually(() => !window.IsVisible);
        Check(!window.IsVisible, "a completed Show swallowed a later native minimise");

        window.ShowFromTray();
        await Eventually(() => !X11WindowFrameExtents.IsHidden(xid));
        // A second Show on a normal window gets no state change. A new minimise is intentional.
        window.ShowFromTray();
        SetNativeMinimized(true);
        await Eventually(() => !window.IsVisible);
        Check(!window.IsVisible, "a subsequent native minimise did not hide to tray");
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
        ExpectCollapsedTitleRow(step, window, failures);
        Console.WriteLine($"{step}: native chrome, no app caption buttons or grips");
    }

    /// <summary>Under the window manager's frame the app's title row must leave no strip: hidden,
    /// its grid row 0 px, and the page content starting at the top of the client area.</summary>
    private static void ExpectCollapsedTitleRow(string step, MainWindow window, List<string> failures)
    {
        void Check(bool condition, string message) { if (!condition) failures.Add($"{step}: {message}"); }
        var titleBar = Named<Border>(window, "TitleBar");
        var shell = Named<Grid>(window, "ShellGrid");
        Check(!titleBar.IsVisible, "the empty title row is still shown under the window manager's title bar");
        Check(shell.RowDefinitions[0].Height.Value == 0, $"the title row is still {shell.RowDefinitions[0].Height} high");
        if (!window.IsVisible) return; // before the first show there is no layout to measure yet
        window.UpdateLayout();
        Check(shell.RowDefinitions[0].ActualHeight == 0, $"the title row still takes {shell.RowDefinitions[0].ActualHeight} px");
        var content = shell.Children.OfType<Grid>().First(child => Grid.GetColumn(child) == 1 && Grid.GetRow(child) == 1);
        var top = content.TranslatePoint(new Point(0, 0), window)?.Y;
        Check(top is { } y && Math.Abs(y) < 0.5, $"the page content starts {top} px below the top, expected 0");
    }

    /// <summary>Real X focus changes, so Avalonia's X11 backend raises Deactivated and Activated
    /// itself: a second top-level window takes the input focus, then the main window gets it back.</summary>
    /// <summary>Draws magenta straight onto the X window, behind Avalonia's back, then asks for the
    /// repaint a settled resize makes. An idle window leaves the magenta alone, so its disappearance
    /// from every corner shows that the repaint really reached the X server and covered the window.</summary>
    private static async Task CheckWholeWindowRepaint(MainWindow window, List<string> failures)
    {
        var xid = window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        var display = XOpenDisplay(IntPtr.Zero);
        if (display == IntPtr.Zero || xid == IntPtr.Zero) { failures.Add("no X display or window for the repaint check"); return; }
        try
        {
            const long magenta = 0xFFFF00FF;
            int width = (int)window.Bounds.Width, height = (int)window.Bounds.Height;
            (int X, int Y)[] points = [(3, 3), (width - 4, 3), (3, height - 4), (width - 4, height - 4), (width / 2, height / 2)];
            int Magenta()
            {
                var count = 0;
                foreach (var (x, y) in points)
                {
                    const int zPixmap = 2;
                    var image = XGetImage(display, xid, x, y, 1, 1, nuint.MaxValue, zPixmap);
                    if (image == IntPtr.Zero) continue;
                    if (((long)XGetPixel(image, 0, 0) & 0xFFFFFF) == (magenta & 0xFFFFFF)) count++;
                    _ = XDestroyImage(image);
                }
                return count;
            }
            var gc = XCreateGC(display, xid, UIntPtr.Zero, IntPtr.Zero);
            _ = XSetForeground(display, gc, (nuint)magenta);
            _ = XFillRectangle(display, xid, gc, 0, 0, (uint)width, (uint)height);
            _ = XFreeGC(display, gc);
            _ = XSync(display, false);
            await Task.Delay(200);
            if (Magenta() != points.Length)
            {
                failures.Add($"the idle window repainted on its own ({Magenta()} of {points.Length} points kept), so the repaint check proves nothing");
                return;
            }
            window.RepaintWholeWindow();
            await Eventually(() => Magenta() == 0);
            if (Magenta() is var left and > 0) failures.Add($"the settled repaint left {left} of {points.Length} points of the window unpainted");
        }
        finally { _ = XCloseDisplay(display); }
    }

    private static async Task CheckActiveLook(MainWindow window, List<string> failures)
    {
        void Check(bool condition, string message) { if (!condition) failures.Add($"inactive look: {message}"); }
        var xid = window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        using var thief = FocusThief.Create();
        if (thief is null || xid == IntPtr.Zero) { Check(false, "could not open a second X window to take the focus"); return; }
        var minimize = Named<Button>(window, "WindowMinimizeButton");
        var glyph = minimize.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().First();
        var appTitle = Named<TextBlock>(window, "SidebarAppTitle");

        thief.Focus(xid);
        await Eventually(() => window.IsActive);
        Check(window.IsActive, "the window did not activate when it took the X input focus");
        Check(!window.ShowsInactiveLook, "the active window shows the inactive look");
        Check(glyph.Opacity == 1 && appTitle.Opacity == 1, $"active: glyph opacity {glyph.Opacity}, app name {appTitle.Opacity}");

        thief.Focus(thief.Window);
        await Eventually(() => !window.IsActive);
        Check(!window.IsActive, "the window stayed active after another window took the focus");
        Check(window.ShowsInactiveLook, "Deactivated did not switch the title row to its inactive look");
        Check(glyph.Opacity < 0.6, $"inactive: the caption glyph stayed at opacity {glyph.Opacity}");
        Check(appTitle.Opacity < 0.7, $"inactive: the app name stayed at opacity {appTitle.Opacity}");
        Check(AutomationProperties.GetName(minimize) == "Minimize" && minimize.IsEffectivelyVisible && minimize.Opacity == 1,
            "the inactive look changed the minimise button's name, visibility or opacity");

        thief.Focus(xid);
        await Eventually(() => window.IsActive);
        Check(window.IsActive, "the window did not activate again when the focus came back");
        Check(!window.ShowsInactiveLook, "Activated did not restore the active title row");
        Check(glyph.Opacity == 1 && appTitle.Opacity == 1, $"reactivated: glyph opacity {glyph.Opacity}, app name {appTitle.Opacity}");
        Console.WriteLine("inactive look follows X focus out and back in");
    }

    /// <summary>A plain second top-level window on its own Display, used to move the X input focus.</summary>
    private sealed class FocusThief : IDisposable
    {
        private readonly IntPtr _display;
        public IntPtr Window { get; }

        private FocusThief(IntPtr display, IntPtr window) { _display = display; Window = window; }

        public static FocusThief? Create()
        {
            var display = XOpenDisplay(IntPtr.Zero);
            if (display == IntPtr.Zero) return null;
            var root = XDefaultRootWindow(display);
            var window = XCreateSimpleWindow(display, root, 0, 0, 120, 80, 0, IntPtr.Zero, IntPtr.Zero);
            _ = XMapWindow(display, window);
            _ = XSync(display, false);
            // The window manager maps it on its MapRequest; XSetInputFocus on an unviewable window
            // is a BadMatch, so wait for IsViewable (map_state 2 at offset 92 of XWindowAttributes).
            var attributes = Marshal.AllocHGlobal(256);
            try
            {
                var clock = Stopwatch.StartNew();
                while (clock.Elapsed < TimeSpan.FromSeconds(3))
                {
                    if (XGetWindowAttributes(display, window, attributes) != 0 && Marshal.ReadInt32(attributes, 92) == 2)
                        return new FocusThief(display, window);
                    Thread.Sleep(20);
                }
            }
            finally { Marshal.FreeHGlobal(attributes); }
            _ = XCloseDisplay(display);
            return null;
        }

        public void Focus(IntPtr window)
        {
            const int revertToParent = 2;
            _ = XSetInputFocus(_display, window, revertToParent, IntPtr.Zero);
            _ = XSync(_display, false);
        }

        public void Dispose()
        {
            _ = XDestroyWindow(_display, Window);
            _ = XCloseDisplay(_display);
        }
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
    [DllImport("libX11.so.6")] private static extern IntPtr XDefaultRootWindow(IntPtr display);
    [DllImport("libX11.so.6")]
    private static extern IntPtr XCreateSimpleWindow(IntPtr display, IntPtr parent, int x, int y, uint width, uint height,
        uint borderWidth, IntPtr border, IntPtr background);
    [DllImport("libX11.so.6")] private static extern IntPtr XCreateGC(IntPtr display, IntPtr drawable, UIntPtr valueMask, IntPtr values);
    [DllImport("libX11.so.6")] private static extern int XFreeGC(IntPtr display, IntPtr gc);
    [DllImport("libX11.so.6")] private static extern int XSetForeground(IntPtr display, IntPtr gc, nuint foreground);
    [DllImport("libX11.so.6")] private static extern int XFillRectangle(IntPtr display, IntPtr drawable, IntPtr gc, int x, int y, uint width, uint height);
    [DllImport("libX11.so.6")] private static extern IntPtr XGetImage(IntPtr display, IntPtr drawable, int x, int y, uint width, uint height, nuint planeMask, int format);
    [DllImport("libX11.so.6")] private static extern nuint XGetPixel(IntPtr image, int x, int y);
    [DllImport("libX11.so.6")] private static extern int XDestroyImage(IntPtr image);
    [DllImport("libX11.so.6")] private static extern int XMapWindow(IntPtr display, IntPtr window);
    [DllImport("libX11.so.6")] private static extern int XIconifyWindow(IntPtr display, IntPtr window, int screen);
    [DllImport("libX11.so.6")] private static extern int XDestroyWindow(IntPtr display, IntPtr window);
    [DllImport("libX11.so.6")] private static extern int XGetWindowAttributes(IntPtr display, IntPtr window, IntPtr attributes);
    [DllImport("libX11.so.6")] private static extern int XSetInputFocus(IntPtr display, IntPtr window, int revertTo, IntPtr time);
    [DllImport("libX11.so.6")] private static extern int XSync(IntPtr display, [MarshalAs(UnmanagedType.Bool)] bool discard);
    [DllImport("libX11.so.6", CharSet = CharSet.Ansi)]
    private static extern IntPtr XInternAtom(IntPtr display, string name, [MarshalAs(UnmanagedType.Bool)] bool onlyIfExists);
    [DllImport("libX11.so.6")]
    private static extern int XChangeProperty(IntPtr display, IntPtr window, IntPtr property, IntPtr type, int format,
        int mode, IntPtr data, int elementCount);
}
