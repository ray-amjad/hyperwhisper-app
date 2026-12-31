using System.Collections.Concurrent;
using HyperWhisper.AudioNormalization;
using HyperWhisper.Linux;

/// <summary>Files opened with Open With or on the command line (#656): which arguments are files, the
/// queue, and the desktop entry.</summary>
static class OpenedFilesTests
{
    public static Task ArgumentsBecomeFullPaths()
    {
        var log = new List<string>();
        IReadOnlyList<string> Resolve(params string[] args) => LinuxOpenedFileArguments.Resolve(args, "/work dir", log.Add);

        Equal(["/work dir/a b.mp3", "/work dir/rel.wav", "/abs/C.FLAC", "/up.ogg"],
            Resolve("a b.mp3", "./rel.wav", "/abs/C.FLAC", "../up.ogg"), "paths");
        Equal(["/m/a b#1?.mp3", "/m/100%.wav", "/m/ü.m4a", "/m/x.webm"],
            Resolve("file:///m/a%20b%231%3F.mp3", "file:///m/100%25.wav", "file:///m/%C3%BC.m4a", "file://localhost/m/x.webm"), "URIs");
        Check(log.Count == 0, "a supported file was logged");
        Equal(["/work dir/a.wav"], Resolve("--smoke-test", "--anything.mp3", "-v", "", "a.wav"), "options");
        Equal(["/work dir/-a.wav", "/work dir/--b.wav"], Resolve("--", "-a.wav", "--b.wav"), "after --");
        Check(log.Count == 0, "an option was logged as a file");

        Equal(["/s/ok.wav"], Resolve("/secret/notes.txt", "/s/ok.wav", "/secret/movie.mkv", "/secret/folder",
            "https://host/a.mp3?token=1", "file://server/share/a.mp3", "file:///m/a%00.wav"), "unsupported items");
        Check(log.Count == 6, $"6 ignored items gave {log.Count} log lines");
        Check(log.Any(line => line.Contains("notes.txt")), "the log does not name the ignored file");
        Check(!log.Any(line => line.Contains("secret") || line.Contains("token") || line.Contains("server")), "the log holds more than a file name");
        Check(LinuxOpenedFileArguments.DisplayName("/a/x\n\u001b[2J.wav") == "x??[2J.wav", "a control character reached the terminal");
        return Task.CompletedTask;
    }

    public static async Task OneAtATimeInOrder()
    {
        var rig = new Rig();
        rig.Queue.Add(["1.wav", "2.wav"]);
        await Task.Delay(100);
        Check(rig.Started.Count == 0, "a file started before the app was ready");
        rig.Configure();
        await rig.Until(() => rig.Started.Count == 1, "the first file did not start");
        Check(rig.Queue.Add(["3.wav"]), "a file was refused while another runs");
        await Task.Delay(100);
        Check(rig.Started.Count == 1, "a second file started beside the first");
        await rig.FinishAsync("1.wav");
        await rig.FinishAsync("2.wav");
        await rig.FinishAsync("3.wav");
        await rig.Until(() => rig.Queue.PendingCount == 0, "the queue did not empty");
        Equal(["1.wav", "2.wav", "3.wav"], [.. rig.Started], "order");
        // The drain has ended; a later file starts a new one.
        rig.Queue.Add(["4.wav"]);
        await rig.FinishAsync("4.wav");
    }

    public static async Task WaitsWhileBusy()
    {
        var rig = new Rig { Free = false };
        rig.Configure();
        rig.Queue.Add(["1.wav", "2.wav"]);
        await Task.Delay(100);
        Check(rig.Started.Count == 0, "a file started while the app was busy");
        rig.Free = true;
        await rig.Until(() => rig.Started.Count == 1, "the file did not start once the app was free");
        rig.Free = false;
        await rig.FinishAsync("1.wav");
        await Task.Delay(100);
        Check(rig.Started.Count == 1, "the next file did not wait for the app");
        rig.Free = true;
        await rig.FinishAsync("2.wav");
    }

    public static async Task AFileThatWasNotTakenKeepsItsPlace()
    {
        var rig = new Rig();
        rig.Configure();
        rig.Queue.Add(["1.wav", "2.wav"]);
        await rig.FinishAsync("1.wav", taken: false);
        await rig.Until(() => rig.Started.Count == 2, "the file was not tried again");
        await rig.FinishAsync("1.wav");
        await rig.FinishAsync("2.wav");
        Equal(["1.wav", "1.wav", "2.wav"], [.. rig.Started], "order");
    }

    public static async Task ABadFileDoesNotStopTheRest()
    {
        var rig = new Rig();
        rig.Configure();
        rig.Queue.Add(["/secret/bad.wav", "2.wav"]);
        await rig.Until(() => rig.Started.Count == 1, "the first file did not start");
        rig.Running!.SetException(new IOException("/secret/bad.wav"));
        await rig.FinishAsync("2.wav");
        Check(rig.Log.Single().Contains("bad.wav") && !rig.Log.Single().Contains("secret"), $"log: {string.Join('|', rig.Log)}");
    }

    public static async Task StopReturnsWhatTheQuitCutsOff()
    {
        var rig = new Rig();
        rig.Configure();
        rig.Queue.Add(["1.wav", "2.wav", "3.wav"]);
        await rig.Until(() => rig.Started.Count == 1, "the first file did not start");
        Equal(["1.wav", "2.wav", "3.wav"], rig.Queue.Stop(), "left over");
        Check(!rig.Queue.Add(["4.wav"]), "a closing app promised to keep a file");
        await rig.FinishAsync("1.wav");
        await Task.Delay(100);
        Check(rig.Started.Count == 1 && rig.Queue.Stop().Count == 0, "a file started after the stop");
        Check(rig.Queue.PendingCount == 0, "the file that was cut off is queued again");
    }

    // Transcribed, failed or cancelled by the user, while the call that ran the file has yet to return.
    public static async Task StopDoesNotNameAFinishedFile()
    {
        var rig = new Rig();
        rig.Configure();
        rig.Queue.Add(["1.wav", "2.wav"]);
        await rig.Until(() => rig.Started.Count == 1, "the first file did not start");
        rig.Unfinished = false;
        Equal(["2.wav"], rig.Queue.Stop(), "left over");

        rig = new Rig();
        rig.Configure();
        rig.Queue.Add(["1.wav"]);
        await rig.FinishAsync("1.wav");
        await rig.UiTurnAsync();
        Check(rig.Queue.Stop().Count == 0, "a file whose call has returned was named");
    }

    // The entry is written by hand, because the package takes it as it is.
    public static Task DesktopEntryDeclaresTheSupportedTypes()
    {
        var entry = Entry("zz-hyperwhisper-open-with.desktop");
        Equal(SupportedAudioFiles.OpenWithTypes, entry["MimeType"].TrimEnd(';').Split(';'), "MimeType");
        // Spelled out: one more alias (audio/vnd.wave, audio/flac, audio/ogg) takes the default from an
        // installed player, see SupportedAudioFiles. Measure with `gio mime` before changing this line.
        Equal(["audio/x-wav", "audio/mpeg", "audio/x-m4a", "audio/x-flac", "application/x-ogg", "video/webm",
                "audio/x-aiff", "audio/x-aac", "audio/x-caf", "video/x-m4v", "video/quicktime"],
            SupportedAudioFiles.OpenWithTypes, "types that never take the default from a player");
        Check(entry["Exec"] == "/usr/bin/hyperwhisper %F", $"Exec={entry["Exec"]}");
        Check(entry["NoDisplay"] == "true", "the app menu would show HyperWhisper twice");
        // Between entries that declare the same name, the first by file name is the default.
        foreach (var player in (string[])["mpv", "org.gnome.Totem", "vlc", "xine-ui", "xmms2"])
            Check(string.CompareOrdinal("zz-hyperwhisper-open-with", player) > 0, $"HyperWhisper would be the default before {player}");
        var main = Entry("hyperwhisper.desktop");
        Check(!main.ContainsKey("MimeType"), "hyperwhisper.desktop would make HyperWhisper the default player");
        Check(main["Name"] == entry["Name"] && main["Icon"] == entry["Icon"], "the two entries show different apps");

        Equal([".wav", ".mp3", ".m4a", ".flac", ".ogg", ".webm",
            ".aiff", ".aif", ".aac", ".caf", ".mp4", ".m4v", ".mov"], SupportedAudioFiles.Extensions, "extensions");
        Equal(["*.wav", "*.mp3", "*.m4a", "*.flac", "*.ogg", "*.webm",
            "*.aiff", "*.aif", "*.aac", "*.caf", "*.mp4", "*.m4v", "*.mov"], SupportedAudioFiles.Patterns, "picker patterns");
        Check(SupportedAudioFiles.IsSupported("/a/B.WebM") && SupportedAudioFiles.IsSupported("/a/B.MP4")
            && !SupportedAudioFiles.IsSupported("/a/b.mkv")
            && !SupportedAudioFiles.IsSupported("/a.wav/b"), "the extension filter is wrong");
        return Task.CompletedTask;
    }

    private static Dictionary<string, string> Entry(string name) =>
        File.ReadLines(Path.Combine(AppContext.BaseDirectory, "desktop-entries", name))
            .Where(line => !line.StartsWith('#') && line.Contains('='))
            .ToDictionary(line => line[..line.IndexOf('=')], line => line[(line.IndexOf('=') + 1)..]);

    private static void Equal(IReadOnlyList<string> expected, IReadOnlyList<string> actual, string what) =>
        Check(expected.SequenceEqual(actual), $"{what}: expected [{string.Join(", ", expected)}], got [{string.Join(", ", actual)}]");

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    /// <summary>A queue on its own single thread, as the UI thread is.</summary>
    private sealed class Rig
    {
        private readonly TaskScheduler _ui = new ConcurrentExclusiveSchedulerPair().ExclusiveScheduler;
        private volatile bool _free = true;
        public Rig() => Queue = new(Post, TimeSpan.FromMilliseconds(10), Log.Enqueue);
        public LinuxOpenedFileQueue Queue { get; }
        public ConcurrentQueue<string> Started { get; } = new();
        public ConcurrentQueue<string> Log { get; } = new();
        public TaskCompletionSource<bool>? Running { get; private set; }
        public volatile bool Unfinished = true;
        public bool Free { get => _free; set => _free = value; }

        public void Configure() => Post(() => Queue.Configure(() => _free, file =>
        {
            Running = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Started.Enqueue(file);
            return Running.Task;
        }, () => Unfinished));

        /// <summary>Lets the queue take note of what finished.</summary>
        public async Task UiTurnAsync()
        {
            await Task.Delay(100);
            await Task.Factory.StartNew(() => { }, CancellationToken.None, TaskCreationOptions.None, _ui);
        }

        public async Task FinishAsync(string file, bool taken = true)
        {
            await Until(() => Started.LastOrDefault() == file && Running is { Task.IsCompleted: false }, $"{file} did not start");
            Running!.SetResult(taken);
        }

        public async Task Until(Func<bool> condition, string message)
        {
            for (var i = 0; i < 200 && !condition(); i++) await Task.Delay(10);
            Check(condition(), message);
        }

        private void Post(Action action) => Task.Factory.StartNew(action, CancellationToken.None, TaskCreationOptions.None, _ui);
    }
}
