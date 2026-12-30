using System.Reflection;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HyperWhisper.Linux;
using HyperWhisper.Linux.Platform.Desktop;
using HyperWhisper.PortableApplication.ViewModels;

// Issue #2124. Every Backup failure (inspect, preview, import, export) lands in Backup.Status, and
// the Linux page bound none of it: choosing a file the core rejects closed the selection panel with
// no word why. This builds the real MainWindow under the real App, exports a real backup, breaks
// modes[0].id the way the issue does, inspects it the way Choose File… does, and reads the page.
// Issue #2507: a successful export or import said nothing either; the same page now shows a line.
static class BackupErrorRenderTests
{
    public const string ProbeArgument = "--probe-backup-error";

    public static Task RunAsync() =>
        XvfbProbe.RunAsync(ProbeArgument, "the #2124 Backup error probe", "en", "1440x900");

    /// <summary>The child half. Exit 0 only if the page shows the failure and hides it again.</summary>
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
                    await Run(window, (ApplicationShellViewModel)window.DataContext!, services.Paths.ConfigDirectory, failures);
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

    private static async Task Run(MainWindow window, ApplicationShellViewModel shell, string scratch, List<string> failures)
    {
        shell.Navigate("backup");
        await Settle();
        Expect("on opening the page", window, shown: null, failures);

        // A real export from this profile, then the one bad field the issue names.
        var good = Path.Combine(scratch, "good.hwbackup");
        shell.Backup.Path = good;
        await shell.Backup.ExportAsync();
        await Settle();
        Expect("after a good export", window, shown: null, failures);
        ExpectDone("after a good export", window, "Backup exported successfully. good.hwbackup", failures);
        ExpectInView("after a good export", window, "BackupSuccessText", failures);
        var json = JsonNode.Parse(File.ReadAllText(good))!;
        var modes = json["modes"] as JsonArray;
        if (modes is not { Count: > 0 }) { failures.Add("the exported backup holds no modes to break"); return; }
        modes[0]!["id"] = 5;
        var bad = Path.Combine(scratch, "bad.hwbackup");
        File.WriteAllText(bad, json.ToJsonString());

        // What OnChooseBackup does once the picker returns a file.
        shell.Backup.Path = bad;
        await shell.Backup.InspectAsync();
        await Settle();
        Expect("after choosing a backup with modes[0].id 5", window, shown: "modes[0].id", failures);

        shell.Backup.Path = Path.Combine(scratch, "missing.hwbackup");
        await shell.Backup.InspectAsync();
        await Settle();
        Expect("after choosing a file that is gone", window, shown: "Could not read", failures);

        var localization = ((App)Application.Current!).Localization;
        localization.SetCulture(System.Globalization.CultureInfo.GetCultureInfo("de"));
        await shell.Backup.InspectAsync();
        await Settle();
        Expect("missing file in German", window, shown: "Die Sicherungsdatei konnte nicht gelesen werden.", failures);
        localization.SetCulture(System.Globalization.CultureInfo.GetCultureInfo("en"));

        shell.Backup.Path = good;
        await shell.Backup.InspectAsync();
        await Settle();
        Expect("after choosing the good backup again", window, shown: null, failures);
        ExpectDone("after choosing the good backup again", window, null, failures);

        // #2507: Preview, confirm, Import Selected. The import said nothing at all.
        shell.Backup.ImportSettings = false;
        await shell.Backup.PreviewAsync();
        shell.Backup.ImportConfirmed = true;
        await shell.Backup.ImportAsync();
        await Settle();
        Expect("after an import", window, shown: null, failures);
        ExpectDone("after an import", window, "Backup imported successfully. Modes: 1, vocabulary added: 0, conflicts: 0.", failures);
        ExpectInView("after an import", window, "BackupSuccessText", failures);

        shell.Backup.ImportSettings = true;
        shell.Backup.ImportModes = false;
        shell.Backup.ImportVocabulary = false;
        shell.Backup.ImportCredentials = true;
        await shell.Backup.PreviewAsync();
        shell.Backup.ImportConfirmed = true;
        await shell.Backup.ImportAsync();
        await Settle();
        ExpectDone("after a settings import", window, "Backup imported successfully. Settings restored. The backup holds no API keys.", failures);

        // Scrolled back to the top, a second result is brought into view again.
        PageScroll(window).Offset = default;
        await Settle();
        shell.Backup.ImportConfirmed = false;
        await shell.Backup.ImportAsync();
        await Settle();
        ExpectInView("after an unconfirmed import", window, "BackupErrorBanner", failures);

        shell.Backup.Path = "relative";
        await shell.Backup.ExportAsync();
        await Settle();
        Expect("after a refused export", window, shown: "backup destination", failures);
        ExpectDone("after a refused export", window, null, failures);
    }

    // The line that says an export or import worked (#2507); null: it must be hidden.
    private static void ExpectDone(string step, Window window, string? expected, List<string> failures)
    {
        var line = window.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(text => text.Name == "BackupSuccessText");
        var shown = line is { IsEffectivelyVisible: true } ? line.Text : null;
        Console.WriteLine($"{step}: success line \"{shown}\"");
        if (shown != expected) failures.Add($"{step}: the success line reads \"{shown}\", expected \"{expected}\"");
    }

    private static ScrollViewer PageScroll(Window window) =>
        Named<StackPanel>(window, "BackupScreen").FindAncestorOfType<ScrollViewer>()!;

    // At the default window size the open Import card is taller than the page, and the result is below it.
    private static void ExpectInView(string step, Window window, string name, List<string> failures)
    {
        var scroll = PageScroll(window);
        var line = Named<Control>(window, name);
        var top = line.TranslatePoint(default, scroll)?.Y ?? double.NaN;
        Console.WriteLine($"{step}: {name} at {top:0}..{top + line.Bounds.Height:0} of {scroll.Bounds.Height:0}, content {scroll.Extent.Height:0}");
        if (!(line.IsEffectivelyVisible && top >= 0 && top + line.Bounds.Height <= scroll.Bounds.Height))
            failures.Add($"{step}: {name} is outside the visible page");
    }

    // shown null: the banner must be hidden. Otherwise it must be visible and its text contain shown.
    private static void Expect(string step, Window window, string? shown, List<string> failures)
    {
        var banner = Named<Border>(window, "BackupErrorBanner");
        var text = Named<TextBlock>(window, "BackupErrorText");
        var visible = banner.IsEffectivelyVisible && banner.Bounds.Height > 0;
        Console.WriteLine($"{step}: banner {(visible ? "shown" : "hidden")}, text \"{text.Text}\"");
        if (shown is null)
        {
            if (visible) failures.Add($"{step}: the error banner is shown with \"{text.Text}\"");
            return;
        }
        if (!visible) failures.Add($"{step}: no error is shown on the page");
        else if (text.Text?.Contains(shown, StringComparison.Ordinal) != true)
            failures.Add($"{step}: the banner reads \"{text.Text}\", expected it to name {shown}");
    }

    private static T Named<T>(Window window, string name) where T : Control =>
        window.GetVisualDescendants().OfType<T>().FirstOrDefault(control => control.Name == name)
        ?? throw new InvalidOperationException($"the Backup page has no {name}");

    // The same task the window's Opened handler started; it loads settings and the database.
    private static Task Initialized(MainWindow window) =>
        (Task)typeof(MainWindow).GetMethod("EnsureInitializedAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(window, null)!;

    private static async Task Settle()
    {
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);
        await Task.Delay(300);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
    }
}
