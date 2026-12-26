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
    private (LinuxOverlayPixelPoint Window, LinuxOverlayPixelPoint Pointer)? _drag;

    /// <summary>Where the overlay is, or was just asked to go: once the window is mapped, X11 keeps the
    /// old <see cref="Window.Position"/> (0,0 on the first show) until the server answers.</summary>
    internal PixelPoint AnchorPosition => _requestedPosition ?? Position;

    public event EventHandler? StopRequested;
    public event EventHandler? ConfirmCancelRequested;
    public event EventHandler? DismissCancelRequested;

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
        PointerPressed += BeginNonActivatingMove;
        if (_overrideRedirect)
        {
            PointerMoved += ContinueSelfMove;
            PointerReleased += (_, _) => _drag = null;
            PointerCaptureLost += (_, _) => _drag = null;
        }
        PositionChanged += (_, _) =>
        {
            _requestedPosition = null;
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
            if (!IsVisible) Show();
        }
        catch { /* Overlay feedback must not block transcription. */ }
    }

    public void HideBestEffort()
    {
        try { if (IsVisible) Hide(); } catch { }
    }

    void IDisposable.Dispose()
    {
        _placement.Dispose();
        try { Close(); } catch { }
    }

    private void RestorePosition()
    {
        var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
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
        if (IsWithin(args.Source, "StopTarget"))
        {
            Raise(StopRequested);
            args.Handled = true;
            return;
        }
        if (IsWithin(args.Source, "ConfirmCancelTarget"))
        {
            Raise(ConfirmCancelRequested);
            args.Handled = true;
            return;
        }
        if (IsWithin(args.Source, "DismissCancelTarget"))
        {
            Raise(DismissCancelRequested);
            args.Handled = true;
            return;
        }
        if (_overrideRedirect)
        {
            // No window manager owns this window, so nobody would answer BeginMoveDrag.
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

    private static bool IsWithin(object? source, string name)
    {
        for (var control = source as Control; control is not null; control = control.Parent as Control)
            if (string.Equals(control.Name, name, StringComparison.Ordinal)) return true;
        return false;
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
