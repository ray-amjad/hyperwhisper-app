using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Markup.Xaml;

namespace HyperWhisper.Linux.Overlay;

internal sealed partial class LinuxRecordingOverlayWindow : Window, ILinuxRecordingOverlaySurface
{
    private readonly LinuxOverlayPlacementPersistence _placement;
    private bool _restoring;
    private PixelPoint? _requestedPosition;
    private readonly bool _overrideRedirect;
    // Hyprland only: the pointer has been on the overlay since it was shown, so it may have the keyboard focus.
    private readonly bool _pointerTakesFocus = LinuxOverlayFocusPolicy.FromEnvironment();
    private bool _pointerSeen;
    private readonly bool _movesItself;
    private (LinuxOverlayPixelPoint Window, LinuxOverlayPixelPoint Pointer)? _drag;

    /// <summary>Where the overlay is, or was just asked to go: once the window is mapped, X11 keeps the
    /// old <see cref="Window.Position"/> (0,0 on the first show) until the server answers.</summary>
    internal PixelPoint AnchorPosition => _requestedPosition ?? Position;

    public event EventHandler? StopRequested;
    public event EventHandler? ConfirmCancelRequested;
    public event EventHandler? DismissCancelRequested;
    /// <summary>Put the text that was not pasted on the clipboard again.</summary>
    public event EventHandler? CopyRequested;
    public event EventHandler? RetryRequested;
    public event EventHandler? CloseRequested;

    public LinuxRecordingOverlayWindow(LinuxRecordingOverlayViewModel viewModel,
        ILinuxOverlayPlacementStore? placementStore = null)
    {
        AvaloniaXamlLoader.Load(this);
        DataContext = viewModel;
        ShowActivated = LinuxOverlayInteractionPolicy.ShowActivated;
        Focusable = LinuxOverlayInteractionPolicy.Focusable;
        _placement = new(placementStore ?? new JsonLinuxOverlayPlacementStore());
        // COSMIC ignores _NET_WM_STATE_ABOVE but stacks override-redirect windows above everything else.
        _overrideRedirect = LinuxOverlayStackingPolicy.FromEnvironment() == LinuxOverlayStacking.OverrideRedirect
            && LinuxOverlayWindowPolicy.TryMakeOverrideRedirect(this);
        _movesItself = _overrideRedirect || LinuxOverlayStackingPolicy.IgnoresMoveRequests(
            Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP"));
        LinuxOverlayWindowPolicy.TryApply(this);
        PointerEntered += (_, _) => _pointerSeen = true;
        PointerPressed += BeginNonActivatingMove;
        foreach (var (name, raise) in new (string, Action)[]
        {
            ("StopTarget", () => Raise(StopRequested)), ("ConfirmCancelTarget", () => Raise(ConfirmCancelRequested)),
            ("DismissCancelTarget", () => Raise(DismissCancelRequested)), ("CopyTarget", () => Raise(CopyRequested)),
            ("RetryTarget", () => Raise(RetryRequested)), ("CloseTarget", () => Raise(CloseRequested)),
            ("CloseRetryTarget", () => Raise(CloseRequested)),
        })
            this.FindControl<Button>(name)!.Click += (_, _) => raise();
        if (_movesItself)
        {
            PointerMoved += ContinueSelfMove;
            PointerReleased += (_, _) => _drag = null;
            PointerCaptureLost += (_, _) => _drag = null;
        }
        PositionChanged += (_, _) =>
        {
            // The setter can notify while X11 still reports the old position.
            if (!_restoring && Position == _requestedPosition) _requestedPosition = null;
            SavePosition();
        };
        Opened += (_, _) =>
        {
            RestorePosition();
            LinuxOverlayWindowPolicy.TryApply(this);
        };
    }

    public void ShowBestEffort()
    {
        try
        {
            if (IsVisible) return;
            // The window manager takes the hints away when the window hides.
            LinuxOverlayWindowPolicy.TryApply(this);
            Show();
        }
        catch { /* Overlay feedback must not block transcription. */ }
    }

    public void HideBestEffort()
    {
        _pointerSeen = false;
        try { if (IsVisible) Hide(); } catch { }
    }

    public bool ReleaseFocusBestEffort()
    {
        if (!_pointerTakesFocus || !_pointerSeen || !IsVisible) return false;
        // Hyprland then focuses the window that had the focus before the overlay. A window it shows again does
        // not take the focus when it maps (#3339).
        HideBestEffort();
        return true;
    }

    void IDisposable.Dispose()
    {
        _placement.Dispose();
        try { Close(); } catch { }
    }

    private void RestorePosition()
    {
        var screen = LinuxActiveScreen.Of(this) ?? Screens.ScreenFromWindow(this) ?? Screens.Primary;
        if (screen is null) return;
        var scale = screen.Scaling <= 0 ? 1 : screen.Scaling;
        var pixelWidth = (int)Math.Round(Width * scale);
        var pixelHeight = (int)Math.Round(Height * scale);
        var point = LinuxOverlayPlacementCalculator.Restore(_placement.LoadBestEffort(),
            ToRect(screen.WorkingArea), pixelWidth, pixelHeight, scale);
        _restoring = true;
        // Before the setter, which raises PositionChanged itself while the window is not mapped.
        _requestedPosition = new(point.X, point.Y);
        try { Position = _requestedPosition.Value; }
        finally { _restoring = false; }
    }

    private void SavePosition()
    {
        if (_restoring || !IsVisible) return;
        var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        if (screen is null) return;
        var scale = screen.Scaling <= 0 ? 1 : screen.Scaling;
        var placement = LinuxOverlayPlacementCalculator.Capture(new(Position.X, Position.Y),
            ToRect(screen.WorkingArea), (int)Math.Round(Width * scale), (int)Math.Round(Height * scale));
        _placement.SaveDebounced(placement);
    }

    private void BeginNonActivatingMove(object? sender, PointerPressedEventArgs args)
    {
        if (!args.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        // A user move supersedes even a restore the window manager never acknowledged.
        _requestedPosition = null;
        if (_movesItself)
        {
            // Nobody would answer BeginMoveDrag: no window manager owns this window, or it ignores the request.
            _drag = (new(Position.X, Position.Y), ScreenPoint(args));
            args.Pointer.Capture(this);
            args.Handled = true;
            return;
        }
        try
        {
            BeginMoveDrag(args);
            LinuxOverlayWindowPolicy.TryApply(this);
        }
        catch { /* Compositor support is best-effort. */ }
    }

    private void ContinueSelfMove(object? sender, PointerEventArgs args)
    {
        if (_drag is not { } drag) return;
        try
        {
            var target = LinuxOverlayStackingPolicy.DragTo(drag.Window, drag.Pointer, ScreenPoint(args));
            Position = new(target.X, target.Y);
        }
        catch { /* Moving the overlay is best-effort. */ }
    }

    private LinuxOverlayPixelPoint ScreenPoint(PointerEventArgs args)
    {
        var point = this.PointToScreen(args.GetPosition(this));
        return new(point.X, point.Y);
    }

    /// <summary>The mode of the recording to try again is gone: the user picks the one to use.</summary>
    internal void PickMode(IReadOnlyList<HyperWhisper.Data.Entities.Mode> modes, string header,
        Action<HyperWhisper.Data.Entities.Mode> picked)
    {
        var menu = new MenuFlyout { Placement = PlacementMode.Top };
        menu.Items.Add(new MenuItem { Header = header, IsEnabled = false });
        foreach (var mode in modes)
        {
            var item = new MenuItem { Header = new TextBlock { Text = mode.Name } };
            item.Click += (_, _) => picked(mode);
            menu.Items.Add(item);
        }
        menu.ShowAt(this.FindControl<Button>("RetryTarget")!);
    }

    private void Raise(EventHandler? handlers)
    {
        if (handlers is null) return;
        foreach (EventHandler handler in handlers.GetInvocationList())
            try { handler(this, EventArgs.Empty); } catch { }
    }

    private static LinuxOverlayPixelRect ToRect(PixelRect rect) =>
        new(rect.X, rect.Y, rect.Width, rect.Height);
}
