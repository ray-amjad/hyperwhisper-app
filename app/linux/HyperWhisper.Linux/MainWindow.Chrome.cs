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
/// (<see cref="ChromeProbeDelays"/>), and when a window manager sets none (twm), the frame it
/// reparented the window into is measured instead; when <see cref="LinuxWindowChromePolicy"/>
/// sees a title bar in either, the window switches to native decorations, the grips hide and the
/// row collapses with its caption buttons, so there is only ever one title bar and no empty strip.
/// HYPERWHISPER_LINUX_WINDOW_CHROME=app|native forces either mode. While another window has the
/// focus, the row shows an inactive look (the "inactive" class).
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
    private LinuxWindowChromeMode? _chromeLoggedMode;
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
        PositionChanged += OnWindowPositionChanged;
        Activated += OnWindowActivatedForChrome;
        Deactivated += OnWindowDeactivatedForChrome;
        UpdateCaptionState();
        UpdateActiveLook(IsActive);
    }

    private bool _windowActive;

    /// <summary>The title row's inactive look follows the focus, as a window manager's own title bar
    /// does: dimmed while another window is active, full strength again on activation.</summary>
    private void OnWindowActivatedForChrome(object? sender, EventArgs e) => UpdateActiveLook(true);

    private void OnWindowDeactivatedForChrome(object? sender, EventArgs e) => UpdateActiveLook(false);

    /// <summary>True while the title row shows its inactive look.</summary>
    internal bool ShowsInactiveLook => Classes.Contains("inactive");

    /// <summary>App chrome only: under native chrome the window manager's title bar shows the focus,
    /// and the app's row is collapsed.</summary>
    private void UpdateActiveLook(bool active)
    {
        _windowActive = active;
        Classes.Set("inactive", !active && _chromeDecision.Mode == LinuxWindowChromeMode.App);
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
            IReadOnlyList<long>? extents = null, measured = null;
            var handle = TryGetPlatformHandle();
            if (handle is not null && handle.Handle != IntPtr.Zero
                && string.Equals(handle.HandleDescriptor, "XID", StringComparison.OrdinalIgnoreCase))
            {
                extents = X11WindowFrameExtents.TryRead(handle.Handle);
                // A non-EWMH window manager (twm) never writes the extents but may still frame the
                // window: measure the frame it was reparented into instead.
                if (extents is null) measured = X11WindowFrameExtents.TryMeasureFrame(handle.Handle);
            }
            ApplyWindowChrome(LinuxWindowChromePolicy.Decide(_chromeOverride, extents, measured));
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
        // Under the window manager's own title bar the row has nothing left to show (its only
        // content is the caption buttons), so it collapses instead of leaving an empty 44 px strip.
        if (TitleBar is not null) TitleBar.IsVisible = !native;
        if (ShellGrid is not null) ShellGrid.RowDefinitions[0].Height = new GridLength(native ? 0 : TitleRowHeight);
        UpdateCaptionState();
        UpdateActiveLook(_windowActive);
    }

    /// <summary>One stderr line per mode the window settles on: normally exactly one, two only when
    /// a window manager's frame turns up after the app chrome was already reported.</summary>
    private void LogWindowChromeDecision()
    {
        if (_chromeLoggedMode == _chromeDecision.Mode) return;
        _chromeLoggedMode = _chromeDecision.Mode;
        var mode = _chromeDecision.Mode == LinuxWindowChromeMode.Native ? "native" : "app";
        try { Console.Error.WriteLine($"HyperWhisper window chrome: {mode} ({_chromeDecision.Reason})"); } catch { }
    }

    /// <summary>The app-drawn title row's height (MainWindow.axaml's first grid row).</summary>
    internal const double TitleRowHeight = 44;

    private void OnWindowPropertyChangedForChrome(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == WindowStateProperty) UpdateCaptionState();
        if (e.Property == ClientSizeProperty) ScheduleSettledRepaint();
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

    private void OnMinimizeWindow(object? sender, RoutedEventArgs e)
    {
        // Asking KWin to minimise first can leave an iconic taskbar entry after Hide.
        if (MinimizeToTray) HideFromTray();
        else WindowState = WindowState.Minimized;
    }

    private void OnMaximizeWindow(object? sender, RoutedEventArgs e) => ToggleMaximized();

    private void OnCloseWindow(object? sender, RoutedEventArgs e) => Close();

    /// <summary>How far the pointer travels with the button held before a press on the title row
    /// becomes a move. Below it the press is still a click, so a double-click can be counted.</summary>
    private const double TitleBarDragThreshold = 4;

    private PointerPressedEventArgs? _titleBarPress;
    private Point _titleBarPressPoint;

    /// <summary>
    /// A press on the title row arms a move; the move starts (BeginMoveDrag) only once the pointer
    /// travels <see cref="TitleBarDragThreshold"/> px with the button held. Starting it on the press
    /// itself hands the pointer to the window manager, which then swallows the second click, so a
    /// double-click never arrived (seen under openbox). The second press of a double-click toggles
    /// maximise and starts no move. Under native chrome the row is collapsed: the window
    /// manager's own title bar moves and maximises the window.
    /// </summary>
    private void OnTitleBarPressed(object? sender, PointerPressedEventArgs e)
    {
        _titleBarPress = null;
        if (_chromeDecision.Mode != LinuxWindowChromeMode.App) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        e.Handled = true;
        if (e.ClickCount >= 2)
        {
            ToggleMaximized();
            return;
        }
        _titleBarPress = e;
        _titleBarPressPoint = e.GetPosition(this);
    }

    private void OnTitleBarMoved(object? sender, PointerEventArgs e)
    {
        if (_titleBarPress is not { } press) return;
        if (_chromeDecision.Mode != LinuxWindowChromeMode.App || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            _titleBarPress = null;
            return;
        }
        var delta = e.GetPosition(this) - _titleBarPressPoint;
        if (Math.Abs(delta.X) < TitleBarDragThreshold && Math.Abs(delta.Y) < TitleBarDragThreshold) return;
        _titleBarPress = null;
        BeginMoveDrag(press);
    }

    private void OnTitleBarReleased(object? sender, PointerReleasedEventArgs e) => _titleBarPress = null;

    private IDisposable? _pendingTitleBarCheck;

    private void OnWindowPositionChanged(object? sender, PixelPointEventArgs e)
    {
        // BeginMoveDrag hands the release to the window manager. Wait for the moves to
        // settle, then use the destination screen (which may have a negative origin).
        _pendingTitleBarCheck?.Dispose();
        if (ChromeMode != LinuxWindowChromeMode.App || WindowState != WindowState.Normal) return;
        _pendingTitleBarCheck = DispatcherTimer.RunOnce(() =>
        {
            if (_shuttingDown || !IsVisible || ChromeMode != LinuxWindowChromeMode.App || WindowState != WindowState.Normal) return;
            if (Screens.ScreenFromWindow(this)?.WorkingArea is { Height: > 0 } work && Position.Y < work.Y)
                Position = new PixelPoint(Position.X, work.Y);
        }, TimeSpan.FromMilliseconds(150));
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
