using HyperWhisper.Linux.Platform.Desktop;

// #3236. Who draws the main window's title bar: the pure decision, every override spelling, every
// shape of _NET_FRAME_EXTENTS and of the measured frame (window managers without EWMH), plus the X11
// reader's no-crash paths. The reader and the measurement against a real X server (and a window
// manager's frame) are covered by the composition harness under Xvfb.
static class WindowChromePolicyTests
{
    private static readonly long[] NoFrame = [0, 0, 0, 0];
    private static readonly long[] ThinBorder = [1, 1, 1, 1];
    private static readonly long[] TitleBar = [4, 4, 37, 4];

    public static Task OverridesForceTheMode()
    {
        foreach (var value in new[] { "app", "APP", " App ", "app\n" })
        {
            Assert.Equal(LinuxWindowChromeMode.App, LinuxWindowChromePolicy.ParseOverride(value));
            // A forced app chrome holds even when the window manager drew a title bar.
            var decision = LinuxWindowChromePolicy.Decide(value, TitleBar);
            Assert.Equal(LinuxWindowChromeMode.App, decision.Mode);
            Assert.True(decision.IsFinal, $"override '{value}' is not final");
            Assert.True(decision.Reason.Contains("=app", StringComparison.Ordinal), decision.Reason);
        }
        foreach (var value in new[] { "native", "NATIVE", "\tNative " })
        {
            Assert.Equal(LinuxWindowChromeMode.Native, LinuxWindowChromePolicy.ParseOverride(value));
            foreach (var extents in new[] { null, NoFrame, TitleBar })
            {
                var decision = LinuxWindowChromePolicy.Decide(value, extents);
                Assert.Equal(LinuxWindowChromeMode.Native, decision.Mode);
                Assert.True(decision.IsFinal, $"override '{value}' is not final");
                Assert.True(decision.Reason.Contains("=native", StringComparison.Ordinal), decision.Reason);
            }
        }
        return Task.CompletedTask;
    }

    public static Task UnknownOverridesMeanAutomatic()
    {
        foreach (var value in new[] { null, "", "   ", "auto", "server", "client", "csd", "none", "app native", "nativ", "1", "0", "appp" })
        {
            Assert.Equal<LinuxWindowChromeMode?>(null, LinuxWindowChromePolicy.ParseOverride(value));
            Assert.Equal(LinuxWindowChromeMode.App, LinuxWindowChromePolicy.Decide(value, NoFrame).Mode);
            Assert.Equal(LinuxWindowChromeMode.Native, LinuxWindowChromePolicy.Decide(value, TitleBar).Mode);
        }
        return Task.CompletedTask;
    }

    public static Task FrameExtentsDecideAutomaticMode()
    {
        // Not reported yet: the app's chrome, and keep looking.
        var unknown = LinuxWindowChromePolicy.Decide(null, null);
        Assert.Equal(LinuxWindowChromeMode.App, unknown.Mode);
        Assert.True(!unknown.IsFinal, "unknown extents must not end the check");

        // Honoured the no-frame hint: zero, or a thin border the window manager keeps.
        foreach (var extents in new[] { NoFrame, ThinBorder, [0, 0, 9, 0], [9, 9, 9, 9] })
        {
            var decision = LinuxWindowChromePolicy.Decide(null, extents);
            Assert.Equal(LinuxWindowChromeMode.App, decision.Mode);
            Assert.True(!decision.IsFinal, $"{string.Join(',', extents)} ended the check");
        }

        // A title bar on any edge: the window manager's frame wins, for good.
        foreach (var extents in new long[][] { TitleBar, [0, 0, 10, 0], [0, 0, 0, 28], [24, 0, 0, 0], [0, 30, 0, 0], [1, 1, 64, 1] })
        {
            var decision = LinuxWindowChromePolicy.Decide(null, extents);
            Assert.Equal(LinuxWindowChromeMode.Native, decision.Mode);
            Assert.True(decision.IsFinal, $"{string.Join(',', extents)} did not end the check");
            Assert.True(decision.Reason.Contains("top", StringComparison.Ordinal), decision.Reason);
        }
        return Task.CompletedTask;
    }

    public static Task MalformedFrameExtentsKeepTheAppChrome()
    {
        foreach (var extents in new long[][]
        {
            [], [37], [0, 0, 37], [0, 0, 37, 0, 0], [0, 0, 37, 0, 0, 0, 0, 0],
            [-1, 0, 37, 0], [0, 0, -37, 0], [0, 0, 37, long.MinValue],
            [0, 0, 5000, 0], [0, 0, long.MaxValue, 0], [0, 0, uint.MaxValue, 0],
        })
        {
            var decision = LinuxWindowChromePolicy.Decide(null, extents);
            Assert.Equal(LinuxWindowChromeMode.App, decision.Mode);
            Assert.True(!decision.IsFinal, $"malformed {string.Join(',', extents)} ended the check");
            Assert.True(decision.Reason.Contains("malformed", StringComparison.Ordinal), decision.Reason);
        }
        // The edge cases of the plausible range still count.
        Assert.Equal(LinuxWindowChromeMode.Native,
            LinuxWindowChromePolicy.Decide(null, [0, 0, LinuxWindowChromePolicy.MaximumPlausibleExtent, 0]).Mode);
        Assert.Equal(LinuxWindowChromeMode.Native,
            LinuxWindowChromePolicy.Decide(null, [0, 0, LinuxWindowChromePolicy.MinimumTitleBarExtent, 0]).Mode);
        Assert.Equal(LinuxWindowChromeMode.App,
            LinuxWindowChromePolicy.Decide(null, [0, 0, LinuxWindowChromePolicy.MinimumTitleBarExtent - 1, 0]).Mode);
        return Task.CompletedTask;
    }

    public static Task MeasuredFrameDecidesWhenNoExtentsAreReported()
    {
        // twm: no _NET_FRAME_EXTENTS, window reparented 2 px in from the frame's left and 21 px
        // below its top (title bar + border): native, for good.
        foreach (var measured in new long[][] { [2, 2, 21, 2], [0, 0, 10, 0], [0, 0, 0, 24], [24, 0, 0, 0], [0, 30, 0, 0],
            [1, 1, 64, 1], [0, 0, LinuxWindowChromePolicy.MaximumPlausibleMeasuredFrame, 0] })
        {
            var decision = LinuxWindowChromePolicy.Decide(null, null, measured);
            Assert.Equal(LinuxWindowChromeMode.Native, decision.Mode);
            Assert.True(decision.IsFinal, $"measured {string.Join(',', measured)} did not end the check");
            Assert.True(decision.Reason.Contains("measured", StringComparison.Ordinal), decision.Reason);
            Assert.True(decision.Reason.Contains("no frame extents", StringComparison.Ordinal), decision.Reason);
        }

        // No window manager (not reparented: 0,0,0,0), mutter/KWin reparenting an undecorated window
        // at offset 0, or a thin border below the title-bar threshold: the app's chrome, keep looking.
        foreach (var measured in new long[][] { NoFrame, ThinBorder, [4, 4, 4, 4], [0, 0, 9, 0], [9, 9, 9, 9] })
        {
            var decision = LinuxWindowChromePolicy.Decide(null, null, measured);
            Assert.Equal(LinuxWindowChromeMode.App, decision.Mode);
            Assert.True(!decision.IsFinal, $"measured {string.Join(',', measured)} ended the check");
            Assert.True(decision.Reason.Contains("drew no title bar", StringComparison.Ordinal), decision.Reason);
        }

        // Not measurable: same as before the measurement existed.
        var unknown = LinuxWindowChromePolicy.Decide(null, null, null);
        Assert.Equal(LinuxWindowChromeMode.App, unknown.Mode);
        Assert.True(!unknown.IsFinal, "an unmeasurable frame ended the check");
        Assert.Equal("the window manager reports no frame extents", unknown.Reason);

        // Not a frame: wrong shape, negative, or so far in that the "frame" is a virtual root or a
        // desktop window. The app's chrome, keep looking.
        foreach (var measured in new long[][] { [], [21], [0, 0, 21], [0, 0, 21, 0, 0], [-2, 0, 21, 0], [0, 0, -21, 0],
            [460, 460, 200, 200], [0, 0, LinuxWindowChromePolicy.MaximumPlausibleMeasuredFrame + 1, 0], [0, 0, long.MaxValue, 0] })
        {
            var decision = LinuxWindowChromePolicy.Decide(null, null, measured);
            Assert.Equal(LinuxWindowChromeMode.App, decision.Mode);
            Assert.True(!decision.IsFinal, $"measured {string.Join(',', measured)} ended the check");
            Assert.True(decision.Reason.Contains("not one", StringComparison.Ordinal), decision.Reason);
        }
        return Task.CompletedTask;
    }

    public static Task ReportedExtentsOutrankTheMeasuredFrame()
    {
        // An EWMH window manager's own word wins over the geometry, either way round.
        var honoured = LinuxWindowChromePolicy.Decide(null, NoFrame, [2, 2, 21, 2]);
        Assert.Equal(LinuxWindowChromeMode.App, honoured.Mode);
        Assert.True(honoured.Reason.Contains("extents left 0", StringComparison.Ordinal), honoured.Reason);
        var framed = LinuxWindowChromePolicy.Decide(null, TitleBar, NoFrame);
        Assert.Equal(LinuxWindowChromeMode.Native, framed.Mode);
        Assert.True(framed.IsFinal, "reported extents with a title bar did not end the check");
        // Malformed extents stay malformed; the measurement is only for a missing property.
        var malformed = LinuxWindowChromePolicy.Decide(null, [0, 0, 37], [2, 2, 21, 2]);
        Assert.Equal(LinuxWindowChromeMode.App, malformed.Mode);
        Assert.True(malformed.Reason.Contains("malformed", StringComparison.Ordinal), malformed.Reason);
        // Overrides beat the measurement too.
        Assert.Equal(LinuxWindowChromeMode.App, LinuxWindowChromePolicy.Decide("app", null, [2, 2, 21, 2]).Mode);
        Assert.Equal(LinuxWindowChromeMode.Native, LinuxWindowChromePolicy.Decide("native", null, NoFrame).Mode);
        return Task.CompletedTask;
    }

    public static Task FrameExtentsReaderNeverThrows()
    {
        // No window: nothing to read, and no X call is made.
        Assert.Equal<IReadOnlyList<long>?>(null, X11WindowFrameExtents.TryRead(IntPtr.Zero));
        // No X display (CI runs this harness without one): XOpenDisplay fails and the reader says unknown.
        // With a display, a window id nobody owns raises BadWindow, which the reader swallows.
        Assert.Equal<IReadOnlyList<long>?>(null, X11WindowFrameExtents.TryRead((IntPtr)0x7ffff001));
        // The frame measurement follows the same rules: no window, no display or BadWindow -> unknown.
        Assert.Equal<IReadOnlyList<long>?>(null, X11WindowFrameExtents.TryMeasureFrame(IntPtr.Zero));
        Assert.Equal<IReadOnlyList<long>?>(null, X11WindowFrameExtents.TryMeasureFrame((IntPtr)0x7ffff001));
        return Task.CompletedTask;
    }
}
