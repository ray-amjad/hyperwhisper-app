using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HyperWhisper.Data.Entities;
using HyperWhisper.Linux;
using HyperWhisper.PortableApplication.Persistence;
using HyperWhisper.PortableApplication.ViewModels;

// History's Show in Folder, in the real window: shown for a recording that is on disk even when it
// cannot play, hidden when the file is gone or was never kept. gdbus and xdg-open are stand-ins put
// first on PATH, so a click proves what is run and what the user is told when it fails.
static class HistoryShowInFolderRenderTests
{
    public const string ProbeArgument = "--probe-history-show-in-folder";

    public static Task RunAsync() =>
        XvfbProbe.RunAsync(ProbeArgument, "the History Show in Folder probe", "en", "1440x900");

    public static int RunProbe()
    {
        try
        {
            var tools = Directory.CreateDirectory(Path.Combine(Environment.GetEnvironmentVariable("HOME")!, "tools")).FullName;
            WriteTool(tools, "gdbus", "printf '%s\\n' \"$@\" > \"$0.log\"");
            WriteTool(tools, "xdg-open", "exit 3");
            Environment.SetEnvironmentVariable("PATH", $"{tools}:{Environment.GetEnvironmentVariable("PATH")}");

            AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont().SetupWithoutStarting();
            var services = new LinuxDesktopServices();
            Directory.CreateDirectory(services.Paths.ConfigDirectory);
            File.WriteAllText(Path.Combine(services.Paths.ConfigDirectory, "settings.json"),
                """{"selectedModeId":"00000000-0000-0000-0000-000000000001","onboarding.skipped":true,"onboarding.completed":true}""");
            var window = new MainWindow(services);
            var exit = 2;
            using var done = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            Dispatcher.UIThread.Post(async () =>
            {
                try
                {
                    window.Show();
                    await (Task)typeof(MainWindow).GetMethod("EnsureInitializedAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .Invoke(window, null)!;
                    await RunAsync(window, services, tools);
                    exit = 0;
                }
                catch (Exception exception) { Console.Error.WriteLine(exception); }
                finally { done.Cancel(); }
            });
            Dispatcher.UIThread.MainLoop(done.Token);
            return exit;
        }
        catch (Exception exception) { Console.Error.WriteLine(exception); return 2; }
    }

    private static async Task RunAsync(MainWindow window, LinuxDesktopServices services, string tools)
    {
        var folder = Directory.CreateDirectory(Path.Combine(services.Paths.DataDirectory, "a b")).FullName;
        var good = Path.Combine(folder, "good.wav");
        WriteWav(good);
        var broken = Path.Combine(folder, "broken, #1.wav");
        File.WriteAllText(broken, "not audio");

        var repository = new HistoryRepository(new ApplicationDb(services.Paths), services.Paths);
        foreach (var (text, path) in new[] { ("good", good), ("broken", broken), ("gone", Path.Combine(folder, "gone.wav")), ("none", null) })
            await repository.AddAsync(new Transcript
            {
                Text = text, Status = TranscriptStatus.Completed, Date = DateTime.UtcNow, AudioFilePath = path,
            });
        // Two failed rows that never had audio: one whose text leaves the reason out, one whose text is the reason.
        foreach (var text in new[] { "failed", "no network" })
            await repository.AddAsync(new Transcript
            {
                Text = text, Status = TranscriptStatus.Failed, FailedReason = "no network", TranscribedText = "the raw words", Date = DateTime.UtcNow,
            });
        var shell = (ApplicationShellViewModel)window.DataContext!;
        var history = shell.History;
        var lastLoad = DateTime.UtcNow;
        history.Items.CollectionChanged += (_, _) => lastLoad = DateTime.UtcNow;
        shell.Navigate("history");
        await Until(() => history.Items.Count == 6 && Button(window) is not null, "the History page did not load its six rows");
        // The start-up reload and the search box's debounce each reselect the newest row; let them pass.
        await Until(() => DateTime.UtcNow - lastLoad > TimeSpan.FromSeconds(1.5), "the History page kept reloading");

        await Until(() => window.GetVisualDescendants().OfType<ListBox>().Single(list => list.Name == "HistoryList").SelectedItem is { } marked
            && marked == history.Selected, "the shown row is not marked when the page opens");

        // Back and forth, so the button is seen to follow the selection both ways.
        foreach (var (text, shown, band, reason) in new[]
                 {
                     ("good", true, true, false), ("gone", false, true, false), ("broken", true, true, false),
                     ("failed", false, true, true), ("no network", false, false, false),
                     ("none", false, true, false), ("broken", true, true, false),
                 })
        {
            // Through the list, as a click does.
            window.GetVisualDescendants().OfType<ListBox>().Single(list => list.Name == "HistoryList").SelectedItem =
                history.Items.Single(item => item.Text == text);
            await Until(() => history.Selected?.Text == text, $"{text}: the row was not selected");
            await Task.Delay(300);
            var visible = Button(window)!.IsEffectivelyVisible;
            Console.WriteLine($"{text}: button {(visible ? "shown" : "hidden")}, playable {history.IsPlaybackAvailable}");
            Check(history.Selected?.Text == text, $"{text}: a reload moved the selection to {history.Selected?.Text}");
            Check(visible == shown, $"{text}: the button is {(visible ? "shown" : "hidden")}");
            Check(Visible(window, "HistoryPlaybackBand") == band, $"{text}: the band is {(band ? "hidden" : "shown")}");
            Check(Visible(window, "HistoryFailureReason") == reason, $"{text}: the failure reason is {(reason ? "hidden" : "shown")}");
            if (text == "no network")
            {
                // The original text leaves the reason out, so the band comes, and goes again with the processed text.
                history.ShowRawTranscript = true;
                await Until(() => Visible(window, "HistoryFailureReason"), "Show Original did not bring the failure reason");
                history.ShowRawTranscript = false;
                await Until(() => !Visible(window, "HistoryPlaybackBand"), "the band stayed after Show Original was turned off");
            }
            if (text == "broken") Check(!history.IsPlaybackAvailable, "the broken recording is playable, so the row proves nothing");
        }
        Check(Button(window)!.GetVisualDescendants().OfType<TextBlock>().Any(block => block.Text == "Show in Folder"), "the label is not Show in Folder");

        await CheckTrimmedAndEditAsync(window, history, folder, broken);

        var log = Path.Combine(tools, "gdbus.log");
        Click(window);
        await Until(() => File.Exists(log) && File.ReadAllText(log).EndsWith("''\n", StringComparison.Ordinal), "the click did not call gdbus");
        Check(File.ReadAllText(log).Contains("/a%20b/broken%2C%20%231.wav']", StringComparison.Ordinal), $"gdbus got {File.ReadAllText(log)}");
        await Task.Delay(300);
        // A machine without PulseAudio has its own toast up here, so only this button's two are ruled out.
        Check(ToastText(window) is not { } toast || !(toast.StartsWith("Unable to open the recordings folder.", StringComparison.Ordinal) || toast == "Audio file not available"),
            $"a click that worked showed \"{ToastText(window)}\"");

        WriteTool(tools, "gdbus", "exit 1");
        Click(window);
        await Until(() => ToastText(window) == $"Unable to open the recordings folder. {folder}", "no toast when nothing could open the folder");

        File.Delete(broken);
        Click(window);
        await Until(() => ToastText(window) == "Audio file not available", "no toast for a file deleted while selected");
    }

    /// <summary>The switch between the original and the trimmed sound, and Edit, through the real controls.</summary>
    private static async Task CheckTrimmedAndEditAsync(MainWindow window, HistoryViewModel history, string folder, string selectAfter)
    {
        var list = window.GetVisualDescendants().OfType<ListBox>().Single(item => item.Name == "HistoryList");
        Check(!Visible(window, "HistoryTrimmedAudio"), "the switch shows for a recording without a trimmed copy");
        var row = history.Items.Single(item => item.Text == "good");
        row.TrimmedAudioFilePath = Path.Combine(folder, "trimmed.wav");
        WriteWav(row.TrimmedAudioFilePath);
        list.SelectedItem = row;
        await Until(() => Visible(window, "HistoryTrimmedAudio") && history.IsPlaybackAvailable, "the switch did not show for a trimmed copy");
        var trimmed = window.GetVisualDescendants().OfType<CheckBox>().Single(item => item.Name == "HistoryPlayTrimmed");
        Check(trimmed.IsChecked == true && history.PlaybackPath == row.TrimmedAudioFilePath, "the trimmed sound is not first");
        trimmed.IsChecked = false;
        Check(history.PlaybackPath == row.AudioFilePath && history.IsPlaybackAvailable, "the switch did not load the original");

        var edit = window.GetVisualDescendants().OfType<Button>().Single(item => item.Name == "HistoryEditButton");
        var editor = window.GetVisualDescendants().OfType<TextBox>().Single(item => item.Name == "HistoryEditText");
        Check(edit.IsEffectivelyVisible && !editor.IsEffectivelyVisible, "Edit is hidden, or the editor is open before it");
        edit.RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        await Until(() => editor is { IsEffectivelyVisible: true, Text: "good" } && !Visible(window, "HistoryDetailText"), "Edit did not open the text");
        Check(edit.GetVisualDescendants().OfType<TextBlock>().Any(block => block is { Text: "Done", IsEffectivelyVisible: true }), "the button does not read Done");
        editor.Text = "good, corrected";
        edit.RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        await Until(() => !history.IsEditing, "Done did not save");
        await Until(() => list.SelectedItem is Transcript { Text: "good, corrected" } && history.Selected?.Text == "good, corrected",
            "the corrected row is not the selected one");

        // The page moves to another row by itself, as Retry With does: the mark in the list goes with it.
        var other = history.Items.Single(item => item.Text == "none");
        history.UpdateSelection([other]);
        await Until(() => list.SelectedItem == other && history.Selected == other, "the list still marks the row that was clicked");
        // So does the end of a retry, which loads the rows again: the list drops its mark, the page shows the newest row.
        await history.RefreshAsync();
        await Until(() => history.Selected == history.Items[0] && list.SelectedItem == history.Selected, "the shown row is not marked after a reload");

        list.SelectedItem = history.Items.Single(item => item.AudioFilePath == selectAfter);
        await Until(() => history.Selected?.AudioFilePath == selectAfter, "the broken row was not selected again");
    }

    private static Button? Button(Window window) =>
        window.GetVisualDescendants().OfType<Button>().FirstOrDefault(button => button.Name == "HistoryShowInFolderButton");

    private static bool Visible(Window window, string name) =>
        window.GetVisualDescendants().OfType<Control>().Single(control => control.Name == name).IsEffectivelyVisible;

    private static void Click(Window window) =>
        Button(window)!.RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));

    private static string? ToastText(MainWindow window) =>
        ((Window?)typeof(MainWindow).GetField("_errorToast", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window))?
            .GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(block => block.Name == "ToastMessage")?.Text;

    private static async Task Until(Func<bool> done, string failure)
    {
        for (var waited = 0; waited < 10_000; waited += 100)
        {
            if (done()) return;
            await Task.Delay(100);
        }
        throw new InvalidOperationException(failure);
    }

    private static void Check(bool condition, string failure)
    {
        if (!condition) throw new InvalidOperationException(failure);
    }

    private static void WriteTool(string folder, string name, string body)
    {
        var path = Path.Combine(folder, name);
        File.WriteAllText(path, $"#!/bin/sh\n{body}\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    /// <summary>One second of 16 kHz mono silence.</summary>
    private static void WriteWav(string path)
    {
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write("RIFF"u8); writer.Write(36 + 32000); writer.Write("WAVEfmt "u8);
        writer.Write(16); writer.Write((short)1); writer.Write((short)1); writer.Write(16000); writer.Write(32000);
        writer.Write((short)2); writer.Write((short)16);
        writer.Write("data"u8); writer.Write(32000); writer.Write(new byte[32000]);
    }
}
