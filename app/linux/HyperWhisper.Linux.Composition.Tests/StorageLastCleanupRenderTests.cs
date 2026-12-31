using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HyperWhisper.Data.Entities;
using HyperWhisper.Linux;
using HyperWhisper.Linux.Platform.Desktop;
using HyperWhisper.PortableApplication.Persistence;
using HyperWhisper.PortableApplication.ViewModels;
using Microsoft.EntityFrameworkCore;

// Issue #1371. Settings -> Storage is a page template, built only while it is shown and rebuilt on
// every visit, and the window wrote the "Last cleanup" line straight into the page's TextBlock. The
// start-up cleanup runs on Home, so it found no TextBlock and the line stayed blank until Delete
// Now; leaving Settings and coming back built a fresh, blank page. This builds the real MainWindow
// under the real App on a profile whose only transcript is older than its 1-day auto-delete, lets
// the start-up cleanup remove it, then reads the line the page shows on a first visit and a revisit.
static class StorageLastCleanupRenderTests
{
    public const string ProbeArgument = "--probe-storage-last-cleanup";

    public static Task RunAsync() =>
        XvfbProbe.RunAsync(ProbeArgument, "the #1371 storage last-cleanup probe", "en", "1440x900");

    /// <summary>The child half. Exit 0 only if both visits show the start-up cleanup's line.</summary>
    public static int RunProbe()
    {
        try
        {
            AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont().SetupWithoutStarting();
            var services = new LinuxDesktopServices();
            // A profile that has finished onboarding, so the window opens on Home with no wizard,
            // with Automatic Cleanup on at one day.
            Directory.CreateDirectory(services.Paths.ConfigDirectory);
            var settingsPath = Path.Combine(services.Paths.ConfigDirectory, "settings.json");
            File.WriteAllText(settingsPath,
                """{"selectedModeId":"00000000-0000-0000-0000-000000000001","onboarding.skipped":true,"onboarding.completed":true,"autoDeleteEnabled":true,"autoDeleteDaysOld":1}""");
            // Settings refuses a file that is not owner-only, and a refused file leaves cleanup off.
            File.SetUnixFileMode(settingsPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            var database = new ApplicationDb(services.Paths);
            database.InitializeAsync().GetAwaiter().GetResult();
            new HistoryRepository(database, services.Paths).AddAsync(new Transcript
            {
                Text = "ten days old",
                Status = TranscriptStatus.Completed,
                Date = DateTime.UtcNow.AddDays(-10),
            }).GetAwaiter().GetResult();

            var window = new MainWindow(services);
            var failures = new List<string>();
            var exit = 2;
            using var done = new CancellationTokenSource(TimeSpan.FromSeconds(50));
            Dispatcher.UIThread.Post(async () =>
            {
                try
                {
                    window.Show();
                    await Initialized(window);
                    var shell = (ApplicationShellViewModel)window.DataContext!;
                    await Run(window, shell, database, services.Paths.LogsDirectory, failures);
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

    private static async Task Run(MainWindow window, ApplicationShellViewModel shell, ApplicationDb database, string logsDirectory, List<string> failures)
    {
        // Nobody edits a setting here, so nothing may save one. A cleanup that saved settings would
        // raise StorageSettingsChanged, which runs another cleanup: the line looped save -> sweep in
        // review round 1, and the second sweep's 0 replaced the start-up sweep's count.
        var storageChanges = 0;
        shell.Settings.StorageSettingsChanged += (_, _) => storageChanges++;

        // The start-up cleanup runs later in the Opened handler, on Home. Wait until it has removed
        // the row, then for the status update it posts after the inventory read.
        var deadline = DateTime.UtcNow.AddSeconds(25);
        while (await Remaining(database) > 0)
        {
            if (DateTime.UtcNow > deadline) { failures.Add("the start-up cleanup never removed the 10-day-old transcript"); return; }
            await Task.Delay(200);
        }
        await Settle();
        Console.WriteLine("start-up cleanup removed the 10-day-old transcript");

        shell.Navigate("storage");
        await Settle();
        Expect("Storage, first visit after the start-up cleanup", Line(window), failures);

        shell.Navigate("home");
        await Settle();
        shell.Navigate("storage");
        await Settle();
        Expect("Storage, after leaving Settings and coming back", Line(window), failures);

        shell.Navigate("home");
        await Settle();
        // Refuse the delete immediately, without waiting for SQLite's lock timeout.
        await new HistoryRepository(database).AddAsync(new Transcript
        {
            Text = "expired", Status = TranscriptStatus.Completed, Date = DateTime.UtcNow.AddDays(-10),
        });
        await using var context = database.CreateContext();
        await context.Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER refuse_cleanup BEFORE DELETE ON Transcripts BEGIN SELECT RAISE(ABORT, 'refused'); END");
        await Sweep(window);
        if (!File.ReadLines(Path.Combine(logsDirectory, "diagnostics", "diagnostics.log"))
                .Any(line => line.Contains("\"component\":\"Storage\"") && line.Contains("\"outcome\":\"Failed\"")))
            failures.Add("a refused background cleanup wrote no Storage failure");
        for (var visit = 1; visit <= 2; visit++)
        {
            shell.Navigate("storage");
            await Settle();
            Expect($"after refused cleanup, visit {visit}", Line(window), failures);
            if (!HasError(window)) failures.Add($"no error on Storage visit {visit} after failure on Home");
            if (visit == 1) { shell.Navigate("home"); await Settle(); }
        }
        await context.Database.ExecuteSqlRawAsync("DROP TRIGGER refuse_cleanup");
        await Sweep(window);
        await Settle();
        if (HasError(window) || await Remaining(database) != 0)
            failures.Add("a successful cleanup did not clear the error and remove the expired row");

        Console.WriteLine($"storage-settings changes with no edit: {storageChanges}");
        if (storageChanges != 0)
            failures.Add($"{storageChanges} settings save(s) with no edit, each running another cleanup");

        await CheckUnitAndCountdown(window, shell, database, failures);
    }

    /// <summary>Another unit takes effect at the next check, which the page counts down to, so a wrong one deletes nothing at once.</summary>
    private static async Task CheckUnitAndCountdown(MainWindow window, ApplicationShellViewModel shell, ApplicationDb database, List<string> failures)
    {
        string? Countdown() => window.GetVisualDescendants().OfType<TextBlock>()
            .FirstOrDefault(control => control.Name == "StorageNextCheckText" && control.IsEffectivelyVisible)?.Text;
        var before = Countdown();
        await Task.Delay(1500);
        Console.WriteLine($"days: \"{before}\", then \"{Countdown()}\"");
        if (before?.StartsWith("Next check: 59m", StringComparison.Ordinal) != true || before == Countdown()) failures.Add("the page does not count down to the hourly check");

        await new HistoryRepository(database).AddAsync(new Transcript
        {
            Text = "ten minutes old", Status = TranscriptStatus.Completed, Date = DateTime.UtcNow.AddMinutes(-10),
        });
        var units = window.GetVisualDescendants().OfType<ComboBox>().Single(control => control.Name == "SettingsAutoDeleteUnit");
        if (units.SelectedIndex != 2) failures.Add($"the unit list opens at {units.SelectedIndex}, not at days");
        units.SelectedIndex = 0;
        await Settle();
        await Settle();
        Console.WriteLine($"minutes: \"{Countdown()}\", {shell.Settings.AutoDeleteValue} {shell.Settings.AutoDeleteUnit}");
        if (!System.Text.RegularExpressions.Regex.IsMatch(Countdown() ?? "", "^Next check: (1m|[0-9]+s)$")) failures.Add($"after a change to minutes the page reads {Countdown()}");
        if (await Remaining(database) != 1) failures.Add("the change to minutes deleted a recording at once");
        // What the next check does.
        await Sweep(window);
        if (await Remaining(database) != 0) failures.Add("the check did not count in minutes");
    }

    private static Task Sweep(MainWindow window) =>
        (Task)typeof(MainWindow).GetMethod("RunStorageMaintenanceAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(window, [CancellationToken.None])!;

    private static bool HasError(Window window) => window.GetVisualDescendants().OfType<TextBlock>()
        .Any(line => line.Name == "StorageErrorText" && line.IsEffectivelyVisible && !string.IsNullOrWhiteSpace(line.Text));

    private static async Task<int> Remaining(ApplicationDb database)
    {
        await using var context = database.CreateContext();
        return await context.Transcripts.CountAsync();
    }

    private static void Expect(string label, string? actual, List<string> failures)
    {
        Console.WriteLine($"{label}: \"{actual}\"");
        // The start-up sweep removed the one seeded transcript; no later sweep may have replaced it.
        if (actual is null || !actual.StartsWith("Last cleanup:", StringComparison.Ordinal)
            || !actual.Contains("; 1 transcript and 0 audio files removed.", StringComparison.Ordinal))
            failures.Add($"{label} reads \"{actual}\", expected the start-up sweep's \"Last cleanup: …; 1 transcript and 0 audio files removed.\"");
    }

    private static string? Line(Window window) =>
        (window.GetVisualDescendants().OfType<TextBlock>()
            .FirstOrDefault(control => control.Name == "StoragePathText" && control.IsEffectivelyVisible)
         ?? throw new InvalidOperationException("Storage shows no StoragePathText")).Text;

    // The same task the window's Opened handler started; it loads settings and arms the auto-save.
    private static Task Initialized(MainWindow window) =>
        (Task)typeof(MainWindow).GetMethod("EnsureInitializedAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(window, null)!;

    private static async Task Settle()
    {
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);
        await Task.Delay(600);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
    }
}
