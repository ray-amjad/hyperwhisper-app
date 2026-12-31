using HyperWhisper.Utilities;
using static HyperWhisper.RecordingDelivery.Tests.TestAssert;

namespace HyperWhisper.RecordingDelivery.Tests;

internal static class OverlayPlacementTests
{
    // The main screen with a taskbar below, a screen on its right with one on its left
    // side, and one on its left, higher up.
    private static readonly ScreenArea Main = new(0, 0, 1920, 1040);
    private static readonly ScreenArea Right = new(1980, 200, 1500, 900);
    private static readonly ScreenArea Left = new(-1600, -300, 1600, 860);

    internal static void RunAll(Action<string, Action> run)
    {
        run("bar position: without a saved position it is at the bottom centre of the screen in use", () =>
        {
            Equal((860d, 980d), OverlayPlacement.TopLeft(Main, 0, 0, 200, 40, -1, -1), "main screen");
            Equal((2630d, 1040d), OverlayPlacement.TopLeft(Right, 1920, 200, 200, 40, -1, -1), "right screen");
            Equal((-900d, 500d), OverlayPlacement.TopLeft(Left, -1600, -300, 200, 40, -1, -1), "left screen");
        });

        run("bar position: a saved position is the same place on every screen and comes back exactly", () =>
        {
            foreach (var (area, x, y) in new[] { (Main, 0d, 0d), (Right, 1920d, 200d), (Left, -1600d, -300d) })
            {
                var at = OverlayPlacement.TopLeft(area, x, y, 200, 40, 0.25, 0.5);
                That(at.X >= area.Left && at.X + 200 <= area.Right && at.Y >= area.Top && at.Y + 40 <= area.Bottom,
                    $"{at} is not on the screen {area}");
                var saved = OverlayPlacement.Ratios(area, x, y, at.X, at.Y);
                That(Math.Abs(saved.X - 0.25) < 1e-9 && Math.Abs(saved.Y - 0.5) < 1e-9, $"{area}: saved {saved}");
            }
        });

        run("bar position: a position saved by an earlier version stays where it was on the main screen", () =>
            Equal((480d, 780d), OverlayPlacement.TopLeft(Main, 0, 0, 200, 40, .25, .75), "main screen"));

        run("bar position: a position off the screen falls back to the bottom centre", () =>
            Equal((860d, 980d), OverlayPlacement.TopLeft(Main, 0, 0, 200, 40, 1.5, .5), "main screen"));
    }
}
