using System.Diagnostics;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using HyperWhisper.FileTranscription;
using HyperWhisper.Linux;
using HyperWhisper.ModelManagement;
using HyperWhisper.PortableApplication.ViewModels;
using HyperWhisper.SharedCore;

/// <summary>Opened files against the real MainWindow (#656): they wait for the start-up, onboarding, an
/// open file picker and a dictation, each failure is shown before the next file starts, and the file
/// box keeps what the user typed. The sandbox has no credential, so every file ends as an error.</summary>
static class OpenedFilesWindowTests
{
    public const string ProbeArgument = "--probe-opened-files";
    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;

    public static Task RunAsync() => XvfbProbe.RunAsync(ProbeArgument, "the opened-files window probe", "en", "1440x900");

    public static int RunProbe()
    {
        try
        {
            AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont().SetupWithoutStarting();
            var window = new MainWindow(new LinuxDesktopServices());
            var queue = new LinuxOpenedFileQueue(action => Dispatcher.UIThread.Post(action), TimeSpan.FromMilliseconds(50), Console.Error.WriteLine);
            queue.Add(["/nowhere/first.wav", "/nowhere/second.mp3"]);
            var exit = 2;
            using var done = new CancellationTokenSource(TimeSpan.FromSeconds(55));
            Dispatcher.UIThread.Post(async () =>
            {
                try { await Run(window, queue); exit = 0; }
                catch (Exception exception) { Console.Error.WriteLine(exception); exit = 1; }
                finally { done.Cancel(); }
            });
            Dispatcher.UIThread.MainLoop(done.Token);
            return exit;
        }
        catch (Exception exception) { Console.Error.WriteLine(exception); return 2; }
    }

    private static async Task Run(MainWindow window, LinuxOpenedFileQueue queue)
    {
        var shell = (ApplicationShellViewModel)window.DataContext!;
        var recording = shell.Recording!;
        var imports = 0;
        recording.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(recording.IsImporting) && recording.IsImporting) imports++; };
        recording.FilePath = "/typed/by the user.wav";
        async Task Waits(string why)
        {
            await Task.Delay(400);
            Check(imports == 0 && queue.PendingCount == 2, $"a file started {why}");
        }

        window.TranscribeOpenedFiles(queue, () => false);
        await Waits("before the window was shown");
        window.Show();
        await Until(() => Field(window, "_onboarding") is LinuxOnboardingViewModel { IsVisible: true }
            && Field(window, "_startup") is LinuxWindowStartupGate { Succeeded: true }, "the start-up did not reach onboarding");
        await Waits("during onboarding");

        var picked = new TaskCompletionSource();
        Func<Task> pick = () => picked.Task;
        var picking = (Task)typeof(MainWindow).GetMethod("WhilePickingAudioFileAsync", Hidden)!.Invoke(window, [pick])!;
        await ((LinuxOnboardingViewModel)Field(window, "_onboarding")!).SkipAsync();
        await Waits("while the file picker was open");
        var session = Field(window, "_recordingSession")!;
        session.GetType().GetField("_finishing", Hidden)!.SetValue(session, true);
        picked.SetResult();
        await picking;
        await Waits("during a dictation");
        session.GetType().GetField("_finishing", Hidden)!.SetValue(session, false);

        await Until(() => imports == 1 && recording.HasError, "the first file did not start once the app was free");
        Avalonia.Controls.Window? Toast() => (Avalonia.Controls.Window?)Field(window, "_errorToast");
        await Until(() => Toast() is { IsVisible: true }, "the first file's error was not shown");
        Check(queue.PendingCount == 1 && imports == 1, "the second file cleared the first one's error");
        Toast()!.Hide();
        await Until(() => imports == 2 && queue.PendingCount == 0, "the second file did not follow");
        Check(recording.FilePath == "/typed/by the user.wav", $"the file box reads '{recording.FilePath}'");

        // Closing: the file it cuts off is told, then what never started, and not the one whose error
        // was shown. The app promises no more files.
        await Until(() => Toast() is { IsVisible: true }, "the second file's error was not shown");
        Toast()!.Hide();

        // A file that is done brings up History, but not away from a word that is being edited.
        void FileDone() => typeof(MainWindow).GetMethod("OnFileTranscribed", Hidden)!.Invoke(window, [null, EventArgs.Empty]);
        var editing = typeof(MainWindow).GetField("_vocabularyEditingItem", Hidden)!;
        shell.Navigate("home");
        editing.SetValue(window, new HyperWhisper.Data.Entities.VocabularyItem { Word = "word" });
        FileDone();
        Check(shell.CurrentPage == shell.Home, "a finished file took the user away from an edit");
        editing.SetValue(window, null);
        FileDone();
        Check(shell.CurrentPage == shell.History, "a finished file did not bring up History");
        var endless = new EndlessFile();
        recording.GetType().GetField("_filePreflight", Hidden)!.SetValue(recording, new PortableFileTranscriptionPreflight(endless, endless, endless));
        queue.Add(["/nowhere/third.wav", "/nowhere/fourth.wav"]);
        Toast()!.Hide();
        await Until(() => endless.Entered && queue.PendingCount == 1, "the third file did not start");

        // The file runs, so another one asks first. Enter and Escape keep the running file.
        await Until(() => Field(window, "_fileProgress") is Avalonia.Controls.Window { IsVisible: true }, "no progress window for a running file");
        async Task<bool> Asked(Action<Avalonia.Controls.Window> answer)
        {
            var asking = (Task<bool>)typeof(MainWindow).GetMethod("ConfirmReplaceFileJobAsync", Hidden)!.Invoke(window, null)!;
            await Until(() => window.OwnedWindows.OfType<ConfirmWindow>().Any(item => item.IsVisible), "the question did not open");
            answer(window.OwnedWindows.OfType<ConfirmWindow>().Single());
            return await asking.WaitAsync(TimeSpan.FromSeconds(5));
        }
        static void Press(Avalonia.Controls.Window question, Key key) =>
            question.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key });
        Check(!await Asked(question =>
        {
            Press(question, Key.Enter);
            Check(question.IsVisible, "Enter answered the question");
            Press(question, Key.Escape);
        }), "Escape replaced the running file");
        Check(await Asked(question => question.GetLogicalDescendants().OfType<Button>().Single(item => item.Name == "ConfirmYesButton")
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent))), "Cancel and Start did not replace the running file");
        Check(queue.PendingCount == 1 && endless.Entered, "the question itself touched the files");
        var (stderr, told) = (Console.Error, new StringWriter());
        Console.SetError(told);
        try { window.Quit(); }
        finally { Console.SetError(stderr); }
        Check(told.ToString().Contains("did not transcribe 2 opened file(s): third.wav, fourth.wav\n"), $"the quit told: {told}");
        Check(queue.PendingCount == 0 && !queue.Add(["/nowhere/fifth.wav"]), "the closing window still takes files");
        Check(imports == 3, "a file started while the window closed");
    }

    /// <summary>A file whose import goes on until it is cancelled.</summary>
    private sealed class EndlessFile : IFileAudioMetadataSource, ILocalFileTranscriptionReadiness, ICloudCredentialSource
    {
        public bool Entered { get; private set; }
        public async ValueTask<FileAudioMetadata?> ReadAsync(string path, CancellationToken cancellationToken = default)
        {
            Entered = true;
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return null;
        }
        public ValueTask<bool> IsBackendAvailableAsync(LocalTranscriptionEngine engine, CancellationToken cancellationToken = default) => new(true);
        public ValueTask<bool> IsModelInstalledAsync(ManagedModel model, CancellationToken cancellationToken = default) => new(true);
        public ValueTask<CloudCredential?> GetCredentialAsync(CloudTranscriptionProvider provider, CancellationToken cancellationToken) =>
            new(new CloudCredential(ApiKey: "test", LicenseKey: "test", DeviceId: "test"));
    }

    private static object? Field(object target, string name) => target.GetType().GetField(name, Hidden)!.GetValue(target);

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static async Task Until(Func<bool> condition, string message)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(20)) throw new TimeoutException(message);
            await Task.Delay(25);
        }
    }
}
