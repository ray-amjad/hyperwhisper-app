using HyperWhisper.Linux.Platform.Desktop;

// #3236. Who draws the main window's title bar: the pure decision, every override spelling and
// every shape of _NET_FRAME_EXTENTS, plus the X11 reader's no-crash paths. The reader against a real
// X server (and a window manager's frame) is covered by the composition harness under Xvfb.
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

    public static Task FrameExtentsReaderNeverThrows()
    {
        // No window: nothing to read, and no X call is made.
        Assert.Equal<IReadOnlyList<long>?>(null, X11WindowFrameExtents.TryRead(IntPtr.Zero));
        // No X display (CI runs this harness without one): XOpenDisplay fails and the reader says unknown.
        // With a display, a window id nobody owns raises BadWindow, which the reader swallows.
        Assert.Equal<IReadOnlyList<long>?>(null, X11WindowFrameExtents.TryRead((IntPtr)0x7ffff001));
        return Task.CompletedTask;
    }
}
