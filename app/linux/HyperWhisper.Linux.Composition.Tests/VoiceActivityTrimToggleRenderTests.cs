using System.Reflection;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HyperWhisper.Linux;
using HyperWhisper.PortableApplication.Audio;
using HyperWhisper.PortableApplication.ViewModels;

// Settings -> Sound's "Remove silence before transcription" switch (macOS's enableVAD card). The
// switch writes audio.enableVoiceActivityTrimming through the 500 ms auto-save, and the services'
// batch preprocessor reads the saved file on every transcription. This builds the real MainWindow
// with the real LinuxDesktopServices, flips the real CheckBox, and asks the same AudioPreprocessor
// the transcription path uses what it would do with a recording: off must skip the trimmer
// ("vad.disabled"), on must run it again. A 1 s recording keeps the run on the trimmer's own
// short-audio path, so the Silero model never has to load.
static class VoiceActivityTrimToggleRenderTests
{
    public const string ProbeArgument = "--probe-voice-activity-trim-toggle";

    public static Task RunAsync() =>
        XvfbProbe.RunAsync(ProbeArgument, "the Sound page silence-trim switch probe", "en", "1440x900");

    /// <summary>The child half. Exit 0 only if the switch decides what the next transcription does.</summary>
    public static int RunProbe()
    {
        try
        {
            AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont().SetupWithoutStarting();
            var services = new LinuxDesktopServices();
            var settingsPath = Path.Combine(services.Paths.ConfigDirectory, "settings.json");
            // A profile that has finished onboarding and has never touched the switch.
            Directory.CreateDirectory(services.Paths.ConfigDirectory);
            File.WriteAllText(settingsPath, """{"selectedModeId":"00000000-0000-0000-0000-000000000001","onboarding.skipped":true,"onboarding.completed":true}""");
            var recording = WriteSilentWave(Path.Combine(services.Paths.ConfigDirectory, "probe-recording.wav"), seconds: 1);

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
                    shell.Navigate("sound");
                    await Settle();
                    var toggle = Named<CheckBox>(window, "SettingsVoiceActivityTrimming");

                    // Default on, as macOS registers enableVAD = true.
                    if (toggle.IsChecked != true) failures.Add($"the switch opens {toggle.IsChecked}, expected on");
                    await Expect("default", services, recording, settingsPath, saved: null, trimmerRuns: true, failures);

                    toggle.IsChecked = false;
                    await Settle();
                    if (shell.Settings.EnableVoiceActivityTrimming) failures.Add("switching off left the view model on");
                    await Expect("switched off", services, recording, settingsPath, saved: false, trimmerRuns: false, failures);

                    toggle.IsChecked = true;
                    await Settle();
                    await Expect("switched back on", services, recording, settingsPath, saved: true, trimmerRuns: true, failures);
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

    private static async Task Expect(string step, LinuxDesktopServices services, string recording, string settingsPath,
        bool? saved, bool trimmerRuns, List<string> failures)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(settingsPath));
        bool? stored = document.RootElement.TryGetProperty("audio.enableVoiceActivityTrimming", out var value)
            ? value.GetBoolean() : null;
        var result = await services.AudioPreprocessor.PreprocessAsync(recording);
        Console.WriteLine($"{step}: settings.json {stored?.ToString() ?? "<absent>"}, preprocessor {result.Reason}");
        if (saved is not null && stored != saved) failures.Add($"{step}: settings.json holds {stored?.ToString() ?? "<absent>"}, expected {saved}");
        if (trimmerRuns && result.Reason == "vad.disabled") failures.Add($"{step}: the trimmer was skipped");
        if (!trimmerRuns && result.Reason != "vad.disabled") failures.Add($"{step}: the trimmer ran ({result.Reason})");
        if (result.TranscriptionPath != recording) failures.Add($"{step}: the transcription path moved to {result.TranscriptionPath}");
    }

    private static string WriteSilentWave(string path, int seconds)
    {
        var samples = 16000L * seconds;
        using var stream = File.Create(path);
        CanonicalPcmWave.WriteHeader(stream, new WavePcmInfo(16000, 1, 16, samples * 2), samples * 2);
        stream.Position = CanonicalPcmWave.HeaderSize;
        stream.Write(new byte[samples * 2]);
        return path;
    }

    private static T Named<T>(Window window, string name) where T : Control =>
        window.GetVisualDescendants().OfType<T>().FirstOrDefault(control => control.Name == name && control.IsEffectivelyVisible)
        ?? throw new InvalidOperationException($"Sound shows no {name}");

    // The same task the window's Opened handler started; it loads settings and arms the auto-save.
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
