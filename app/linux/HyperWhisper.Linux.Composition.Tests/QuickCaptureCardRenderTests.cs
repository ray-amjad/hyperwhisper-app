using System.Reflection;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HyperWhisper.Linux;
using HyperWhisper.PortableApplication.ViewModels;

// Settings -> Shortcuts' Quick Capture card (macOS quickCaptureCard, Windows #3157). This builds the
// real MainWindow with the real LinuxDesktopServices under Xvfb and drives the real controls: the
// switch opens off with its rows hidden; turning it on shows the recorder, the mode picker ("Selected
// mode" first, then every Mode) and the default folder resolved from user-dirs.dirs; a recorded chord,
// a pinned mode and the switch reach settings.json through the 500 ms auto-save; and a chord another
// action owns is refused on the row.
static class QuickCaptureCardRenderTests
{
    public const string ProbeArgument = "--probe-quick-capture-card";

    public static Task RunAsync() =>
        XvfbProbe.RunAsync(ProbeArgument, "the Shortcuts page Quick Capture card probe", "en", "1440x900");

    public static int RunProbe()
    {
        try
        {
            AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont().SetupWithoutStarting();
            var home = Environment.GetEnvironmentVariable("HOME")!;
            // A localized Documents folder, as xdg-user-dirs-update writes it on a German desktop.
            Directory.CreateDirectory(Path.Combine(home, ".config"));
            File.WriteAllText(Path.Combine(home, ".config", "user-dirs.dirs"), "XDG_DOCUMENTS_DIR=\"$HOME/Dokumente\"\n");
            var expectedFolder = Path.Combine(home, "Dokumente", "HyperWhisper", "Quick Capture");

            var services = new LinuxDesktopServices();
            var settingsPath = Path.Combine(services.Paths.ConfigDirectory, "settings.json");
            Directory.CreateDirectory(services.Paths.ConfigDirectory);
            File.WriteAllText(settingsPath, """{"onboarding.skipped":true,"onboarding.completed":true}""");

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
                    var shell = (ApplicationShellViewModel)window.DataContext!;
                    // The window's own navigation, as a sidebar click: it fills the page's recorders and pickers.
                    typeof(MainWindow).GetMethod("GoTo", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .Invoke(window, ["shortcuts"]);
                    await Settle();

                    var enable = Named<CheckBox>(window, "SettingsQuickCaptureEnabled");
                    if (enable.IsChecked != false) failures.Add($"the switch opens {enable.IsChecked}, expected off");
                    if (Find<StackPanel>(window, "QuickCaptureDetails") is not { IsEffectivelyVisible: false })
                        failures.Add("the Quick Capture rows show while it is off");

                    enable.IsChecked = true;
                    await Settle();
                    var key = Named<TextBox>(window, "SettingsQuickCaptureKey");
                    if (!string.IsNullOrEmpty(key.Text)) failures.Add($"the recorder opens with '{key.Text}', but Quick Capture has no default chord");
                    var modes = Named<ComboBox>(window, "SettingsQuickCaptureMode");
                    var items = modes.Items.OfType<ComboBoxItem>().ToList();
                    if (items.FirstOrDefault()?.Content as string != "Selected mode" || items[0].Tag as string != string.Empty)
                        failures.Add($"the mode picker starts with '{items.FirstOrDefault()?.Content}', not Selected mode");
                    if (items.Count != shell.Modes.Items.Count + 1) failures.Add($"the mode picker lists {items.Count - 1} modes, expected {shell.Modes.Items.Count}");
                    if (modes.SelectedIndex != 0) failures.Add($"the mode picker opens at {modes.SelectedIndex}, not Selected mode");
                    var folder = Named<TextBlock>(window, "SettingsQuickCaptureFolder");
                    if (folder.Text != expectedFolder) failures.Add($"the folder reads '{folder.Text}', expected '{expectedFolder}'");
                    _ = Named<Button>(window, "SettingsChooseQuickCaptureFolder");
                    _ = Named<Button>(window, "SettingsOpenQuickCaptureFolder");

                    // Record Ctrl+Alt+Q into the real recorder.
                    key.Focus();
                    key.RaiseEvent(new KeyEventArgs
                    {
                        RoutedEvent = InputElement.KeyDownEvent, Key = Key.Q, KeyModifiers = KeyModifiers.Control | KeyModifiers.Alt,
                    });
                    if (items.Count > 1) modes.SelectedIndex = 1;
                    await Settle();
                    if (key.Text != "Ctrl+Alt+Q") failures.Add($"the recorder shows '{key.Text}' after Ctrl+Alt+Q");

                    using (var document = JsonDocument.Parse(File.ReadAllText(settingsPath)))
                    {
                        var root = document.RootElement;
                        string? Read(string name) => root.TryGetProperty(name, out var value) ? value.ToString() : null;
                        Console.WriteLine($"settings.json: enabled {Read("quickCaptureEnabled")}, chord {Read("quickCaptureShortcutModifiers")}+{Read("quickCaptureShortcutKey")}, mode {Read("quickCaptureModeId")}");
                        if (Read("quickCaptureEnabled") != "True") failures.Add("quickCaptureEnabled was not saved as true");
                        if (Read("quickCaptureShortcutKey") != "Q" || Read("quickCaptureShortcutModifiers") != "Control, Alt")
                            failures.Add("the recorded chord was not saved");
                        var expectedMode = items.Count > 1 ? items[1].Tag as string : string.Empty;
                        if (Read("quickCaptureModeId") != expectedMode) failures.Add($"the pinned mode saved as '{Read("quickCaptureModeId")}', expected '{expectedMode}'");
                    }

                    // The toggle's own chord (Ctrl+Alt, modifier-only) is refused on this row and names the owner.
                    key.RaiseEvent(new KeyEventArgs
                    {
                        RoutedEvent = InputElement.KeyDownEvent, Key = Key.LeftAlt, KeyModifiers = KeyModifiers.Control,
                    });
                    await Settle();
                    var error = Named<TextBlock>(window, "SettingsQuickCaptureKeyError");
                    if (string.IsNullOrEmpty(error.Text)) failures.Add("a chord the toggle owns was accepted for Quick Capture");
                    if (shell.Settings.QuickCaptureShortcutKey != "Q") failures.Add("a refused chord replaced the saved one");

                    // Off, Quick Capture claims no chord: another recorder may take Ctrl+Alt+Q. Turning it
                    // back on then flags the clash on the Quick Capture row.
                    enable.IsChecked = false;
                    await Settle();
                    var changeMode = Named<TextBox>(window, "SettingsChangeModeKey");
                    changeMode.Focus();
                    changeMode.RaiseEvent(new KeyEventArgs
                    {
                        RoutedEvent = InputElement.KeyDownEvent, Key = Key.Q, KeyModifiers = KeyModifiers.Control | KeyModifiers.Alt,
                    });
                    await Settle();
                    if (Find<TextBlock>(window, "SettingsChangeModeKeyError") is { Text.Length: > 0 } blocked)
                        failures.Add($"a disabled Quick Capture's chord blocked Change mode: '{blocked.Text}'");
                    if (shell.Settings.ChangeModeShortcutKey != "Q" || shell.Settings.ChangeModeShortcutModifiers != "Control, Alt")
                        failures.Add($"Change mode did not take Ctrl+Alt+Q while Quick Capture was off ({shell.Settings.ChangeModeShortcutModifiers}+{shell.Settings.ChangeModeShortcutKey})");
                    enable.IsChecked = true;
                    await Settle();
                    if (Find<TextBlock>(window, "SettingsQuickCaptureKeyError") is not { Text.Length: > 0 })
                        failures.Add("turning Quick Capture on over Change mode's chord flagged no clash");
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

    private static T? Find<T>(Window window, string name) where T : Control =>
        window.GetVisualDescendants().OfType<T>().FirstOrDefault(control => control.Name == name);

    private static T Named<T>(Window window, string name) where T : Control =>
        window.GetVisualDescendants().OfType<T>().FirstOrDefault(control => control.Name == name && control.IsEffectivelyVisible)
        ?? throw new InvalidOperationException($"Shortcuts shows no {name}");

    private static Task Initialized(MainWindow window) =>
        (Task)typeof(MainWindow).GetMethod("EnsureInitializedAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(window, null)!;

    private static async Task Settle()
    {
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);
        await Task.Delay(1200);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
    }
}
