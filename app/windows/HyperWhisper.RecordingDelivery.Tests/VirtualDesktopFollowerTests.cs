using HyperWhisper.Services.Platform;
using static HyperWhisper.RecordingDelivery.Tests.TestAssert;

namespace HyperWhisper.RecordingDelivery.Tests;

internal static class VirtualDesktopFollowerTests
{
    private static readonly IntPtr Bar = 1;
    private static readonly IntPtr Editor = 2;
    private static readonly IntPtr Browser = 3;
    private static readonly IntPtr Unknown = 4;

    internal static void RunAll(Action<string, Action> run)
    {
        run("virtual desktops: the bar goes to the desktop of the window in front, once", () =>
        {
            var desktops = new FakeDesktops();
            That(!VirtualDesktopFollower.FollowOnce(desktops, Bar, Editor), "the bar moved on its own desktop");

            desktops.Current = desktops.Second;
            That(!VirtualDesktopFollower.FollowOnce(desktops, Bar, Editor), "the bar moved while the old window was still in front");
            That(!VirtualDesktopFollower.FollowOnce(desktops, Bar, Unknown), "the bar moved to an unknown desktop");
            That(!VirtualDesktopFollower.FollowOnce(desktops, Bar, IntPtr.Zero), "the bar moved with no window in front");
            That(VirtualDesktopFollower.FollowOnce(desktops, Bar, Browser), "the bar stayed behind");
            That(!VirtualDesktopFollower.FollowOnce(desktops, Bar, Browser), "the bar moved twice");
            Equal(1, desktops.Moves, "moves");
        });

        run("virtual desktops: it follows while the bar shows and stops when the bar hides", () =>
        {
            var desktops = new FakeDesktops();
            using var follower = new VirtualDesktopFollower(() => desktops, () => Browser, TimeSpan.FromMilliseconds(5));
            follower.Start(Bar);
            follower.Start(Bar);
            desktops.Current = desktops.Second;
            That(SpinWait.SpinUntil(() => desktops.Moves == 1, 5000), "the bar did not follow");

            follower.Stop();
            Thread.Sleep(50);
            desktops.Current = desktops.First;
            desktops.Place(Browser, desktops.First);
            Thread.Sleep(100);
            Equal(1, desktops.Moves, "moves after the bar was hidden");
        });
    }

    private sealed class FakeDesktops : IVirtualDesktops
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<IntPtr, Guid> _windows = new();
        private int _moves;

        public Guid First { get; } = Guid.NewGuid();
        public Guid Second { get; } = Guid.NewGuid();
        public Guid Current { get; set; }
        public int Moves => Volatile.Read(ref _moves);

        public FakeDesktops()
        {
            Current = First;
            _windows[Bar] = First;
            _windows[Editor] = First;
            _windows[Browser] = Second;
            _windows[Unknown] = Guid.Empty;
        }

        public void Place(IntPtr window, Guid desktop) => _windows[window] = desktop;
        public bool? IsOnCurrentDesktop(IntPtr window) => _windows[window] == Current;
        public Guid? DesktopOf(IntPtr window) => _windows.TryGetValue(window, out var id) ? id : null;

        public bool Move(IntPtr window, Guid desktop)
        {
            _windows[window] = desktop;
            Interlocked.Increment(ref _moves);
            return true;
        }
    }
}
