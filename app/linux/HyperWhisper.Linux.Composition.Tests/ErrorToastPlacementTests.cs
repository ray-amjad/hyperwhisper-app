using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using HyperWhisper.Linux;
using HyperWhisper.Linux.Overlay;

// Quitting while an opened file transcribes shows the notice and, right after it, the overlay for the
// first time. X11 still reports the new overlay at 0,0 then, so the toast was centred on that corner with
// its left side cut off (#656).
static class ErrorToastPlacementTests
{
    public const string ProbeArgument = "--probe-error-toast-placement";

    public static Task RunAsync() =>
        XvfbProbe.RunAsync(ProbeArgument, "the #656 toast placement probe", "en", "1440x900");

    /// <summary>The child half: the real toast and overlay windows.</summary>
    public static int RunProbe()
    {
        // The toast finds the overlay through the desktop lifetime.
        AppBuilder.Configure<ProbeApp>().UsePlatformDetect().WithInterFont()
            .SetupWithClassicDesktopLifetime([], lifetime => lifetime.ShutdownMode = ShutdownMode.OnExplicitShutdown);
        var exit = 2;
        using var done = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                var passed = await Check("overlay right after the toast", (toast, overlay) =>
                {
                    toast.ShowError("A notice.", guidanceText: "long talk.mp3");
                    overlay.ShowBestEffort();
                });
                passed &= await Check("toast queued behind the overlay, as MainWindow does", (toast, overlay) =>
                {
                    overlay.ShowBestEffort();
                    Dispatcher.UIThread.Post(() => toast.ShowError("A notice."), DispatcherPriority.Background);
                });
                exit = passed ? 0 : 1;
            }
            catch (Exception exception) { Console.Error.WriteLine(exception); }
            finally { done.Cancel(); }
        });
        Dispatcher.UIThread.MainLoop(done.Token);
        return exit;
    }

    private static async Task<bool> Check(string order, Action<LinuxErrorToastWindow, LinuxRecordingOverlayWindow> show)
    {
        var toast = new LinuxErrorToastWindow();
        // A new overlay each time: only its first show starts at 0,0.
        var overlay = new LinuxRecordingOverlayWindow(new LinuxRecordingOverlayViewModel(), new NoPlacement());
        try
        {
            show(toast, overlay);
            await Task.Delay(700);
            var x = overlay.Position.X + ((int)overlay.Bounds.Width - (int)toast.Bounds.Width) / 2;
            var y = overlay.Position.Y - (int)Math.Round(toast.Bounds.Height) - 12;
            var passed = overlay.Position != default && Math.Abs(toast.Position.X - x) <= 1 && Math.Abs(toast.Position.Y - y) <= 1;
            Console.WriteLine($"{(passed ? "ok" : "FAIL")} {order}: overlay at {overlay.Position}, toast at {toast.Position}, expected {x}, {y}");
            return passed;
        }
        finally
        {
            toast.DismissImmediately();
            toast.Close();
            ((IDisposable)overlay).Dispose();
        }
    }

    /// <summary>The app's resources without its start-up.</summary>
    private sealed class ProbeApp : App
    {
        public override void OnFrameworkInitializationCompleted() { }
    }

    private sealed class NoPlacement : ILinuxOverlayPlacementStore
    {
        public LinuxOverlayPlacement? Load() => null;
        public void Save(LinuxOverlayPlacement placement) { }
    }
}
