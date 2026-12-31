using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HyperWhisper.Data.Entities;
using HyperWhisper.FileTranscription;
using HyperWhisper.Linux;
using HyperWhisper.Linux.Localization;
using HyperWhisper.Linux.Overlay;
using HyperWhisper.PortableApplication.ViewModels;

// A file the app cannot import names the cause the way the macOS alerts do. It used to be one fixed
// English sentence per code, with no size, limit, provider, format list or file name.
static class FileFailureTextTests
{
    public const string ProbeArgument = "--probe-file-failure-toast";
    private const long MiB = 1024 * 1024;

    private static readonly Mode OpenAi = new() { Name = "Cloud", ProviderType = "cloud", CloudProvider = "openai" };
    private static readonly Mode Whisper = new() { Name = "Local", ProviderType = "local", LocalEngine = "whisper", ModelType = "base" };

    public static Task EachCauseHasItsOwnText()
    {
        using var text = new AvaloniaLocalizationBridge(CultureInfo.GetCultureInfo("en"));
        void Expect(string code, string path, Mode mode, FileTranscriptionFailureFacts? facts, string title, string? message)
        {
            var actual = LinuxFileFailureText.Describe(new(code, path, mode, facts), text);
            if (actual != new FileInputFailureText(title, message))
                throw new InvalidOperationException($"{code} for {path} reads {actual}, expected \"{title}\" / \"{message}\"");
        }

        var root = Directory.CreateTempSubdirectory("hw-file-failure-").FullName;
        var locked = Path.Combine(root, "locked");
        var secret = Path.Combine(root, "secret.wav");
        try
        {
            var good = Path.Combine(root, "good.wav");
            File.WriteAllBytes(good, [1, 2, 3]);

            const string generic = "Transcription Error";
            Expect("file_preflight.file_too_large", good, OpenAi, new(25 * MiB + 1, 25 * MiB), "File Too Large",
                "The selected file (25.1 MB) exceeds the 25 MB limit for OpenAI.");
            Expect("file_preflight.file_too_large", good, new() { ProviderType = "cloud", CloudProvider = null }, new(200 * MiB, 128 * MiB),
                "File Too Large", "The selected file (200 MB) exceeds the 128 MB limit for HyperWhisper Cloud.");
            Expect("audio_normalization.invalid_size", good, Whisper, new(1536 * MiB, 1024 * MiB), "File Too Large",
                "The selected file (1.5 GB) exceeds the 1 GB limit for Whisper.");
            // The same code when the file is NOT over the limit: a size sentence would be false.
            Expect("audio_import.invalid_size", good, OpenAi, new(MaximumBytes: 25 * MiB), generic, null);
            Expect("file_preflight.format_unsupported", "/x/notes.txt", OpenAi, new(SupportedExtensions: ["wav", "mp3"]), "Unsupported Format",
                ".TXT files are not supported by OpenAI. Supported formats: .mp3, .wav");
            // An accepted container with unaccepted audio, and a file with no extension, keep the default message.
            Expect("file_preflight.format_unsupported", good, OpenAi, null, "Unsupported Format", null);
            Expect("file_preflight.format_unsupported", "/x/notes", OpenAi, new(SupportedExtensions: ["wav"]), "Unsupported Format", null);
            Expect("file_preflight.file_empty", good, OpenAi, null, generic, "The file “good.wav” is empty. It has no audio to transcribe.");
            foreach (var code in (string[])["audio_normalization.ffmpeg_failed", "file_preflight.duration_invalid"])
                Expect(code, good, Whisper, null, generic,
                    "The file “good.wav” is not valid audio. It may be damaged, or in a format HyperWhisper cannot decode.");
            Expect("audio_normalization.no_audio_track", "/x/clip.mp4", Whisper, null, generic,
                "This video file doesn't contain an audio track. Please select a video with audio or an audio file.");
            Expect("file_preflight.duration_too_long", good, OpenAi, new(MaximumDuration: TimeSpan.FromMinutes(10)), generic,
                "OpenAI supports audio up to 10 minutes.");
            Expect("file_preflight.model_not_installed", good, Whisper, null, generic,
                $"Model '{HyperWhisper.ModelManagement.PortableModelCatalog.Whisper.First(model => model.Id == "base").DisplayName}' not downloaded");

            // The app's converted copy was rejected: nothing about the user's own file may be blamed.
            foreach (var code in (string[])["file_preflight.file_too_large", "file_preflight.file_empty",
                         "file_preflight.file_not_found", "file_preflight.duration_invalid", "file_preflight.format_unsupported"])
                if (LinuxFileFailureText.Describe(new(code, good, OpenAi, null, Converted: true), text)
                    != new FileInputFailureText(generic, null))
                    throw new InvalidOperationException($"{code} on the converted copy blamed the user's file");

            // Reading failed: the file system says why.
            Expect("file_preflight.file_not_found", Path.Combine(root, "gone.wav"), OpenAi, null, generic, "File not found");
            Expect("file_preflight.file_not_found", root, OpenAi, null, generic, "Cannot read the selected file.");
            Expect("file_preflight.file_unreadable", good, OpenAi, null, generic, "Cannot read the selected file.");
            foreach (var code in (string[])["audio_import.failed", "audio_normalization.io_failed", "audio_import.permissions"])
                Expect(code, good, OpenAi, null, generic, "Failed to copy file to recordings folder.");
            Directory.CreateDirectory(locked);
            var inside = Path.Combine(locked, "inside.wav");
            File.WriteAllBytes(inside, [1]);
            File.WriteAllBytes(secret, [1]);
            // Root reads everything, so the two refusals do not exist for it.
            if (Environment.UserName != "root")
            {
                File.SetUnixFileMode(secret, UnixFileMode.None);
                File.SetUnixFileMode(locked, UnixFileMode.None);
                Expect("file_preflight.file_unreadable", secret, OpenAi, null, generic,
                    "HyperWhisper can't read the file “secret.wav”. Check the file's permissions.");
                // File.Exists says false for this one, so it arrives as "not found".
                Expect("file_preflight.file_not_found", inside, OpenAi, null, generic,
                    "HyperWhisper can't open a folder that holds the file “inside.wav”. Check that folder's permissions.");
            }

            // Not about the file: a missing FFmpeg must never read as a damaged file, and a cancel is no error.
            foreach (var code in (string[])["audio_normalization.ffmpeg_unavailable", "audio_import.cancelled", "file_preflight.cancelled",
                         "file_preflight.credential_missing", "file_preflight.backend_unavailable", "audio_import.source_changed"])
                if (LinuxFileFailureText.Describe(new(code, good, OpenAi, null), text) is { } worded)
                    throw new InvalidOperationException($"{code} was worded as a file failure: {worded}");

            // A name cannot break the line or push the cause out of the toast, and keeps its extension.
            var longName = LinuxFileFailureText.Describe(
                new("file_preflight.file_empty", $"/x/a\n{new string('b', 200)}.wav", OpenAi, null), text)!.Message!;
            if (longName.Contains('\n') || longName.Length > 130 || !longName.Contains(".wav”", StringComparison.Ordinal))
                throw new InvalidOperationException($"a long file name reads {longName}");
        }
        finally
        {
            if (Directory.Exists(locked)) File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Directory.Delete(root, recursive: true);
        }
        return Task.CompletedTask;
    }

    public static Task OtherLanguagesKeepTheFactsInPlace()
    {
        foreach (var (culture, expected) in ((string, string)[])[
                     ("de", "Die ausgewählte Datei (30 MB) überschreitet den Grenzwert von 25 MB für OpenAI."),
                     // These name the provider before the limit.
                     ("ja", "選択したファイル（30 MB）はOpenAIの25 MB制限を超えています。"),
                     ("tr", "Seçilen dosya (30 MB), OpenAI için 25 MB sınırını aşıyor.")])
        {
            using var text = new AvaloniaLocalizationBridge(CultureInfo.GetCultureInfo(culture));
            var actual = LinuxFileFailureText.Describe(
                new("file_preflight.file_too_large", "/x/a.wav", OpenAi, new(30 * MiB, 25 * MiB)), text)!.Message;
            if (actual != expected) throw new InvalidOperationException($"{culture} reads \"{actual}\", expected \"{expected}\"");
        }
        return Task.CompletedTask;
    }

    public static Task MissingModelOpensTheLibrary()
    {
        if (MainWindow.ClassifyErrorToastAction("file_preflight.model_not_installed") != LinuxErrorToastAction.ModelLibrary
            || MainWindow.ClassifyErrorToastAction("file_preflight.file_too_large") != LinuxErrorToastAction.None
            || MainWindow.ErrorToastActionLabelKey(LinuxErrorToastAction.ModelLibrary) != "mode.editor.localLlm.openModelsSettings"
            || MainWindow.ErrorToastActionLabelKey(LinuxErrorToastAction.ApiKeys) != "common.open.settings")
            throw new InvalidOperationException("only a missing local model may offer Open Model Library");
        return Task.CompletedTask;
    }

    public static Task RunAsync() => XvfbProbe.RunAsync(ProbeArgument, "the file failure toast probe", "en", "1440x900");

    /// <summary>The child half: every text in every language, in the real toast window.</summary>
    public static int RunProbe()
    {
        try
        {
            AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont().SetupWithoutStarting();
            var failures = new List<string>();
            var exit = 2;
            using var done = new CancellationTokenSource(TimeSpan.FromSeconds(50));
            Dispatcher.UIThread.Post(async () =>
            {
                try { await Run(failures); exit = failures.Count == 0 ? 0 : 1; }
                catch (Exception exception) { Console.Error.WriteLine(exception); }
                finally { done.Cancel(); }
            });
            Dispatcher.UIThread.MainLoop(done.Token);
            foreach (var failure in failures) Console.Error.WriteLine($"FAIL {failure}");
            return exit;
        }
        catch (Exception exception) { Console.Error.WriteLine(exception); return 2; }
    }

    private static async Task Run(List<string> failures)
    {
        var toast = new LinuxErrorToastWindow();
        try
        {
            toast.ShowError("Plain failure.");
            await Settle();
            var title = Named<TextBlock>(toast, "ToastTitle");
            var message = Named<TextBlock>(toast, "ToastMessage");
            var button = Named<Button>(toast, "ToastSettingsButton");
            if (title.IsEffectivelyVisible) failures.Add("a failure with no title shows one");

            var name = $"/x/{new string('w', 80)}.wav";
            var cases = 0;
            foreach (var culture in HyperWhisper.Localization.PortableLocalizer.SupportedCultures)
            {
                using var text = new AvaloniaLocalizationBridge(culture);
                foreach (var failure in (FileInputFailure[])[
                             new("file_preflight.file_too_large", name, OpenAi, new(30 * MiB, 25 * MiB)),
                             new("file_preflight.format_unsupported", "/x/a.txt", OpenAi,
                                 new(SupportedExtensions: ["wav", "mp3", "m4a", "flac", "ogg", "webm"])),
                             new("audio_normalization.ffmpeg_failed", name, Whisper, null),
                             new("file_preflight.model_not_installed", name, Whisper, null)])
                {
                    var worded = LinuxFileFailureText.Describe(failure, text)!;
                    var action = MainWindow.ClassifyErrorToastAction(failure.Code);
                    toast.ShowError(worded.Message!, action, title: worded.Title,
                        actionLabel: text.GetRequired(MainWindow.ErrorToastActionLabelKey(action)));
                    await Dispatcher.UIThread.InvokeAsync(toast.UpdateLayout, DispatcherPriority.Background);
                    cases++;
                    var id = $"{culture.Name} {failure.Code}";
                    if (!title.IsEffectivelyVisible || title.Text != worded.Title) failures.Add($"{id}: the title reads \"{title.Text}\"");
                    if (message.TextLayout.TextLines.Any(line => line.HasCollapsed)) failures.Add($"{id}: the message is cut off: {worded.Message}");
                    if (button.IsEffectivelyVisible != (action == LinuxErrorToastAction.ModelLibrary)) failures.Add($"{id}: wrong button state");
                    if (button.IsEffectivelyVisible && button.TranslatePoint(new Point(button.Bounds.Width, 0), toast)!.Value.X > 360)
                        failures.Add($"{id}: the button runs out of the toast");
                }
            }
            Console.WriteLine($"{cases} titled toasts measured");

            // The window is reused: the next failure must not keep the old title.
            toast.DismissImmediately();
            toast.ShowError("Plain failure.");
            await Settle();
            if (title.IsEffectivelyVisible) failures.Add($"the next toast kept the title \"{title.Text}\"");
        }
        finally { toast.DismissImmediately(); toast.Close(); }
    }

    private static T Named<T>(Window window, string name) where T : Control =>
        window.GetVisualDescendants().OfType<T>().FirstOrDefault(control => control.Name == name)
        ?? throw new InvalidOperationException($"the toast has no {name}");

    private static async Task Settle()
    {
        await Task.Delay(300);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
    }
}
