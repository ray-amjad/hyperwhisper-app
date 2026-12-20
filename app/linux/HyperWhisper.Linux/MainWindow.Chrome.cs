using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using HyperWhisper.Linux.Platform.Desktop;

namespace HyperWhisper.Linux;

/// <summary>
/// #3236. The main window's title bar on Linux.
///
/// By default the window asks the window manager for no frame (WindowDecorations="None", #3186)
/// and the app's own title row is the only title bar, on every window manager and under
/// XWayland: it moves the window (press and drag), maximises and restores it (double-click, or
/// the middle caption button), minimises and closes it, and eight invisible grips at the edges
/// and corners resize it.
///
/// Fallback: a window manager that ignores the no-frame hint draws its own title bar above the
/// row. After the window opens, the window's _NET_FRAME_EXTENTS are read a few times
/// (<see cref="ChromeProbeDelays"/>); when <see cref="LinuxWindowChromePolicy"/> sees a title bar
/// in them, the window switches to native decorations and the row drops its caption buttons and
/// grips, so there is only ever one set of window controls. HYPERWHISPER_LINUX_WINDOW_CHROME
/// =app|native forces either mode.
/// </summary>
public partial class MainWindow
{
    /// <summary>How long after the first Opened the frame is read. A window manager reparents and
    /// writes the extents within a few hundred milliseconds of the map; the later reads cover a
    /// slow or busy compositor. The chrome is decided for good at the first frame seen.</summary>
    private static readonly TimeSpan[] ChromeProbeDelays =
        [TimeSpan.FromMilliseconds(150), TimeSpan.FromMilliseconds(600), TimeSpan.FromMilliseconds(1500), TimeSpan.FromSeconds(4)];

    private string? _chromeOverride;
    private LinuxWindowChromeDecision _chromeDecision;
    private bool _chromeProbesScheduled;
    private bool _chromeDecisionLogged;
    private int _chromeProbesLeft;

    /// <summary>The chrome the window is using now.</summary>
    internal LinuxWindowChromeMode ChromeMode => _chromeDecision.Mode;

    /// <summary>Called once from the constructor, after InitializeComponent.</summary>
    private void InitializeWindowChrome()
    {
        _chromeOverride = Environment.GetEnvironmentVariable(LinuxWindowChromePolicy.OverrideVariable);
        // An override applies before the first map, so a forced native frame never flashes the
        // app's buttons.
        ApplyWindowChrome(LinuxWindowChromePolicy.Decide(_chromeOverride, null));
        if (_chromeDecision.IsFinal) LogWindowChromeDecision();
        Opened += OnOpenedForWindowChrome;
        PropertyChanged += OnWindowPropertyChangedForChrome;
        UpdateCaptionState();
    }

    private void OnOpenedForWindowChrome(object? sender, EventArgs e)
    {
        if (_chromeProbesScheduled || _chromeDecision.IsFinal) return;
        _chromeProbesScheduled = true;
        _chromeProbesLeft = ChromeProbeDelays.Length;
        foreach (var delay in ChromeProbeDelays)
            DispatcherTimer.RunOnce(() =>
            {
                _chromeProbesLeft--;
                ProbeWindowChrome();
                if (_chromeProbesLeft == 0) LogWindowChromeDecision();
            }, delay);
    }

    /// <summary>Reads the window manager's frame once and applies the decision. Never throws.</summary>
    internal void ProbeWindowChrome()
    {
        if (_chromeDecision.IsFinal || _shuttingDown) return;
        try
        {
            IReadOnlyList<long>? extents = null;
            var handle = TryGetPlatformHandle();
            if (handle is not null && handle.Handle != IntPtr.Zero
                && string.Equals(handle.HandleDescriptor, "XID", StringComparison.OrdinalIgnoreCase))
                extents = X11WindowFrameExtents.TryRead(handle.Handle);
            ApplyWindowChrome(LinuxWindowChromePolicy.Decide(_chromeOverride, extents));
            if (_chromeDecision.IsFinal) LogWindowChromeDecision();
        }
        catch (Exception exception)
        {
            // The title bar must never take the window down: keep whatever chrome it has.
            try { Console.Error.WriteLine($"HyperWhisper window chrome: the frame check failed ({exception.GetType().Name})"); } catch { }
        }
    }

    private void ApplyWindowChrome(LinuxWindowChromeDecision decision)
    {
        _chromeDecision = decision;
        var native = decision.Mode == LinuxWindowChromeMode.Native;
        WindowDecorations = native ? WindowDecorations.Full : WindowDecorations.None;
        if (WindowCaptionButtons is not null) WindowCaptionButtons.IsVisible = !native;
        UpdateCaptionState();
    }

    private void LogWindowChromeDecision()
    {
        if (_chromeDecisionLogged) return;
        _chromeDecisionLogged = true;
        var mode = _chromeDecision.Mode == LinuxWindowChromeMode.Native ? "native" : "app";
        try { Console.Error.WriteLine($"HyperWhisper window chrome: {mode} ({_chromeDecision.Reason})"); } catch { }
    }

    private void OnWindowPropertyChangedForChrome(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == WindowStateProperty) UpdateCaptionState();
    }

    /// <summary>
    /// Follows WindowState: the middle button shows restore while maximised (its glyph, name and
    /// tooltip swap through the "restore" class), and the grips and the 1px edge only exist on a
    /// normal, app-drawn window. A maximised window has no edges to drag and touches the screen
    /// edges, and a native frame draws its own edge.
    /// </summary>
    private void UpdateCaptionState()
    {
        var app = _chromeDecision.Mode == LinuxWindowChromeMode.App;
        var filled = WindowState is WindowState.Maximized or WindowState.FullScreen;
        WindowMaximizeButton?.Classes.Set("restore", WindowState == WindowState.Maximized);
        if (WindowResizeGrips is not null) WindowResizeGrips.IsVisible = app && !filled;
        if (WindowEdge is not null) WindowEdge.IsVisible = app && !filled;
    }

    private void ToggleMaximized() =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnMinimizeWindow(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximizeWindow(object? sender, RoutedEventArgs e) => ToggleMaximized();

    private void OnCloseWindow(object? sender, RoutedEventArgs e) => Close();

    /// <summary>
    /// A single press starts the window manager's move (BeginMoveDrag); the second press of a
    /// double-click toggles maximise instead and starts no drag, so the window does not jump into
    /// a move loop from the maximised position. Under native chrome the row is plain header space:
    /// the window manager's own title bar moves and maximises the window.
    /// </summary>
    private void OnTitleBarPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_chromeDecision.Mode != LinuxWindowChromeMode.App) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (e.ClickCount >= 2)
        {
            e.Handled = true;
            ToggleMaximized();
            return;
        }
        BeginMoveDrag(e);
    }

    /// <summary>Each grip carries its WindowEdge in Tag (North, SouthEast, ...).</summary>
    private void OnResizeGripPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_chromeDecision.Mode != LinuxWindowChromeMode.App || WindowState != WindowState.Normal) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (sender is not Control { Tag: string tag } || !Enum.TryParse<WindowEdge>(tag, out var edge)) return;
        e.Handled = true;
        BeginResizeDrag(edge, e);
    }
}
