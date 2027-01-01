using Avalonia.Threading;

namespace HyperWhisper.Linux;

/// <summary>
/// Repaints the whole window shortly after its size settles, so GNOME on X11 cannot keep showing
/// the picture from before a maximise or restore (#3236).
///
/// GNOME's compositor (mutter) copies a window's picture when X reports damage, then clears the
/// damage. A resize damages the whole window at once. When mutter's copy is taken before the app
/// has painted at the new size, and the clear reaches the X server after, the app's paint falls in
/// between: X reports nothing new, because the whole window already counted as damaged, and the
/// clear then discards it. An idle app paints once, so the old, smaller picture stayed on screen
/// until something else repainted, such as the pointer moving over a button. Plain Avalonia
/// windows do the same.
///
/// A paint after mutter has finished that frame is reported normally. The first repaint fixes the
/// picture quickly; the second covers a compositor frame still running at the first, and lands
/// after GNOME's 250 ms resize animation. Other desktops only see two extra paints per resize.
/// </summary>
public partial class MainWindow
{
    /// <summary>Waits before each repaint, the first one counted from the last size change.</summary>
    private static readonly TimeSpan[] SettledRepaintWaits =
        [TimeSpan.FromMilliseconds(120), TimeSpan.FromMilliseconds(380)];

    private DispatcherTimer? _settledRepaintTimer;
    private int _settledRepaintStep;

    /// <summary>How many settled repaints have run. For tests.</summary>
    internal int SettledRepaints { get; private set; }

    /// <summary>Starts the waits again, so dragging an edge repaints only once the drag pauses.</summary>
    private void ScheduleSettledRepaint()
    {
        if (_shuttingDown) return;
        if (_settledRepaintTimer is null)
        {
            _settledRepaintTimer = new DispatcherTimer();
            _settledRepaintTimer.Tick += OnSettledRepaintTick;
        }
        _settledRepaintTimer.Stop();
        _settledRepaintStep = 0;
        _settledRepaintTimer.Interval = SettledRepaintWaits[0];
        _settledRepaintTimer.Start();
    }

    private void OnSettledRepaintTick(object? sender, EventArgs e)
    {
        _settledRepaintTimer!.Stop();
        if (_shuttingDown) return;
        RepaintWholeWindow();
        SettledRepaints++;
        if (++_settledRepaintStep >= SettledRepaintWaits.Length) return;
        _settledRepaintTimer.Interval = SettledRepaintWaits[_settledRepaintStep];
        _settledRepaintTimer.Start();
    }

    /// <summary>The window itself draws nothing, so invalidating it repaints nothing. ShellGrid fills
    /// the window and has a (transparent) background for exactly this.</summary>
    internal void RepaintWholeWindow() => ShellGrid?.InvalidateVisual();
}
