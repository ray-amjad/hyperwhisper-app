using HyperWhisper.AudioNormalization;
using HyperWhisper.Data.Entities;
using HyperWhisper.FileTranscription;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.PortableApplication.Audio;
using HyperWhisper.PortableApplication.Persistence;
using HyperWhisper.PortableApplication.Transcription;
using HyperWhisper.PortableApplication.ViewModels;
using HyperWhisper.Storage;

/// <summary>
/// A file import whose conversion ended while another job ran was refused as busy: the app deleted
/// the converted copy, dropped the refusal, and the import vanished with no text, no History row and
/// no error. It must wait for the running job and then transcribe by itself.
/// </summary>
/// <remarks>
/// Every case runs on one pumped thread, like the app's UI thread, over the real workflow, view
/// model, importer and SQLite history. Only the microphone, ffmpeg and the speech engine are fakes.
/// </remarks>
static partial class ImportDuringOtherJobTests
{
    public static Task WaitsForDictation(string root) => RunAsync(root, async rig =>
    {
        var import = await rig.ImportConvertedWhileRecordingAsync();
        Check(rig.ViewModel.IsImporting && rig.ViewModel.CanCancel && !rig.ViewModel.CanTranscribeFile,
            "a waiting import was not shown as a running, cancellable import");
        Check(rig.ViewModel.Message.StartsWith("Waiting", StringComparison.Ordinal) && rig.ViewModel.ErrorCode is null,
            $"the user was not told that the import waits (message '{rig.ViewModel.Message}', code '{rig.ViewModel.ErrorCode}')");
        Check(rig.ViewModel.CanStop && rig.Workflow.Snapshot.State == TranscriptionWorkflowState.Recording,
            "the running dictation could not be stopped from Home while the import waited");
        var copy = rig.ImportedCopies().Single();

        var dictation = await rig.ViewModelStopAsync();
        await import.WaitAsync(Rig.Limit);

        Check(dictation is { Status: TranscriptStatus.Completed, Text: "dictated words" },
            $"the dictation was altered: {dictation.Status} '{dictation.Text}'");
        var rows = await rig.History.ListAsync();
        var imported = rows.SingleOrDefault(row => row.AudioFilePath == copy);
        Check(rows.Count == 2 && imported is { Status: TranscriptStatus.Completed, Text: "imported words" },
            $"the import did not reach History after the dictation ({rows.Count} rows)");
        Check(rig.ViewModel is { IsImporting: false, State: "Completed", ErrorCode: null },
            $"the finished import left state {rig.ViewModel.State}/{rig.ViewModel.ErrorCode}");
        Check(File.Exists(copy) && File.Exists(rig.Source), "the import lost its own copy or the user's file");
    });

    public static Task WaitedImportWithKeepOffLeavesNoAudio(string root) => RunAsync(root, async rig =>
    {
        // Both jobs run on their trimmed copy, so the order tells them apart, not the file name.
        rig.Transcriber.Answer = (_, _) => Task.FromResult(PortableTranscriptionResult.Success(
            rig.Transcriber.Paths.Count == 1 ? "dictated words" : "imported words", "test"));
        var import = await rig.ImportConvertedWhileRecordingAsync();
        Check((await rig.Workflow.StopAndTranscribeAsync(new TranscriptionWorkflowRequest())).IsSuccess,
            "the dictation failed");
        await import.WaitAsync(Rig.Limit);

        Check(rig.Transcriber.Paths.Count == 2
            && rig.Transcriber.Paths.All(path => Path.GetFileName(path).StartsWith("vad-", StringComparison.Ordinal)),
            $"the two jobs did not run on trimmed copies ({string.Join(", ", rig.Transcriber.Paths.Select(Path.GetFileName))})");
        var rows = await rig.History.ListAsync();
        Check(rows.Count == 2 && rows.Count(row => row.Text == "imported words") == 1
            && rows.Count(row => row.Text == "dictated words") == 1
            && rows.All(row => row is { Status: TranscriptStatus.Completed, AudioFilePath: null, TrimmedAudioFilePath: null }),
            $"the dictation and the import are not one complete row each without audio ({rows.Count} rows)");
        var left = Directory.GetFiles(rig.Paths.RecordingsDirectory).Select(Path.GetFileName).ToArray();
        Check(left.Length == 0, $"an import that waited left [{string.Join(", ", left)}] in the recordings folder");
        Check(File.Exists(rig.Source), "the import deleted the user's file");
    }, keepAudio: false);

    public static Task WaitsForHistoryRetry(string root) => RunAsync(root, async rig =>
    {
        var retryAudio = Path.Combine(rig.Paths.RecordingsDirectory, "recording-failed.wav");
        File.WriteAllBytes(retryAudio, WaveFixture.Canonical(16_000, 32));
        var failed = new Transcript
        {
            Status = TranscriptStatus.Failed, FailedReason = "expected", Text = "failed", AudioFilePath = retryAudio,
        };
        await rig.History.AddAsync(failed);
        var retryRelease = NewSignal();
        rig.Transcriber.Answer = async (path, token) =>
        {
            if (path == retryAudio) await retryRelease.Task.WaitAsync(token);
            return PortableTranscriptionResult.Success(path == retryAudio ? "retried words" : "imported words", "test");
        };

        var import = rig.ViewModel.TranscribeFileAsync();
        await rig.Normalizer.Entered.Task.WaitAsync(Rig.Limit);
        var retry = rig.Workflow.RetryTranscriptAsync(failed.Id, new TranscriptionWorkflowRequest(SelectedMode: Rig.Mode()));
        await rig.UntilAsync(() => rig.Transcriber.Paths.Contains(retryAudio), "the retry never reached the engine");
        rig.Normalizer.Release.TrySetResult();
        await rig.UntilWaitingAsync(import);

        retryRelease.TrySetResult();
        Check((await retry).IsSuccess, "the History retry was altered by the waiting import");
        await import.WaitAsync(Rig.Limit);
        var rows = await rig.History.ListAsync();
        Check(rows.Count == 2 && rows.All(row => row.Status == TranscriptStatus.Completed)
            && rows.Any(row => row.Text == "imported words"), "the import did not reach History after the retry");
    });

    public static Task CancelWhileWaitingDropsOnlyTheCopy(string root) => RunAsync(root, async rig =>
    {
        var import = await rig.ImportConvertedWhileRecordingAsync();
        var copy = rig.ImportedCopies().Single();

        rig.ViewModel.CancelCommand.Execute(null);
        await import.WaitAsync(Rig.Limit);

        Check(rig.ViewModel is { IsImporting: false, ErrorCode: "audio_import.cancelled" },
            $"cancelling a waiting import showed '{rig.ViewModel.ErrorCode}'");
        Check(!File.Exists(copy) && File.Exists(rig.Source),
            "cancelling a waiting import kept the app's copy or deleted the user's file");
        Check(rig.Workflow.Snapshot.State == TranscriptionWorkflowState.Recording,
            "cancelling the import also cancelled the dictation");
        var dictation = await rig.ViewModelStopAsync();
        Check(dictation.Status == TranscriptStatus.Completed && (await rig.History.ListAsync()).Count == 1
            && !rig.Transcriber.Paths.Contains(copy), "a cancelled import was transcribed or changed the dictation");
    });

    public static Task LosingTheRaceWaitsAgain(string root) => RunAsync(root, async rig =>
    {
        var import = await rig.ImportConvertedWhileRecordingAsync();
        var copy = rig.ImportedCopies().Single();
        // The next dictation starts in the same instant the first one ends, before the import can.
        var restarted = false;
        rig.Workflow.Changed += (_, _) =>
        {
            if (restarted || rig.Workflow.Snapshot.State != TranscriptionWorkflowState.Completed) return;
            restarted = true;
            _ = rig.Workflow.StartRecordingAsync();
        };
        await rig.ViewModelStopAsync();
        Check(restarted && rig.Workflow.Snapshot.State == TranscriptionWorkflowState.Recording,
            "the second dictation did not win the race");
        var changes = 0;
        rig.Workflow.Changed += (_, _) => Interlocked.Increment(ref changes);
        await Task.Delay(300);
        Check(!import.IsCompleted && File.Exists(copy) && rig.ViewModel.IsImporting
            && rig.ViewModel.Message.StartsWith("Waiting", StringComparison.Ordinal),
            $"an import that lost the race did not wait again ({rig.ViewModel.State}: {rig.ViewModel.Message})");
        Check(changes <= 5, $"the waiting import polled the workflow in a hot loop ({changes} changes in 300 ms)");

        await rig.ViewModelStopAsync(expectedRows: 2);
        await import.WaitAsync(Rig.Limit);
        var rows = await rig.History.ListAsync();
        Check(rows.Count == 3 && rows.All(row => row.Status == TranscriptStatus.Completed)
            && rows.Count(row => row.Text == "imported words") == 1, $"a job was lost or repeated ({rows.Count} rows)");
    });

    public static Task ClosingWhileWaitingEndsCleanly(string root) => RunAsync(root, async rig =>
    {
        var import = await rig.ImportConvertedWhileRecordingAsync();
        var copy = rig.ImportedCopies().Single();

        rig.ViewModel.Dispose();

        Check(!File.Exists(copy), "closing the app while an import waited left its copy behind");
        Check(File.Exists(rig.Source), "closing the app deleted the user's file");
        await import.WaitAsync(Rig.Limit);
        Check(rig.Transcriber.Paths.Count == 0 && (await rig.History.ListAsync()).Count == 0,
            "an import started while the app closed");
    });

    public static Task WaitsForCancelledJobToUnwind(string root) => RunAsync(root, async rig =>
    {
        var engineRelease = NewSignal();
        rig.Transcriber.Answer = async (path, _) =>
        {
            // A local engine ends its current pass before it reacts to a cancel.
            if (Rig.IsDictation(path)) await engineRelease.Task;
            return PortableTranscriptionResult.Success(Rig.IsDictation(path) ? "dictated words" : "imported words", "test");
        };
        var import = rig.ViewModel.TranscribeFileAsync();
        await rig.Normalizer.Entered.Task.WaitAsync(Rig.Limit);
        await rig.Workflow.StartRecordingAsync();
        var dictation = rig.Workflow.StopAndTranscribeAsync(new TranscriptionWorkflowRequest());
        await rig.UntilAsync(() => rig.Transcriber.Paths.Any(Rig.IsDictation), "the dictation never reached the engine");
        rig.Normalizer.Release.TrySetResult();
        await rig.UntilWaitingAsync(import);
        await rig.Workflow.CancelAsync();
        await Task.Delay(100);
        Check(!rig.Transcriber.Paths.Any(path => !Rig.IsDictation(path)) && rig.ViewModel.IsImporting,
            "the import started while the cancelled job still ran, whose end then marks the import cancelled");
        engineRelease.TrySetResult();
        Check((await dictation).Failure?.Code == PortableTranscriptionErrorCode.Cancelled, "the dictation was not cancelled");
        await import.WaitAsync(Rig.Limit);
        Check((await rig.History.ListAsync()).Single() is { Status: TranscriptStatus.Completed, Text: "imported words" }
            && rig.ViewModel.State == "Completed", "the import was lost after a cancelled job");
    });

    public static Task OtherRefusalReachesTheUser(string root) => RunAsync(root, async rig =>
    {
        var import = await rig.ImportConvertedWhileRecordingAsync();
        await rig.ViewModelStopAsync(beforeFinish: () => rig.Transcriber.Available = false);
        await import.WaitAsync(Rig.Limit);
        Check(rig.ViewModel is { IsImporting: false, ErrorCode: "workflow.backend_unavailable" }
            && !string.IsNullOrWhiteSpace(rig.ViewModel.Message) && File.Exists(rig.Source),
            $"a refused import showed '{rig.ViewModel.ErrorCode}: {rig.ViewModel.Message}'");
    });

    public static Task LateStopLeavesTheRunningImport(string root) => RunAsync(root, async rig =>
    {
        var importRelease = NewSignal();
        rig.Transcriber.Answer = async (path, token) =>
        {
            if (!Rig.IsDictation(path)) await importRelease.Task.WaitAsync(token);
            return PortableTranscriptionResult.Success(Rig.IsDictation(path) ? "dictated words" : "imported words", "test");
        };
        var import = await rig.ImportConvertedWhileRecordingAsync();
        await rig.ViewModelStopAsync();
        await rig.UntilAsync(() => rig.Transcriber.Paths.Any(path => !Rig.IsDictation(path)), "the import never reached the engine");

        var late = await rig.Workflow.StopAndTranscribeAsync(new TranscriptionWorkflowRequest());
        Check(!late.IsSuccess && late.WorkflowErrorCode == "workflow.not_recording", $"a late stop answered '{late.WorkflowErrorCode}'");
        Check(rig.Workflow.Snapshot is { State: TranscriptionWorkflowState.Transcribing, ErrorCode: null },
            $"a late stop set the running import to {rig.Workflow.Snapshot.State}/{rig.Workflow.Snapshot.ErrorCode}");
        Check((await rig.Workflow.StartRecordingAsync()).WorkflowErrorCode == TranscriptionWorkflow.BusyErrorCode,
            "a recording started over the running import");

        importRelease.TrySetResult();
        await import.WaitAsync(Rig.Limit);
        Check((await rig.History.ListAsync()).Count(row => row.Text == "imported words") == 1, "the import has not one row");
        // With nothing running the refusal is still shown.
        await rig.Workflow.StopAndTranscribeAsync(new TranscriptionWorkflowRequest());
        Check(rig.Workflow.Snapshot.ErrorCode == "workflow.not_recording", "a stop with nothing running lost its message");
    });

    public static Task DirectFileBusyRefusalIsShown(string root) => RunAsync(root, async rig =>
    {
        using var direct = new TranscriptionWorkflowViewModel(
            rig.Workflow, () => new TranscriptionWorkflowRequest(SelectedMode: Rig.Mode())) { FilePath = rig.Source };
        await rig.Workflow.StartRecordingAsync();
        await direct.TranscribeFileAsync();
        Check(direct.ErrorCode == "workflow.busy" && direct.Message.Contains("already active", StringComparison.Ordinal),
            $"a busy refusal of a file without an import copy was dropped ('{direct.ErrorCode}')");
        Check(rig.Workflow.Snapshot.State == TranscriptionWorkflowState.Recording, "the refusal altered the dictation");
        await rig.Workflow.CancelAsync();
    });

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static Task RunAsync(string root, Func<Rig, Task> body, bool keepAudio = true, bool lane = false)
    {
        PumpedThread.Run(async () =>
        {
            using var rig = await Rig.CreateAsync(Path.Combine(root, Guid.NewGuid().ToString("N")), keepAudio, lane);
            await body(rig);
        });
        return Task.CompletedTask;
    }

    private sealed partial class Rig : IDisposable
    {
        public static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
        public required TestPaths Paths { get; init; }
        public required string Source { get; init; }
        public required HistoryRepository History { get; init; }
        public required TranscriptionWorkflow Workflow { get; init; }
        /// <summary>Where files run: the same workflow, or its file lane.</summary>
        public required TranscriptionWorkflow Files { get; init; }
        public required FileJobGate? Gate { get; init; }
        public required TranscriptionWorkflowViewModel ViewModel { get; init; }
        public required GatedNormalizer Normalizer { get; init; }
        public required ScriptedTranscriber Transcriber { get; init; }

        public static async Task<Rig> CreateAsync(string directory, bool keepAudio, bool lane)
        {
            var paths = new TestPaths(directory);
            Directory.CreateDirectory(paths.RecordingsDirectory);
            var database = new ApplicationDb(paths);
            await database.MigrateAsync();
            var history = new HistoryRepository(database, paths);
            var source = Path.Combine(directory, "picked by the user.mp3");
            File.WriteAllBytes(source, [1, 2, 3]);
            var transcriber = new ScriptedTranscriber();
            var normalizer = new GatedNormalizer();
            var workflow = new TranscriptionWorkflow(
                new WritingRecorder(paths.RecordingsDirectory), new OneMicrophone(), transcriber, history,
                audioRetention: keepAudio ? null : new CompletedAudioRetention(
                    () => false, new PortableStorageLifecycleService(paths, new UnixPrivateFiles())),
                audioPreprocessor: keepAudio ? null : new PortableWaveVoiceActivityTrimmer(
                    new EveryOtherWindow(), minimumDurationSeconds: 1),
                retryAudioImport: new DurableAudioImportService(new UnixPrivateFiles(), paths, normalizer: normalizer));
            workflow.RefreshDevices();
            var gate = lane ? new FileJobGate() : null;
            var files = lane ? workflow.CreateFileLane() : workflow;
            var viewModel = new TranscriptionWorkflowViewModel(
                workflow, () => new TranscriptionWorkflowRequest(SelectedMode: Mode()),
                new DurableAudioImportService(new UnixPrivateFiles(), paths, normalizer: normalizer),
                new PortableFileTranscriptionPreflight(
                    new StreamingFileAudioMetadataSource(), new FakeReadiness(), new FakeCredentials()),
                fileLane: files, fileJobs: gate)
            { FilePath = source };
            return new()
            {
                Paths = paths, Source = source, History = history, Workflow = workflow, Files = files, Gate = gate, ViewModel = viewModel,
                Normalizer = normalizer, Transcriber = transcriber,
            };
        }

        public static Mode Mode() => new()
        {
            Name = "Local", ProviderType = "local", LocalEngine = "whisper", Model = "base", ModelType = "base", Language = "en",
        };

        public static bool IsDictation(string path) =>
            Path.GetFileName(path).StartsWith("recording-", StringComparison.Ordinal);

        public IReadOnlyList<string> ImportedCopies() =>
            Directory.GetFiles(Paths.RecordingsDirectory).Where(path => !IsDictation(path)).ToArray();

        /// <summary>A dictation that starts during the conversion and still records when it ends.</summary>
        public async Task<Task> ImportConvertedWhileRecordingAsync()
        {
            var import = ViewModel.TranscribeFileAsync();
            await Normalizer.Entered.Task.WaitAsync(Limit);
            Check((await Workflow.StartRecordingAsync()).IsSuccess, "the dictation did not start during the import");
            Normalizer.Release.TrySetResult();
            await UntilWaitingAsync(import);
            return import;
        }

        public async Task UntilWaitingAsync(Task import)
        {
            await UntilAsync(() => import.IsCompleted || ViewModel.Message.StartsWith("Waiting", StringComparison.Ordinal),
                $"the import neither ended nor waited ({ViewModel.State}: {ViewModel.Message})");
            Check(!import.IsCompleted,
                $"the import ended while another job ran: {ImportedCopies().Count} copies left, "
                + $"{(await History.ListAsync()).Count(row => row.Text == "imported words")} transcribed, "
                + $"error shown: '{ViewModel.ErrorCode}'");
        }

        /// <summary>Stops the recording and returns its History row.</summary>
        public async Task<Transcript> ViewModelStopAsync(int expectedRows = 1, Action? beforeFinish = null)
        {
            var previous = Transcriber.Answer;
            if (beforeFinish is not null)
                Transcriber.Answer = (path, token) => { beforeFinish(); return previous(path, token); };
            var result = await Workflow.StopAndTranscribeAsync(new TranscriptionWorkflowRequest());
            Check(result.IsSuccess, $"the dictation failed: {result.Failure?.Message}");
            var rows = (await History.ListAsync()).Where(row => row.AudioFilePath is { } path && IsDictation(path)).ToArray();
            Check(rows.Length == expectedRows, $"expected {expectedRows} dictation rows, found {rows.Length}");
            return rows[0];
        }

        public async Task UntilAsync(Func<bool> condition, string message)
        {
            var deadline = DateTime.UtcNow + Limit;
            while (!condition())
            {
                Check(DateTime.UtcNow < deadline, message);
                await Task.Delay(5);
            }
        }

        public void Dispose()
        {
            ViewModel.Dispose();
            Workflow.Dispose();
        }
    }

    private sealed class ScriptedTranscriber : IRecordedAudioTranscriber
    {
        private readonly List<string> _paths = [];
        public IReadOnlyList<string> Paths { get { lock (_paths) return [.. _paths]; } }
        public bool Available { get; set; } = true;
        public TranscriptionBackendCapability Capability => new(Available, "test", Available ? null : "The engine went away.");
        public Func<string, CancellationToken, Task<PortableTranscriptionResult>> Answer { get; set; } =
            (path, _) => Task.FromResult(PortableTranscriptionResult.Success(
                Rig.IsDictation(path) ? "dictated words" : "imported words", "test"));
        public Task<PortableTranscriptionResult> TranscribeAsync(
            string audioPath, TranscriptionWorkflowRequest request, CancellationToken cancellationToken = default)
        { lock (_paths) _paths.Add(audioPath); return Answer(audioPath, cancellationToken); }
        public Task<PortableTranscriptionResult> TranscribeAsync(
            string audioPath, string? language, CancellationToken cancellationToken = default) =>
            TranscribeAsync(audioPath, new TranscriptionWorkflowRequest(language), cancellationToken);
    }

    private sealed class GatedNormalizer : IAudioNormalizationService
    {
        public TaskCompletionSource Entered { get; } = NewSignal();
        public TaskCompletionSource Release { get; } = NewSignal();
        public async Task<PlatformResult<string>> NormalizeAsync(
            string sourcePath, string destinationDirectory,
            IProgress<AudioNormalizationProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return await new FakeNormalizer { OutputDataBytes = 64_000 }.NormalizeAsync(sourcePath, destinationDirectory, progress, cancellationToken);
        }
    }

    private sealed class WritingRecorder(string directory) : IAudioRecorder
    {
        public event EventHandler<float>? AudioLevelChanged { add { } remove { } }
        public bool IsRecording { get; private set; }
        public TimeSpan Duration => TimeSpan.FromSeconds(1);
        public PlatformResult Start(AudioRecordingOptions options) { IsRecording = true; return PlatformResult.Success(); }
        public PlatformResult<string> Stop()
        {
            IsRecording = false;
            var path = Path.Combine(directory, $"recording-{Guid.NewGuid():N}.wav");
            File.WriteAllBytes(path, WaveFixture.Canonical(16_000, 64_000));
            return PlatformResult<string>.Success(path);
        }
        public void Dispose() { }
    }

    private sealed class OneMicrophone : IAudioInputDeviceService
    {
        public event EventHandler? DevicesChanged { add { } remove { } }
        public PlatformResult<IReadOnlyList<AudioInputDevice>> GetAvailableDevices() =>
            PlatformResult<IReadOnlyList<AudioInputDevice>>.Success([new AudioInputDevice("mic", "Microphone", true)]);
        public void Dispose() { }
    }

    /// <summary>One thread that runs its posted callbacks in order, like Avalonia's dispatcher.</summary>
    private sealed class PumpedThread : SynchronizationContext
    {
        private readonly System.Collections.Concurrent.BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = new();
        public override void Post(SendOrPostCallback d, object? state)
        {
            try { _queue.Add((d, state)); }
            catch (InvalidOperationException) { /* The case is over. */ }
        }

        public static void Run(Func<Task> body)
        {
            var previous = Current;
            var context = new PumpedThread();
            SetSynchronizationContext(context);
            try
            {
                var task = body();
                _ = task.ContinueWith(_ => context._queue.CompleteAdding(), TaskScheduler.Default);
                foreach (var (callback, state) in context._queue.GetConsumingEnumerable()) callback(state);
                task.GetAwaiter().GetResult();
            }
            finally { SetSynchronizationContext(previous); }
        }
    }
}
