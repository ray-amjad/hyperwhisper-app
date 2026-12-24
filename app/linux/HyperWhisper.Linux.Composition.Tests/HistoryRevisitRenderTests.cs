using System.Collections.Specialized;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HyperWhisper.Data.Entities;
using HyperWhisper.Linux;
using HyperWhisper.Linux.Platform.Desktop;
using HyperWhisper.PortableApplication.Audio;
using HyperWhisper.PortableApplication.Persistence;
using HyperWhisper.PortableApplication.ViewModels;

// Issue #2099. The History page template is rebuilt on every visit and its period combo selects
// "All" while it is built, which re-ran a full-table query on the UI thread per click. This builds
// the real MainWindow under the real App, goes Home -> History -> Home -> History, and counts the
// list reloads: every load (a success or a failure) replaces History.Items, which raises a Reset.
static class HistoryRevisitRenderTests
{
    public const string ProbeArgument = "--probe-history-revisit";

    public static Task RunAsync() =>
        XvfbProbe.RunAsync(ProbeArgument, "the #2099 History revisit probe", "en", "1440x900");

    /// <summary>The child half. Exit 0 only if an unchanged revisit loads nothing and a real change still loads.</summary>
    public static int RunProbe()
    {
        try
        {
            AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont().SetupWithoutStarting();
            var services = new LinuxDesktopServices();
            Directory.CreateDirectory(services.Paths.ConfigDirectory);
            File.WriteAllText(Path.Combine(services.Paths.ConfigDirectory, "settings.json"),
                """{"selectedModeId":"00000000-0000-0000-0000-000000000001","onboarding.skipped":true,"onboarding.completed":true}""");

            var window = new MainWindow(services);
            var failures = new List<string>();
            var exit = 2;
            using var done = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            Dispatcher.UIThread.Post(async () =>
            {
                try
                {
                    window.Show();
                    await Initialized(window);
                    await Run(window, (ApplicationShellViewModel)window.DataContext!, services, failures);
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

    private static async Task Run(MainWindow window, ApplicationShellViewModel shell, LinuxDesktopServices services, List<string> failures)
    {
        var loads = 0;
        NotifyCollectionChangedEventHandler count = (_, e) =>
        { if (e.Action == NotifyCollectionChangedAction.Reset) loads++; };
        shell.History.Items.CollectionChanged += count;
        try
        {
            // The rest of the Opened handler (recovery, a startup History reload, storage
            // maintenance) runs on its own schedule; on a slow runner it outlasted a fixed wait and
            // its reload swallowed the write below. Visit once, then wait until loads stop.
            await Visit(shell);
            await Quiet(() => loads);

            await Expect("Home -> History, nothing changed", expectedLoads: 0, rows: 0, () => Visit(shell));
            // A row written the way the workflow writes one: through its own repository, with no
            // History reload. The next visit has to show it.
            var writer = new HistoryRepository(new ApplicationDb(services.Paths), services.Paths);
            await writer.AddAsync(new Transcript { Text = "seeded", Status = TranscriptStatus.Completed, Date = DateTime.UtcNow });
            await Expect("first History visit after a write", expectedLoads: 1, rows: 1, () => Visit(shell));
            await Expect("Home -> History, nothing changed since the write", expectedLoads: 0, rows: 1, () => Visit(shell));
            await Expect("Home -> History again, nothing changed", expectedLoads: 0, rows: 1, () => Visit(shell));
            await Expect("choosing Today", expectedLoads: 1, rows: 1, () =>
            {
                Named<ComboBox>(window, "HistoryPeriod").SelectedIndex = 1;
                return Task.CompletedTask;
            });
            await Expect("Home -> History from Today (the combo shows All again)", expectedLoads: 1, rows: 1, () => Visit(shell));
            await Expect("Home -> History after that", expectedLoads: 0, rows: 1, () => Visit(shell));
            await Expect("Home -> History after MarkStale (storage cleanup)", expectedLoads: 1, rows: 1, () =>
            {
                shell.History.MarkStale();
                return Visit(shell);
            });

            // History is the open page from here on, so a click on it changes no selection. A recording
            // whose first save was refused is then only on disk, and the message says to open History.
            await Expect("clicking the open History page, nothing changed", expectedLoads: 0, rows: 1, () => Click(window, "history"));
            KeepUnsaved(shell, services);
            await Expect("clicking the open History page with a recording to save", expectedLoads: 1, rows: 2, () => Click(window, "history"));
            window.Hide();
            KeepUnsaved(shell, services);
            await Expect("showing the window again on History with a recording to save", expectedLoads: 1, rows: 3, () =>
            {
                window.Show();
                return Task.CompletedTask;
            });
            KeepUnsaved(shell, services);
            await Expect("the tray's History item on the open History page with a recording to save", expectedLoads: 1, rows: 4, () =>
            {
                typeof(MainWindow).GetMethod("NavigateFromTray", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, ["history"]);
                return Task.CompletedTask;
            });
            window.Hide();
            KeepUnsaved(shell, services);
            await Expect("the tray's History item from a hidden window with a recording to save", expectedLoads: 1, rows: 5, () =>
            {
                typeof(MainWindow).GetMethod("NavigateFromTray", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, ["history"]);
                return Task.CompletedTask;
            });
        }
        finally { shell.History.Items.CollectionChanged -= count; }

        async Task Expect(string step, int expectedLoads, int rows, Func<Task> act)
        {
            var before = loads;
            await act();
            // Past the search box's 250 ms debounce, so its query (if any) is counted here.
            await Settle(800);
            var ran = loads - before;
            var shown = window.GetVisualDescendants().OfType<ComboBox>().Any(control => control.Name == "HistoryPeriod");
            Console.WriteLine($"{step}: {ran} History loads, {shell.History.Items.Count} rows, status \"{shell.History.Status.Message}\"");
            if (ran != expectedLoads) failures.Add($"{step}: {ran} History loads, expected {expectedLoads}");
            if (!shown) failures.Add($"{step}: the History page is not on screen");
            if (shell.History.Items.Count != rows || (rows > 0 && shell.History.Selected?.Text != "seeded"))
                failures.Add($"{step}: History shows {shell.History.Items.Count} rows, selected \"{shell.History.Selected?.Text}\"");
        }
    }

    /// <summary>Waits until no History load has landed for a full second, at most 20 s.</summary>
    private static async Task Quiet(Func<int> loads)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        var seen = loads();
        while (DateTime.UtcNow < deadline)
        {
            await Settle(1000);
            if (loads() == seen) return;
            seen = loads();
        }
    }

    /// <summary>A recording the workflow keeps because its first save was refused.</summary>
    private static void KeepUnsaved(ApplicationShellViewModel shell, LinuxDesktopServices services)
    {
        const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        Directory.CreateDirectory(services.Paths.RecordingsDirectory);
        var path = Path.Combine(services.Paths.RecordingsDirectory, $"recording-{Guid.NewGuid():N}.wav");
        using (var file = File.Create(path))
        {
            CanonicalPcmWave.WriteHeader(file, new(16_000, 1, 16, 32_000), 32_000);
            file.Write(new byte[32_000]);
        }
        var workflow = typeof(HistoryViewModel).GetField("_workflow", hidden)!.GetValue(shell.History)!;
        workflow.GetType().GetMethod("KeepUnsavedRecording", hidden)!
            .Invoke(workflow, [new Transcript { AudioFilePath = path, Date = DateTime.UtcNow }]);
    }

    /// <summary>The press a mouse click sends to a sidebar item, on the text inside it.</summary>
    private static Task Click(Window window, string page)
    {
        var item = Named<ListBox>(window, "Navigation").Items.OfType<ListBoxItem>().Single(entry => entry.Tag is string tag && tag == page);
        var target = item.GetVisualDescendants().OfType<TextBlock>().First();
        target.RaiseEvent(new PointerPressedEventArgs(
            target, new Avalonia.Input.Pointer(1, PointerType.Mouse, isPrimary: true), window, default, 0,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), KeyModifiers.None));
        return Task.CompletedTask;
    }

    private static async Task Visit(ApplicationShellViewModel shell)
    {
        shell.Navigate("home");
        await Settle(100);
        shell.Navigate("history");
    }

    private static T Named<T>(Window window, string name) where T : Control =>
        window.GetVisualDescendants().OfType<T>().FirstOrDefault(control => control.Name == name)
        ?? throw new InvalidOperationException($"the window has no {name}");

    // The same task the window's Opened handler started; it loads settings and the database.
    private static Task Initialized(MainWindow window) =>
        (Task)typeof(MainWindow).GetMethod("EnsureInitializedAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(window, null)!;

    private static async Task Settle(int milliseconds)
    {
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);
        await Task.Delay(milliseconds);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
    }
}
