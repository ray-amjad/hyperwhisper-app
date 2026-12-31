using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HyperWhisper.Linux;
using HyperWhisper.Linux.Platform.Desktop;
using HyperWhisper.PortableApplication.ViewModels;

/// <summary>What a probe of the real MainWindow works with.</summary>
sealed record MainWindowProbeContext(
    MainWindow Window, ApplicationShellViewModel Shell, LinuxDesktopServices Services, List<string> Failures)
{
    public T Named<T>(string name) where T : Control =>
        Window.GetVisualDescendants().OfType<T>().FirstOrDefault(control => control.Name == name)
        ?? throw new InvalidOperationException($"the window has no {name}");

    public void Expect<T>(string label, T actual, T expected)
    {
        Console.WriteLine($"{label}: {actual}");
        if (!EqualityComparer<T>.Default.Equals(actual, expected)) Failures.Add($"{label} is {actual}, expected {expected}");
    }

    public T Private<T>(string field) =>
        (T)typeof(MainWindow).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Window)!;

    public void Click(string handler) =>
        typeof(MainWindow).GetMethod(handler, BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(Window, [Window, new Avalonia.Interactivity.RoutedEventArgs()]);

    /// <summary>What a sidebar click does.</summary>
    public void GoTo(string page) =>
        typeof(MainWindow).GetMethod("GoTo", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(Window, [page]);

    public static async Task Settle(int milliseconds = 300)
    {
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);
        await Task.Delay(milliseconds);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
    }
}

/// <summary>The child half shared by probes of the real MainWindow under the real App.</summary>
static class MainWindowProbe
{
    /// <summary>Exit 0 only if <paramref name="run"/> recorded no failure.</summary>
    public static int Run(Func<MainWindowProbeContext, Task> run, bool freshProfile = false,
        System.Text.Json.Nodes.JsonObject? settings = null)
    {
        try
        {
            AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont().SetupWithoutStarting();
            var services = new LinuxDesktopServices();
            // A profile that has finished onboarding, so the window opens on Home with no wizard,
            // unless the probe is about the wizard.
            Directory.CreateDirectory(services.Paths.ConfigDirectory);
            if (!freshProfile)
            {
                var ownSettings = settings is not null;
                settings ??= [];
                settings["selectedModeId"] = "00000000-0000-0000-0000-000000000001";
                settings["onboarding.skipped"] = true;
                settings["onboarding.completed"] = true;
                File.WriteAllText(Path.Combine(services.Paths.ConfigDirectory, "settings.json"), settings.ToJsonString());
                // The app refuses a settings file others can read, and then runs on its defaults.
                if (ownSettings)
                    File.SetUnixFileMode(Path.Combine(services.Paths.ConfigDirectory, "settings.json"), UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            var window = new MainWindow(services);
            var failures = new List<string>();
            var exit = 2;
            using var done = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            Dispatcher.UIThread.Post(async () =>
            {
                try
                {
                    window.Show();
                    await (Task)typeof(MainWindow).GetMethod("EnsureInitializedAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .Invoke(window, null)!;
                    await MainWindowProbeContext.Settle(900);
                    await run(new(window, (ApplicationShellViewModel)window.DataContext!, services, failures));
                    exit = failures.Count == 0 ? 0 : 1;
                }
                catch (Exception exception) { Console.Error.WriteLine(exception); exit = 2; }
                finally { done.Cancel(); }
            });
            Dispatcher.UIThread.MainLoop(done.Token);
            foreach (var failure in failures) Console.Error.WriteLine($"FAIL {failure}");
            return exit;
        }
        catch (Exception exception) { Console.Error.WriteLine(exception); return 2; }
    }
}
