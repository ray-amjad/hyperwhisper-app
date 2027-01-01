using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HyperWhisper.Linux;
using HyperWhisper.Linux.Platform.Desktop;
using HyperWhisper.PortableApplication.ViewModels;

// Issue #2934. Save() holds back only a refused shortcut set, so the window must hold back only the
// shortcuts too: everything saved next to them is applied, and the last working set stays live. This
// builds the real MainWindow under the real App, waits for the real auto-save, and reads the
// autostart file, the keep-warm service and the interaction configuration while a set is refused.
static class ShortcutRefusalRenderTests
{
    public const string ProbeArgument = "--probe-shortcut-refusal";

    public static Task RunAsync() =>
        XvfbProbe.RunAsync(ProbeArgument, "the #2934 refused shortcut probe", "en", "1440x900");

    /// <summary>The child half. Exit 0 only if a refused shortcut set holds back nothing else.</summary>
    public static int RunProbe()
    {
        try
        {
            AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont().SetupWithoutStarting();
            var services = new LinuxDesktopServices();
            // A profile that has finished onboarding, so the window opens on Home with no wizard.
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
                    await (Task)typeof(MainWindow).GetMethod("EnsureInitializedAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .Invoke(window, null)!;
                    await Settle();
                    await Run(window, services, failures);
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

    private static async Task Run(MainWindow window, LinuxDesktopServices services, List<string> failures)
    {
        var shell = (ApplicationShellViewModel)window.DataContext!;
        var settings = shell.Settings;
        var interaction = Private<LinuxInteractionCoordinator>(window, "_interaction");
        var autostartFile = Path.Combine(
            Path.GetDirectoryName(services.Paths.ConfigDirectory)!, "autostart", "hyperwhisper.desktop");
        var working = Private<LinuxInteractionConfiguration>(interaction, "_configuration");
        if (!Private<bool>(interaction, "_started") || shell.Home.HasShortcutConflicts)
            throw new InvalidOperationException($"the default shortcuts did not register: {shell.Home.ShortcutConflictMessage}");
        shell.Navigate("settings");
        await Settle();
        var autostart = window.GetVisualDescendants().OfType<CheckBox>().First(box => box.Name == "SettingsAutostart");

        var refusals = new (string Name, string Code, Action Break)[]
        {
            // Settings -> Shortcuts -> "Custom shortcut", before a chord is recorded.
            ("custom push-to-talk with no chord", "settings.shortcut_invalid", () => settings.PushToTalkMode = "CustomShortcut"),
            // The recorder cannot write this; an imported backup can.
            ("a toggle chord that does not parse", "settings.shortcut_modifiers_invalid", () => settings.ToggleShortcutModifiers = "Fn"),
        };
        foreach (var (name, code, breakShortcuts) in refusals)
        {
            breakShortcuts();
            await Settle();
            foreach (var on in new[] { true, false })
            {
                var delay = on ? 20 : 30;
                autostart.IsChecked = on;
                settings.KeepMicrophoneWarm = on;
                settings.PushToTalkDoublePressLock = on;
                settings.ClipboardRestoreDelaySeconds = delay;
                await Settle();
                var step = $"{name}, switches {(on ? "on" : "off")}";
                var live = Private<LinuxInteractionConfiguration>(interaction, "_configuration");
                Expect($"{step}: autostart file", File.Exists(autostartFile), on, failures);
                Expect($"{step}: keep-warm", Private<bool>(services.MicrophoneKeepWarm, "_enabled"), on, failures);
                Expect($"{step}: live shortcuts, with the saved delay and double-press lock", live, working with
                {
                    ClipboardRestoreDelay = TimeSpan.FromSeconds(delay),
                    PushToTalk = working.PushToTalk with { DoublePressLock = on },
                }, failures);
                Expect($"{step}: still registered", Private<bool>(interaction, "_started"), true, failures);
                Expect($"{step}: footer error", settings.Status.ErrorCode, code, failures);
                Expect($"{step}: conflict banner", shell.Home.HasShortcutConflicts, true, failures);
            }
            settings.ResetShortcuts();
            await Settle();
            Expect($"{name}, fixed: footer error", settings.Status.ErrorCode, null, failures);
            Expect($"{name}, fixed: conflict banner", shell.Home.HasShortcutConflicts, false, failures);
        }

        settings.PushToTalkMode = "CustomShortcut";
        settings.PushToTalkShortcutModifiers = "Control, Shift";
        await Settle();
        var pushToTalk = Private<LinuxInteractionConfiguration>(interaction, "_configuration").PushToTalk;
        Expect("modifier-only push-to-talk reached the monitor", pushToTalk.CustomShortcut is { IsModifierOnly: true }, true, failures);
    }

    private static void Expect<T>(string label, T actual, T expected, List<string> failures)
    {
        Console.WriteLine($"{label}: {actual}");
        if (!EqualityComparer<T>.Default.Equals(actual, expected)) failures.Add($"{label} is {actual}, expected {expected}");
    }

    private static T Private<T>(object owner, string field) =>
        (T)owner.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!;

    // Past the 500 ms auto-save.
    private static async Task Settle()
    {
        await Task.Delay(900);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
    }
}
