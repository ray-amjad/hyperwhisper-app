namespace HyperWhisper.Utilities;

/// <summary>A rectangle in one unit, all of it DIP or all of it pixels.</summary>
internal readonly record struct ScreenArea(double Left, double Top, double Width, double Height)
{
    internal double Right => Left + Width;
    internal double Bottom => Top + Height;
}

/// <summary>
/// Where the recording bar goes on a screen. The saved position is a part of the screen,
/// measured from the screen's own top left, so one saved position fits every screen.
/// Uses no window, so HyperWhisper.RecordingDelivery.Tests runs it on any system.
/// </summary>
internal static class OverlayPlacement
{
    private const double BottomMargin = 20;

    /// <summary>
    /// The top left corner of a bar of the given size: the saved position while its centre
    /// is on the screen, else the bottom centre.
    /// </summary>
    /// <param name="workArea">The screen without the taskbar.</param>
    /// <param name="originX">The left edge of the whole screen; 0 on the main one.</param>
    /// <param name="originY">The top edge of the whole screen; 0 on the main one.</param>
    /// <param name="xRatio">Saved distance from the screen's left edge, as a part of the work area's width; below 0 is none.</param>
    /// <param name="yRatio">The same from the top edge.</param>
    internal static (double X, double Y) TopLeft(
        ScreenArea workArea, double originX, double originY, double width, double height, double xRatio, double yRatio)
    {
        if (xRatio >= 0 && yRatio >= 0)
        {
            // The ratios already include the taskbar offset. If the taskbar now covers
            // the saved position, the bar moves to the work area's edge.
            var x = Math.Max(workArea.Left, originX + xRatio * workArea.Width);
            var y = Math.Max(workArea.Top, originY + yRatio * workArea.Height);

            var (centreX, centreY) = (x + width / 2, y + height / 2);
            if (centreX >= workArea.Left && centreX <= workArea.Right
                && centreY >= workArea.Top && centreY <= workArea.Bottom)
            {
                return (x, y);
            }
        }

        return (workArea.Left + (workArea.Width - width) / 2, workArea.Bottom - height - BottomMargin);
    }

    /// <summary>The position to save for a bar at the given corner. The reverse of <see cref="TopLeft"/>.</summary>
    internal static (double X, double Y) Ratios(ScreenArea workArea, double originX, double originY, double x, double y) =>
        ((x - originX) / workArea.Width, (y - originY) / workArea.Height);
}
