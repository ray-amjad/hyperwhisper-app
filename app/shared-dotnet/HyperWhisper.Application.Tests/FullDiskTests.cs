using System.Buffers.Binary;
using HyperWhisper.Data.Entities;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.Platform.Abstractions.Audio;
using HyperWhisper.PortableApplication.Audio;
using HyperWhisper.PortableApplication.Persistence;
using HyperWhisper.PortableApplication.Transcription;
using HyperWhisper.PortableApplication.ViewModels;
using HyperWhisper.Storage;

/// <summary>
/// A full disk, or a database that refuses writes, never costs a dictation: the recording stays, gets
/// exactly one History row, and can be retried. The errors are injected into the store and the
/// recorder; everything behind them is the real database, workflow, recovery and storage service.
/// </summary>
static class FullDiskTests
{
    public static async Task RunAsync(string root)
    {
        (string Name, Func<Task> Run)[] cases =
        [
            ("a dictation whose first save fails is kept, and the next start recovers it once", () => FirstSaveThenRestart(root)),
            ("a dictation whose first save fails returns with the next dictation", () => FirstSaveThenNextDictation(root)),
            ("a dictation whose first save fails returns when History opens", () => FirstSaveThenOpenHistory(root)),
            ("a dictation whose first save fails shows on a History page that is already open", () => FirstSaveWithHistoryOpen(root)),
            ("a retry whose end cannot be saved can be retried from the open History page", () => RetryEndWithHistoryOpen(root)),
            ("several dictations on a full disk each get one row", () => ManyDictations(root)),
            ("a cancel while the first save fails deletes the recording", () => CancelDuringFirstSave(root)),
            ("an import whose first save fails leaves no copy and says so", () => ImportFirstSave(root)),
            ("a dictation whose row never saves its end is failed without a restart", () => EndNeverSaved(root)),
            ("a retry whose end cannot be saved is failed without a restart", () => RetryEndNeverSaved(root, cancel: false)),
            ("a cancelled retry whose end cannot be saved is failed without a restart", () => RetryEndNeverSaved(root, cancel: true)),
            ("a retry the store refuses changes nothing", () => RetryRefused(root)),
            ("a trimmed copy no save could name is deleted", () => TrimmedCopyUnsaved(root)),
            ("the WAV stays until the row that names its M4A copy is saved", () => TransformedCopyUnsaved(root)),
            ("a cancel on a full disk deletes the recording", () => CancelOnFullDisk(root)),
            ("a capture that broke off is transcribed as far as it got", () => CaptureBrokeOff(root, full: false)),
            ("a capture that broke off on a full disk keeps what was said", () => CaptureBrokeOff(root, full: true)),
            ("a capture that broke off without audio reports only its error", () => CaptureWithoutAudio(root)),
            ("a cancel after the capture broke off deletes the recording", () => CancelAfterCaptureBrokeOff(root)),
            ("recovery leaves a recording it cannot read in place", () => RecoveryUnreadable(root)),
            ("recovery skips recordings of this run", () => RecoverySkipsThisRun(root)),
            ("recovery finds a recording behind many kept ones", () => RecoveryBehindKeptOnes(root)),
            ("recovery skips the WAV of a row that keeps its M4A copy", () => RecoverySkipsTransformed(root)),
        ];
        // Every case runs, so one report shows the whole policy.
        var failures = new List<string>();
        foreach (var test in cases)
        {
            try
            {
                await test.Run().WaitAsync(TimeSpan.FromSeconds(30));
                Console.WriteLine($"PASS {test.Name}");
            }
            catch (Exception exception)
            {
                failures.Add(test.Name);
                Console.WriteLine($"FAIL {test.Name}: {exception.Message}");
            }
        }
        Check(failures.Count == 0, $"{failures.Count}/{cases.Length} full-disk tests failed");
        Console.WriteLine("Full-disk tests passed.");
    }

    private static async Task FirstSaveThenRestart(string root)
    {
        using var app = await App.CreateAsync(root);
        app.Store.Full = true;
        var recording = app.NextRecording();
        var result = await app.DictateAsync();
        Check(!result.IsSuccess && result.WorkflowErrorCode == "workflow.persistence_failed", "a refused save was reported as a success");
        Check(File.Exists(recording), "the recording was deleted because History could not be saved");
        Check(app.Transcribed == 0 && app.Pasted == 0, "a dictation without a row was transcribed");
        Check(result.Failure!.Message.Contains("It was kept", StringComparison.Ordinal)
            && result.Failure.Message.Contains("open History", StringComparison.Ordinal), $"the message is '{result.Failure.Message}'");

        // The next start, while the disk is still full: nothing thrown, moved or deleted.
        var later = DateTime.UtcNow.AddMinutes(1);
        var refused = await app.RecoverAsync(app.Store, later);
        Check(refused is { Recovered: 0, Quarantined: 0 } && File.Exists(recording) && (await app.RowsAsync()).Count == 0,
            $"recovery on a full disk: {refused}");

        app.Store.Full = false;
        var recovered = await app.RecoverAsync(app.Store, later);
        var again = await app.RecoverAsync(app.History, later);
        Check(recovered.Recovered == 1 && again.Recovered == 0, $"recovered {recovered.Recovered} time(s), then {again.Recovered}");
        await app.RetryToTheEndAsync(recording);
    }

    private static async Task FirstSaveThenNextDictation(string root)
    {
        using var app = await App.CreateAsync(root);
        app.Store.Full = true;
        var recording = app.NextRecording();
        await app.DictateAsync();
        app.Store.Full = false;
        app.NextRecording();
        Check((await app.DictateAsync()).IsSuccess, "the next dictation failed");
        var rows = await app.RowsAsync();
        Check(rows.Count == 2 && rows.Count(row => row.Status == TranscriptStatus.Failed) == 1,
            $"rows after the next dictation: {string.Join(", ", rows.Select(row => row.Status))}");
        Check((await app.RecoverAsync(app.History, DateTime.UtcNow.AddMinutes(1))).Recovered == 0, "the next start recovered it a second time");
        await app.RetryToTheEndAsync(recording);
    }

    private static async Task FirstSaveThenOpenHistory(string root)
    {
        using var app = await App.CreateAsync(root);
        using var shell = Shell(app);
        await shell.History.RefreshAsync();
        app.Store.Full = true;
        var recording = app.NextRecording();
        await app.DictateAsync();
        // As a click on History does: the page reuses its rows only when they are still the table.
        Check(!shell.History.TryReuseLoadedRows(), "History did not look for the unsaved recording");
        await shell.History.SearchAsync();
        Check(shell.History.Items.Count == 0 && !shell.History.Status.HasError, "History failed to open on a full disk");

        app.Store.Full = false;
        Check(!shell.History.TryReuseLoadedRows(), "History did not look for the unsaved recording again");
        await shell.History.SearchAsync();
        Check(shell.History.Items.Count == 1 && shell.History.CanRetry && shell.History.Items[0].AudioFilePath == recording,
            "History did not show the kept recording as one to retry");
        await shell.History.SearchAsync();
        Check(shell.History.Items.Count == 1 && shell.History.TryReuseLoadedRows(), "opening History again saved the recording again");
        await app.RetryToTheEndAsync(recording);
    }

    private static async Task FirstSaveWithHistoryOpen(string root)
    {
        using var app = await App.CreateAsync(root);
        using var shell = Shell(app);
        var older = new Transcript { Text = "older", Status = TranscriptStatus.Completed, Date = DateTime.UtcNow.AddDays(-1) };
        await app.History.AddAsync(older);
        await shell.History.RefreshAsync();
        var shown = shell.History.Items[0];
        app.Store.Full = true;
        var recording = app.NextRecording();
        await app.DictateAsync();
        await shell.History.ReopenAsync();
        Check(shell.History.Items.Count == 1 && ReferenceEquals(shell.History.Selected, shown), "a disk still full changed the open page");

        app.Store.Full = false;
        await shell.History.ReopenAsync();
        Check(shell.History.Items.Count == 2 && shell.History.Items[0].AudioFilePath == recording,
            "the open History page did not show the kept recording");
        Check(shell.History.Selected?.Id == older.Id, "the selection moved");
        var loads = shell.History.GroupRebuildCount;
        await shell.History.ReopenAsync();
        Check(shell.History.GroupRebuildCount == loads, "the page loaded again with nothing written");
        shell.History.UpdateSelection(shell.History.Items.ToArray());
        await app.History.AddAsync(new Transcript { Text = "newest", Status = TranscriptStatus.Completed, Date = DateTime.UtcNow.AddDays(1) });
        await shell.History.ReopenAsync();
        Check(shell.History.SelectedItems.Count == 1 && shell.History.Selected?.Text == "newest",
            "rows the list no longer shows as selected could still be deleted");
        await shell.History.RefreshAsync(new CancellationToken(canceled: true));
        Check(shell.History.Items.Count == 0 && !shell.History.HasSelection, "a failed load left a row selected that is not shown");
        await shell.History.RefreshAsync();
        await app.RetryToTheEndAsync(recording);
    }

    private static async Task RetryEndWithHistoryOpen(string root)
    {
        using var app = await App.CreateAsync(root);
        using var shell = Shell(app);
        var recording = App.WriteAudio(app.NextRecording());
        var row = new Transcript
        {
            Text = "earlier", FailedReason = "earlier", Status = TranscriptStatus.Failed, AudioFilePath = recording,
            Date = DateTime.UtcNow.AddDays(-1),
        };
        await app.History.AddAsync(row);
        await app.History.AddAsync(new Transcript { Text = "newer", Status = TranscriptStatus.Completed });
        await shell.History.RefreshAsync();
        shell.History.UpdateSelection(shell.History.Items.Where(item => item.Id == row.Id).ToArray());
        app.Transcribe = _ => { app.Store.Full = true; return App.Ok(); };
        shell.History.SelectedRetryMode = App.Request().SelectedMode;
        await shell.History.RetryAsync();
        Check(shell.History.IsSelectedRetrying && !shell.History.CanRetry, "the end of the retry was saved");

        app.Store.Full = false;
        app.Transcribe = _ => App.Ok();
        await shell.History.ReopenAsync();
        Check(shell.History.Selected?.Id == row.Id && shell.History.CanRetry, "the open History page did not offer Retry again");
        await app.RetryToTheEndAsync(recording);
    }

    private static ApplicationShellViewModel Shell(App app) => new(
        app.Database, new PortableSettingsService(new MicrophonePickerTests.DiskPrivateFiles(), app.Paths), app.Workflow, paths: app.Paths);

    private static async Task ManyDictations(string root)
    {
        using var app = await App.CreateAsync(root);
        app.Store.Full = true;
        for (var index = 0; index < 3; index++) { app.NextRecording(); await app.DictateAsync(); }
        Check(app.Files().Length == 3, $"{app.Files().Length} of 3 recordings were kept");
        app.Store.Full = false;
        app.NextRecording();
        await app.DictateAsync();
        var rows = await app.RowsAsync();
        Check(rows.Count == 4 && rows.Select(row => row.AudioFilePath).Distinct().Count() == 4, $"{rows.Count} rows for 4 recordings");
    }

    private static async Task CancelDuringFirstSave(string root)
    {
        using var app = await App.CreateAsync(root);
        app.Store.OnWrite = write =>
        {
            _ = app.Workflow.CancelAsync();
            throw new IOException("disk full");
        };
        app.NextRecording();
        var result = await app.DictateAsync();
        Check(result.Failure?.Code == PortableTranscriptionErrorCode.Cancelled, "the cancel was reported as a failed save");
        app.Store.OnWrite = null;
        await app.CheckNothingLeftAsync();
    }

    private static async Task ImportFirstSave(string root)
    {
        using var app = await App.CreateAsync(root);
        app.Store.Full = true;
        var copy = App.WriteAudio(Path.Combine(app.Paths.RecordingsDirectory, $"import-{Guid.NewGuid():N}.wav"));
        var result = await app.Workflow.TranscribeOwnedFileAsync(copy, App.Request());
        Check(!result.IsSuccess && result.Failure!.Message.Contains("Your file was not changed", StringComparison.Ordinal),
            $"the message is '{result.Failure?.Message}'");
        app.Store.Full = false;
        await app.CheckNothingLeftAsync();
    }

    private static async Task EndNeverSaved(string root)
    {
        using var app = await App.CreateAsync(root);
        // The processing row is saved, then the disk fills up.
        app.Transcribe = _ => { app.Store.Full = true; return App.Ok(); };
        var recording = app.NextRecording();
        var result = await app.DictateAsync();
        Check(!result.IsSuccess && File.Exists(recording), "an unsaved end lost the recording");
        Check(result.Failure!.Message.Contains("The audio was kept", StringComparison.Ordinal), $"the message is '{result.Failure.Message}'");
        Check(app.Pasted == 1, "the dictated text was not delivered");
        app.Transcribe = _ => App.Ok();
        await app.CheckFailedInThisSessionAsync(recording);
        Check((await app.RowsAsync()).All(row => row.FailedReason is null), "a completed row keeps a failure reason");
    }

    private static async Task RetryEndNeverSaved(string root, bool cancel)
    {
        using var app = await App.CreateAsync(root);
        var recording = App.WriteAudio(app.NextRecording());
        var row = new Transcript { Text = "earlier", FailedReason = "earlier", Status = TranscriptStatus.Failed, AudioFilePath = recording };
        await app.History.AddAsync(row);
        app.Transcribe = token =>
        {
            app.Store.Full = true;
            if (!cancel) return App.Ok();
            _ = app.Workflow.CancelAsync();
            throw new OperationCanceledException();
        };
        Check(!(await app.Workflow.RetryTranscriptAsync(row.Id, App.Request())).IsSuccess && File.Exists(recording),
            "an unsaved retry lost the recording");
        app.Transcribe = _ => App.Ok();
        await app.CheckFailedInThisSessionAsync(recording);
    }

    private static async Task RetryRefused(string root)
    {
        using var app = await App.CreateAsync(root);
        var recording = App.WriteAudio(app.NextRecording());
        var row = new Transcript { Text = "earlier", FailedReason = "earlier", Status = TranscriptStatus.Failed, AudioFilePath = recording };
        await app.History.AddAsync(row);
        app.Store.Full = true;
        Check(!(await app.Workflow.RetryTranscriptAsync(row.Id, App.Request())).IsSuccess && app.Transcribed == 0, "a refused retry ran");
        app.Store.Full = false;
        await app.RetryToTheEndAsync(recording);
    }

    private static async Task TrimmedCopyUnsaved(string root)
    {
        using var app = await App.CreateAsync(root, trim: true);
        // Only the first save works: the row never learns the trimmed copy's path.
        app.Store.OnWrite = write => { if (write != "add") throw new IOException("disk full"); };
        var recording = app.NextRecording();
        await app.DictateAsync();
        Check(app.Files().SequenceEqual([recording]), $"the folder holds [{string.Join(", ", app.Files().Select(Path.GetFileName))}]");
    }

    private static async Task TransformedCopyUnsaved(string root)
    {
        using var app = await App.CreateAsync(root, keepAudio: true, transform: true);
        app.Transcribe = _ => { app.Store.Full = true; return App.Ok(); };
        var recording = app.NextRecording();
        Check(!(await app.DictateAsync()).IsSuccess, "an unsaved end was reported as a success");
        Check(app.Files().SequenceEqual([recording]), $"the row names the WAV, the folder holds [{string.Join(", ", app.Files().Select(Path.GetFileName))}]");
        app.Store.Full = false;
        app.Transcribe = _ => App.Ok();
        var next = app.NextRecording();
        Check((await app.DictateAsync()).IsSuccess, "the next dictation failed");
        var kept = Path.ChangeExtension(next, ".m4a");
        Check(!File.Exists(next) && File.Exists(kept) && (await app.RowsAsync()).Count(row => row.AudioFilePath == kept) == 1,
            "a saved dictation did not keep only its M4A copy");
    }

    private static async Task CancelOnFullDisk(string root)
    {
        using var app = await App.CreateAsync(root, trim: true);
        app.Transcribe = token =>
        {
            app.Store.Full = true;
            _ = app.Workflow.CancelAsync();
            throw new OperationCanceledException();
        };
        app.NextRecording();
        Check((await app.DictateAsync()).Failure?.Code == PortableTranscriptionErrorCode.Cancelled, "the dictation was not cancelled");
        Check(app.Files().Length == 0, "a cancelled recording was kept because the store refused writes");
        app.Store.Full = false;
        app.Transcribe = _ => App.Ok();
        app.NextRecording();
        await app.DictateAsync();
        Check((await app.RowsAsync()) is [{ Status: TranscriptStatus.Completed }], "the cancelled dictation left a History row");
    }

    private static async Task CaptureBrokeOff(string root, bool full)
    {
        using var app = await App.CreateAsync(root);
        app.Recorder.Failure = new PlatformError("audio_capture_failed", "Capture stopped unexpectedly.");
        app.Recorder.HeaderWritten = false;
        app.Store.Full = full;
        var recording = app.NextRecording();
        var result = await app.DictateAsync();
        if (!full)
        {
            Check(result.IsSuccess && app is { Transcribed: 1, Pasted: 1 }
                && (await app.RowsAsync()) is [{ Status: TranscriptStatus.Completed }], "a capture that broke off was not transcribed");
            return;
        }
        Check(!result.IsSuccess && File.Exists(recording), "a capture that broke off lost what was recorded");
        Check(result.Failure!.Message.Contains("was kept", StringComparison.Ordinal), $"the message is '{result.Failure.Message}'");
        app.Store.Full = false;
        app.Recorder.Failure = null;
        app.NextRecording();
        Check((await app.DictateAsync()).IsSuccess, "the next dictation failed");
        var row = (await app.RowsAsync()).Single(item => item.AudioFilePath == recording);
        Check(row.Status == TranscriptStatus.Failed && CanonicalPcmWave.InspectAndRepair(recording, repair: false).IsSuccess,
            "the kept recording has no failed row or no valid header");
        Check((await app.RecoverAsync(app.History, DateTime.UtcNow.AddMinutes(1))).Recovered == 0, "the next start recovered it a second time");
        await app.RetryToTheEndAsync(recording);
    }

    private static async Task CaptureWithoutAudio(string root)
    {
        using var app = await App.CreateAsync(root);
        app.Recorder.Failure = new PlatformError("audio_capture_failed", "Capture stopped unexpectedly.");
        app.Recorder.Silent = true;
        app.NextRecording();
        var result = await app.DictateAsync();
        Check(result.Failure?.Message == "Capture stopped unexpectedly." && (await app.RowsAsync()).Count == 0,
            "a capture without audio was offered for a retry");
    }

    private static async Task CancelAfterCaptureBrokeOff(string root)
    {
        using var app = await App.CreateAsync(root);
        app.Recorder.Failure = new PlatformError("audio_capture_failed", "Capture stopped unexpectedly.");
        app.NextRecording();
        await app.Workflow.StartRecordingAsync();
        app.Recorder.BreakOff();
        await app.Workflow.CancelAsync();
        await app.CheckNothingLeftAsync();
    }

    private static async Task RecoveryUnreadable(string root)
    {
        using var app = await App.CreateAsync(root);
        var recording = App.WriteAudio(app.NextRecording());
        using (new FileStream(recording, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var refused = await app.RecoverAsync(app.History, DateTime.UtcNow.AddMinutes(1));
            Check(refused is { Recovered: 0, Quarantined: 0 } && File.Exists(recording), $"a recording that could not be read: {refused}");
        }
        Check((await app.RecoverAsync(app.History, DateTime.UtcNow.AddMinutes(1))).Recovered == 1, "a later start did not recover it");
    }

    private static async Task RecoverySkipsThisRun(string root)
    {
        using var app = await App.CreateAsync(root);
        var started = DateTime.UtcNow.AddMinutes(-1);
        var earlier = App.WriteAudio(app.NextRecording(), headerWritten: false);
        File.SetLastWriteTimeUtc(earlier, started.AddMinutes(-5));
        // As when the window opens again after a failed startup, while a dictation is transcribed.
        CrashAudioRecoverySummary? summary = null;
        app.Store.OnWrite = _ => summary ??= app.RecoverAsync(app.History, started).GetAwaiter().GetResult();
        app.NextRecording();
        Check((await app.DictateAsync()).IsSuccess, "the dictation failed");
        var rows = await app.RowsAsync();
        Check(summary?.Recovered == 1 && rows.Count == 2, $"{rows.Count} rows for two recordings, {summary}");
        var recovered = rows.Single(row => row.AudioFilePath == earlier);
        Check((recovered.Date - started.AddMinutes(-5)).Duration() < TimeSpan.FromSeconds(1), $"the recovered row is dated {recovered.Date:O}");
    }

    private static async Task RecoveryBehindKeptOnes(string root)
    {
        using var app = await App.CreateAsync(root);
        foreach (var name in new[] { "a", "b" })
            await app.History.AddAsync(new Transcript
            {
                Text = "kept", Status = TranscriptStatus.Completed,
                AudioFilePath = App.WriteAudio(Path.Combine(app.Paths.RecordingsDirectory, $"recording-{name}.wav")),
            });
        App.WriteAudio(Path.Combine(app.Paths.RecordingsDirectory, "recording-c.wav"));
        var recovered = await new CrashAudioRecoveryService(app.Paths, app.History, () => null, maximumCandidates: 2).RecoverAsync();
        Check(recovered.Recovered == 1, "recordings with a row hid the one without");
    }

    private static async Task RecoverySkipsTransformed(string root)
    {
        using var app = await App.CreateAsync(root);
        var recording = App.WriteAudio(app.NextRecording());
        await app.History.AddAsync(new Transcript
        {
            Text = "kept", Status = TranscriptStatus.Completed, AudioFilePath = Path.ChangeExtension(recording, ".m4a"),
        });
        Check((await app.RecoverAsync(app.History, DateTime.UtcNow.AddMinutes(1))).Recovered == 0, "a transcribed recording was recovered as a new one");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class App : IDisposable
    {
        private App(IAppPaths paths, ApplicationDb database, bool keepAudio, bool trim, bool transform)
        {
            Paths = paths;
            Database = database;
            History = new HistoryRepository(database, paths);
            Store = new RefusingStore(History);
            Workflow = new TranscriptionWorkflow(
                Recorder, new Microphone(), new Transcriber(this), Store,
                textInjection: new Injection(this),
                audioRetention: new CompletedAudioRetention(
                    () => keepAudio, new PortableStorageLifecycleService(paths, new MicrophonePickerTests.DiskPrivateFiles()),
                    transform ? new CopyTransformer() : null),
                audioPreprocessor: trim
                    ? new PortableWaveVoiceActivityTrimmer(new PcmEnergyVoiceActivityDetector(), minimumDurationSeconds: 1)
                    : null);
            Workflow.RefreshDevices();
        }

        public IAppPaths Paths { get; }
        public ApplicationDb Database { get; }
        public HistoryRepository History { get; }
        public RefusingStore Store { get; }
        public FakeRecorder Recorder { get; } = new();
        public TranscriptionWorkflow Workflow { get; }
        public int Transcribed { get; private set; }
        public int Pasted { get; private set; }
        public Func<CancellationToken, Task<PortableTranscriptionResult>> Transcribe { get; set; } = _ => Ok();

        public static Task<PortableTranscriptionResult> Ok() => Task.FromResult(PortableTranscriptionResult.Success("words", "Test"));
        public static TranscriptionWorkflowRequest Request() => new(SelectedMode: new Mode { Name = "Test", Language = "en" });

        public static async Task<App> CreateAsync(string parent, bool keepAudio = false, bool trim = false, bool transform = false)
        {
            var paths = new AppPaths(Path.Combine(parent, Guid.NewGuid().ToString("N")));
            Directory.CreateDirectory(paths.RecordingsDirectory);
            var database = new ApplicationDb(paths);
            await database.MigrateAsync();
            return new(paths, database, keepAudio, trim, transform);
        }

        public string NextRecording() =>
            Recorder.RecordingPath = Path.Combine(Paths.RecordingsDirectory, $"recording-{Guid.NewGuid():N}.wav");

        public async Task<PortableTranscriptionResult> DictateAsync()
        {
            Check((await Workflow.StartRecordingAsync()).IsSuccess, "the recording did not start");
            return await Workflow.StopAndTranscribeAsync(Request());
        }

        public async Task<CrashAudioRecoverySummary> RecoverAsync(ITranscriptionHistoryStore store, DateTime startedUtc)
        {
            // The app passes its history repository, which is also what lets recovery see the rows.
            if (store is RefusingStore { Full: true })
            {
                await using var context = Database.CreateContext();
                await Refuse(context, "CREATE TRIGGER disk_full BEFORE INSERT ON Transcripts BEGIN SELECT RAISE(ABORT, 'disk full'); END;");
                try { return await Recovery(startedUtc).RecoverAsync(); }
                finally { await Refuse(context, "DROP TRIGGER disk_full;"); }
            }
            return await Recovery(startedUtc).RecoverAsync();
        }

        private CrashAudioRecoveryService Recovery(DateTime startedUtc) =>
            new(Paths, History, () => null, recordedBeforeUtc: startedUtc);

        private static Task Refuse(Microsoft.EntityFrameworkCore.DbContext context, string sql) =>
            Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions.ExecuteSqlRawAsync(context.Database, sql);

        public async Task<IReadOnlyList<Transcript>> RowsAsync() => await History.ListAsync();
        public string[] Files() => Directory.GetFiles(Paths.RecordingsDirectory);

        /// <summary>One failed row, one retry, one text: nothing pasted again, and no audio left with Keep audio files off.</summary>
        public async Task RetryToTheEndAsync(string recording)
        {
            var before = await RowsAsync();
            var row = before.Single(item => item.AudioFilePath == recording);
            Check(row.Status == TranscriptStatus.Failed && File.Exists(recording), $"the row is {row.Status}");
            var pasted = Pasted;
            Check((await Workflow.RetryTranscriptAsync(row.Id, Request())).IsSuccess, "the retry failed");
            Check(Pasted == pasted, "the retry pasted text");
            var after = await RowsAsync();
            Check(after.Count == before.Count && after.Single(item => item.Id == row.Id) is
                { Status: TranscriptStatus.Completed, Text: "words", AudioFilePath: null }, "the retry did not complete its one row");
            Check(!File.Exists(recording), "Keep audio files is off and the retry left audio");
            Check((await RecoverAsync(History, DateTime.UtcNow.AddMinutes(1))).Recovered == 0, "a completed retry was recovered as new");
        }

        /// <summary>The store works again; opening History or the next dictation ends the row that still said Processing.</summary>
        public async Task CheckFailedInThisSessionAsync(string recording)
        {
            Store.Full = false;
            Check((await RowsAsync()).Single().Status == TranscriptStatus.Processing, "the unsaved end was saved");
            NextRecording();
            Check((await DictateAsync()).IsSuccess, "the next dictation failed");
            Check((await RowsAsync()).Count == 2, "an unsaved end made another row");
            await RetryToTheEndAsync(recording);
        }

        public async Task CheckNothingLeftAsync()
        {
            Check(Files().Length == 0, $"{Files().Length} audio file(s) left");
            NextRecording();
            await DictateAsync();
            Check((await RowsAsync()).Count == 1, "a History row was left");
        }

        public static string WriteAudio(string path, bool headerWritten = true, bool silent = false)
        {
            var samples = silent ? 0 : 32_000;
            using var stream = File.Create(path);
            CanonicalPcmWave.WriteHeader(stream, new(16_000, 1, 16, samples * 2), headerWritten ? samples * 2 : 0);
            var data = new byte[samples * 2];
            for (var index = 0; index < samples / 2; index++)
                BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(index * 2), (short)(8_000 * Math.Sin(index * 0.17)));
            stream.Position = CanonicalPcmWave.HeaderSize;
            stream.Write(data);
            return path;
        }

        public void Dispose() => Workflow.Dispose();

        private sealed class Transcriber(App app) : IRecordedAudioTranscriber
        {
            public TranscriptionBackendCapability Capability { get; } = new(true, "Test");
            public Task<PortableTranscriptionResult> TranscribeAsync(
                string audioPath, TranscriptionWorkflowRequest request, CancellationToken cancellationToken = default)
            {
                app.Transcribed++;
                return app.Transcribe(cancellationToken);
            }
            public Task<PortableTranscriptionResult> TranscribeAsync(
                string audioPath, string? language, CancellationToken cancellationToken = default) => app.Transcribe(cancellationToken);
        }

        private sealed class Injection(App app) : ITextInjectionService
        {
            public bool IsCapturedTargetAvailable => true;
            public void CaptureTarget() { }
            public void StartSession() { }
            public void EndSession() { }
            public void CancelPendingClipboardRestore() { }
            public void ScheduleClipboardRestore(TimeSpan delay) { }
            public ValueTask<PlatformResult> RestoreClipboardImmediatelyAsync(CancellationToken cancellationToken = default) => new(PlatformResult.Success());
            public ValueTask<PlatformResult> CopyToClipboardAsync(string text, CancellationToken cancellationToken = default) => Deliver();
            public ValueTask<TextInjectionOutcome> InjectTranscriptAsync(string text, CancellationToken cancellationToken = default)
            {
                Deliver();
                return new(TextInjectionOutcome.Pasted);
            }
            private ValueTask<PlatformResult> Deliver() { app.Pasted++; return new(PlatformResult.Success()); }
            public void Dispose() { }
        }
    }

    /// <summary>The real store, whose writes fail as they do on a full disk. Reads still work.</summary>
    private sealed class RefusingStore(HistoryRepository inner) : ITranscriptionHistoryStore, ITranscriptionRetryStore
    {
        public bool Full { get; set; }
        public Action<string>? OnWrite { get; set; }

        private void Write(string kind)
        {
            OnWrite?.Invoke(kind);
            if (Full) throw new IOException("disk full");
        }

        public Task<Transcript?> GetAsync(Guid id, CancellationToken cancellationToken = default) => inner.GetAsync(id, cancellationToken);
        public Task AddAsync(Transcript transcript, CancellationToken cancellationToken = default)
        {
            Write("add");
            return inner.AddAsync(transcript, cancellationToken);
        }
        public Task<bool> UpdateAsync(Transcript transcript, CancellationToken cancellationToken = default)
        {
            Write("update");
            return inner.UpdateAsync(transcript, cancellationToken);
        }
        public Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken = default)
        {
            Write("delete");
            return inner.DeleteAsync(id, cancellationToken);
        }
        public Task<HistoryRetryStartResult> TryBeginRetryAsync(Guid id, DateTime retryDateUtc, CancellationToken cancellationToken = default)
        {
            Write("claim");
            return inner.TryBeginRetryAsync(id, retryDateUtc, cancellationToken);
        }
    }

    private sealed class FakeRecorder : IAudioRecorder
    {
        public event EventHandler<float>? AudioLevelChanged { add { } remove { } }
        public PlatformError? Failure { get; set; }
        public bool HeaderWritten { get; set; } = true;
        public bool Silent { get; set; }
        public string? RecordingPath { get; set; }
        public bool IsRecording { get; private set; }
        public TimeSpan Duration => TimeSpan.FromSeconds(2);
        public PlatformResult Start(AudioRecordingOptions options)
        {
            App.WriteAudio(RecordingPath!, HeaderWritten, Silent);
            IsRecording = true;
            return PlatformResult.Success();
        }
        /// <summary>The capture ends by itself; nobody has pressed Stop yet.</summary>
        public void BreakOff() => IsRecording = false;
        public PlatformResult<string> Stop()
        {
            IsRecording = false;
            return Failure is { } error
                ? PlatformResult<string>.Failure(error.Code, error.Message)
                : PlatformResult<string>.Success(RecordingPath!);
        }
        public void Dispose() { }
    }

    /// <summary>Stands in for the M4A step: a new file beside the WAV.</summary>
    private sealed class CopyTransformer : ICompletedAudioTransformer
    {
        public Task<PlatformResult<string>> TransformAsync(string path, CancellationToken cancellationToken = default)
        {
            var destination = Path.ChangeExtension(path, ".m4a");
            File.Copy(path, destination);
            return Task.FromResult(PlatformResult<string>.Success(destination));
        }
    }

    private sealed class Microphone : IAudioInputDeviceService
    {
        public event EventHandler? DevicesChanged { add { } remove { } }
        public PlatformResult<IReadOnlyList<AudioInputDevice>> GetAvailableDevices() =>
            PlatformResult<IReadOnlyList<AudioInputDevice>>.Success([new AudioInputDevice("test", "Test microphone", true)]);
        public void Dispose() { }
    }

    private sealed class AppPaths(string root) : IAppPaths
    {
        public string DataDirectory => root;
        public string ConfigDirectory => root;
        public string CacheDirectory => root;
        public string StateDirectory => root;
        public string LogsDirectory => root;
        public string ModelsDirectory => root;
        public string RecordingsDirectory => Path.Combine(root, "recordings");
        public string RuntimeDirectory => root;
        public string TemporaryDirectory => root;
    }
}
