using HyperWhisper.AudioNormalization;
using HyperWhisper.Data;
using HyperWhisper.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.PortableApplication.Persistence;
using HyperWhisper.PortableApplication.Transcription;
using HyperWhisper.PortableApplication.ViewModels;

/// <summary>
/// TranscriptionSaved tells the shell to update History and Home, and Home refreshes the device list.
/// While an import holds the displayed state at "Importing", every snapshot of an already completed
/// workflow looked like a new completion, so that device refresh raised TranscriptionSaved again, and
/// the app recursed until its stack overflowed. One finished job must raise it exactly once.
/// </summary>
/// <remarks>
/// The real shell, workflow, importer and SQLite run here. The device list throws after
/// <see cref="CountedDevices.Limit"/> reads, which Home reports as a failed refresh, so the endless
/// recursion ends as a failed check instead of a dead test process.
/// </remarks>
static class CompletionSignalTests
{
    public static async Task RunAsync(string root)
    {
        var cases = new (string Name, Func<string, Task> Run)[]
        {
            ("a save adds one History row without listing the table", IncrementalHistory),
            ("a device refresh during an import saves nothing", DeviceRefreshDuringImport),
            ("a dictation that ends during an import is saved once", DictationDuringImport),
            ("consecutive jobs are each saved once", ConsecutiveJobs),
            ("a busy refusal keeps the copy its caller owns", BusyRefusalKeepsOwnedCopy),
        };
        for (var index = 0; index < cases.Length; index++)
        {
            await cases[index].Run(Path.Combine(root, index.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            Console.WriteLine($"PASS completion signal: {cases[index].Name}");
        }
    }

    private static async Task IncrementalHistory(string root)
    {
        // Count the actual ordered History queries, including the initial load as a positive control.
        var lists = 0;
        var statisticsThread = 0;
        using var app = await App.CreateAsync(root, sql =>
        {
            if (sql.Contains("FROM \"Transcripts\"", StringComparison.Ordinal) && sql.Contains("ORDER BY", StringComparison.Ordinal))
                Interlocked.Increment(ref lists);
            if (sql.Contains("FROM \"Transcripts\"", StringComparison.Ordinal)
                && sql.Contains("\"Duration\"", StringComparison.Ordinal) && sql.Contains("\"Text\"", StringComparison.Ordinal)
                && !sql.Contains("WHERE", StringComparison.Ordinal) && !sql.Contains("ORDER BY", StringComparison.Ordinal))
                Volatile.Write(ref statisticsThread, Environment.CurrentManagedThreadId);
        });
        Check(lists == 1, "did not observe the initial History list");
        lists = 0;
        var history = app.Shell.History;
        var today = DateTime.Today;
        history.LocalNow = () => today;
        var rebuilds = history.GroupRebuildCount;
        await app.DictateAsync();
        var first = history.Items.Single();
        await app.DictateAsync();
        Check(lists == 0 && history.GroupRebuildCount == rebuilds, "a save listed History or rebuilt every group");
        Check(history.Items.Count == 2 && history.Items[1] == first && history.Items[0].Id != first.Id
            && history.Items[0].Status == TranscriptStatus.Completed && history.Selected == history.Items[0]
            && history.GroupedItems[0] is HistoryDateGroup && history.GroupedItems[1] == history.Items[0],
            "the newest transcript was not added under its day header");
        Check(app.Shell.Home.HistoryCount == 2 && app.Shell.Home.AllTime.WordCount == 2, "Home missed a save");

        new SingleThreadUiContext().Run(async () =>
        {
            var uiThread = Environment.CurrentManagedThreadId;
            statisticsThread = 0;
            await app.Shell.Home.RefreshAsync();
            Check(statisticsThread != 0 && statisticsThread != uiThread, "Home did not read all statistics off the UI thread");
        });

        await history.ReopenAsync();
        Check(lists == 0 && history.TryReuseLoadedRows(), "revisiting History after dictation listed the table");
        await app.History.AddAsync(new Transcript { Text = "recovered", Status = TranscriptStatus.Completed });
        await app.DictateAsync();
        Check(!history.TryReuseLoadedRows(), "a save hid an unrelated write");
        await history.ReopenAsync();
        Check(lists == 1 && history.Items.Any(item => item.Text == "recovered"), "revisiting missed the unrelated row");
        history.MarkStale();
        await app.DictateAsync();
        Check(!history.TryReuseLoadedRows(), "a save hid an explicit invalidation");

        history.SearchText = "unmatched";
        await history.SearchAsync();
        lists = 0;
        await app.DictateAsync();
        Check(lists == 0 && history.IsFilteredEmpty && !history.TryReuseLoadedRows(),
            "a save replaced the filtered results or left them reusable");
    }

    private static async Task DeviceRefreshDuringImport(string root)
    {
        using var app = await App.CreateAsync(root);
        await app.DictateAsync();
        Check(app.Saved == 1, $"one dictation was announced {app.Saved} times");

        var importing = app.Shell.Recording!.TranscribeFileAsync();
        await app.Normalizer.Entered.Task.WaitAsync(App.TimeLimit);
        app.Devices.Reads = 0;
        app.Shell.Recording.RefreshDevices();
        await app.SettleAsync();
        Check(app.Saved == 1 && app.Devices.Reads == 1,
            $"one device refresh during an import announced {app.Saved - 1} saved transcriptions "
            + $"and read the devices {app.Devices.Reads} times");

        app.Normalizer.Release.TrySetResult();
        await importing.WaitAsync(App.TimeLimit);
        await app.SettleAsync();
        Check(app.Saved == 2 && app.Shell.History.Items.Count == 2,
            $"the finished import was announced {app.Saved - 1} times, History shows {app.Shell.History.Items.Count} rows");
        app.Shell.Recording.RefreshDevices();
        await app.SettleAsync();
        Check(app.Saved == 2, "a device refresh after an import announced a saved transcription");
    }

    private static async Task DictationDuringImport(string root)
    {
        using var app = await App.CreateAsync(root);
        var importing = app.Shell.Recording!.TranscribeFileAsync();
        await app.Normalizer.Entered.Task.WaitAsync(App.TimeLimit);
        app.Devices.Reads = 0;
        await app.DictateAsync();
        Check(app.Saved == 1 && app.Devices.Reads <= 1,
            $"a dictation that ended during an import was announced {app.Saved} times "
            + $"and read the devices {app.Devices.Reads} times");
        Check(app.Shell.History.Items.Count == 1 && app.Shell.Recording.IsImporting,
            "History did not show a dictation that ended during an import");
        app.Normalizer.Release.TrySetResult();
        await importing.WaitAsync(App.TimeLimit);
        await app.SettleAsync();
        Check(app.Saved == 2 && app.Shell.History.Items.Count == 2, "the import was not announced once after the dictation");
    }

    private static async Task ConsecutiveJobs(string root)
    {
        using var app = await App.CreateAsync(root);
        app.Normalizer.Release.TrySetResult();
        await app.DictateAsync();
        await app.DictateAsync();
        Check(app.Saved == 2, $"two dictations were announced {app.Saved} times");
        await app.Shell.Recording!.TranscribeFileAsync();
        await app.SettleAsync();
        await app.Shell.Recording.TranscribeFileAsync();
        await app.SettleAsync();
        Check(app.Saved == 4, $"two dictations and two imports were announced {app.Saved} times");

        app.Fail = true;
        await app.Shell.Recording.StartAsync();
        await app.Shell.Recording.StopAsync();
        await app.SettleAsync();
        Check(app.Saved == 4, "a failed dictation was announced as saved");
        app.Fail = false;
        await app.Shell.History.RefreshAsync();
        app.Shell.History.Selected = app.Shell.History.Items.Single(item => item.Status == TranscriptStatus.Failed);
        await app.Shell.History.RetryAsync();
        await app.SettleAsync();
        Check(app.Shell.History.Items.Count == 5 && app.Shell.History.Items.All(item => item.Status == TranscriptStatus.Completed),
            "a retry duplicated the saved row or left a failure in History");
        Check(app.Saved == 5, $"a History retry was announced {app.Saved - 4} times");
    }

    private static async Task BusyRefusalKeepsOwnedCopy(string root)
    {
        using var app = await App.CreateAsync(root);
        var copy = Path.Combine(root, "import-owned.wav");
        await File.WriteAllBytesAsync(copy, [1]);
        await app.Shell.Recording!.StartAsync();
        var refused = await app.Workflow.TranscribeOwnedFileAsync(copy, new TranscriptionWorkflowRequest());
        Check(!refused.IsSuccess && File.Exists(copy), "a busy refusal deleted the converted copy its caller still owns");
        Check(app.Workflow.Snapshot is { State: TranscriptionWorkflowState.Recording, ErrorCode: null },
            "a busy refusal altered the running dictation");
        await app.Workflow.CancelAsync();
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Completion signal: " + message);
    }

    private sealed class App : IDisposable
    {
        public static readonly TimeSpan TimeLimit = TimeSpan.FromSeconds(10);
        public required HistoryRepository History { get; init; }
        public required TranscriptionWorkflow Workflow { get; init; }
        public required ApplicationShellViewModel Shell { get; init; }
        public required CountedDevices Devices { get; init; }
        public required GatedNormalizer Normalizer { get; init; }
        public required Transcriber Engine { get; init; }
        public bool Fail { set => Engine.Fail = value; }
        private int _saved;
        public int Saved => Volatile.Read(ref _saved);

        public static async Task<App> CreateAsync(string root, Action<string>? observeSql = null)
        {
            var paths = new MicrophonePickerTests.Paths(root);
            Directory.CreateDirectory(paths.RecordingsDirectory);
            var database = new ApplicationDb(paths);
            if (observeSql is not null)
            {
                var options = new DbContextOptionsBuilder<HyperWhisperDbContext>()
                    .UseSqlite($"Data Source={Path.Combine(paths.StateDirectory, "hyperwhisper.db")}")
                    .LogTo((id, _) => id == RelationalEventId.CommandExecuted,
                        data => observeSql(((CommandExecutedEventData)data).Command.CommandText))
                    .Options;
                database = new ApplicationDb(() => new HyperWhisperDbContext(options));
            }
            await database.MigrateAsync();
            // A local mode: its import converts, so a case can hold it in progress.
            await new ModeRepository(database).UpsertAsync(new Mode
            {
                Name = "Local", ProviderType = "local", LocalEngine = "whisper", Model = "base", ModelType = "base", IsDefault = true,
            });
            var settings = new PortableSettingsService(new MicrophonePickerTests.DiskPrivateFiles(), paths);
            Check(settings.Load().IsSuccess, "the settings file did not load");
            var source = Path.Combine(root, "picked.mp3");
            await File.WriteAllBytesAsync(source, [1, 2, 3]);
            var devices = new CountedDevices();
            var normalizer = new GatedNormalizer();
            var engine = new Transcriber();
            var workflow = new TranscriptionWorkflow(
                new Recorder(paths.RecordingsDirectory), devices, engine, new HistoryRepository(database, paths));
            var shell = new ApplicationShellViewModel(database, settings, workflow, paths: paths,
                audioImport: new DurableAudioImportService(
                    new MicrophonePickerTests.DiskPrivateFiles(), paths, normalizer: normalizer));
            await shell.InitializeAsync();
            workflow.RefreshDevices();
            shell.Recording!.FilePath = source;
            var app = new App
            {
                History = new HistoryRepository(database), Workflow = workflow, Shell = shell,
                Devices = devices, Normalizer = normalizer, Engine = engine,
            };
            shell.Recording.TranscriptionSaved += (_, _) => Interlocked.Increment(ref app._saved);
            return app;
        }

        public async Task DictateAsync()
        {
            await Shell.Recording!.StartAsync();
            await Shell.Recording.StopAsync();
            await SettleAsync();
        }

        /// <summary>Lets the shell's own reload after a save finish: nothing exposes its task.</summary>
        public async Task SettleAsync()
        {
            for (int saved = -1, reads = -1; saved != Saved || reads != Devices.Reads;)
            {
                (saved, reads) = (Saved, Devices.Reads);
                await Task.Delay(100);
            }
        }

        public void Dispose()
        {
            Shell.Dispose();
            Workflow.Dispose();
        }
    }

    private sealed class CountedDevices : IAudioInputDeviceService
    {
        public const int Limit = 40;
        private int _reads;
        public int Reads { get => Volatile.Read(ref _reads); set => Volatile.Write(ref _reads, value); }
        public event EventHandler? DevicesChanged { add { } remove { } }
        public PlatformResult<IReadOnlyList<AudioInputDevice>> GetAvailableDevices() =>
            Interlocked.Increment(ref _reads) > Limit
                ? throw new InvalidOperationException("endless device refresh")
                : PlatformResult<IReadOnlyList<AudioInputDevice>>.Success([new AudioInputDevice("mic", "Microphone", true)]);
        public void Dispose() { }
    }

    private sealed class GatedNormalizer : IAudioNormalizationService
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<PlatformResult<string>> NormalizeAsync(
            string sourcePath, string destinationDirectory,
            IProgress<AudioNormalizationProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            var path = Path.Combine(destinationDirectory, $"import-{Guid.NewGuid():N}.wav");
            await File.WriteAllBytesAsync(path, [1], cancellationToken);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            return PlatformResult<string>.Success(path);
        }
    }

    private sealed class Recorder(string directory) : IAudioRecorder
    {
        public event EventHandler<float>? AudioLevelChanged { add { } remove { } }
        public bool IsRecording { get; private set; }
        public TimeSpan Duration => TimeSpan.FromSeconds(1);
        public PlatformResult Start(AudioRecordingOptions options) { IsRecording = true; return PlatformResult.Success(); }
        public PlatformResult<string> Stop()
        {
            IsRecording = false;
            var path = Path.Combine(directory, $"recording-{Guid.NewGuid():N}.wav");
            File.WriteAllBytes(path, [1]);
            return PlatformResult<string>.Success(path);
        }
        public void Dispose() { }
    }

    private sealed class Transcriber : IRecordedAudioTranscriber
    {
        public bool Fail { get; set; }
        public TranscriptionBackendCapability Capability { get; } = new(true, "test");
        public Task<PortableTranscriptionResult> TranscribeAsync(
            string audioPath, TranscriptionWorkflowRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(Fail
                ? PortableTranscriptionResult.Failed(PortableTranscriptionErrorCode.TranscriptionFailed, "expected")
                : PortableTranscriptionResult.Success("words", "test"));
        public Task<PortableTranscriptionResult> TranscribeAsync(
            string audioPath, string? language, CancellationToken cancellationToken = default) =>
            TranscribeAsync(audioPath, new TranscriptionWorkflowRequest(language), cancellationToken);
    }
}
