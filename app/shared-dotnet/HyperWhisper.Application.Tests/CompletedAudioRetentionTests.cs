using System.Buffers.Binary;
using HyperWhisper.Data.Entities;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.Platform.Abstractions.Audio;
using HyperWhisper.PortableApplication.Audio;
using HyperWhisper.PortableApplication.Persistence;
using HyperWhisper.PortableApplication.Transcription;
using HyperWhisper.Storage;

/// <summary>
/// "Keep audio files" off: a completed transcription leaves no app-owned audio, the silence-trimmed
/// copy included, and no path leaves a trimmed copy that no History row points at. Real history
/// store, real storage service and the real trimmer, so the files are the ones the app writes.
/// </summary>
static class CompletedAudioRetentionTests
{
    public static async Task RunAsync(string root)
    {
        (string Name, Func<Task> Run)[] cases =
        [
            ("keep off: a completed dictation leaves no audio", () => CompletedLeavesNothing(root, Entry.Live)),
            ("keep off: a completed import leaves no audio", () => CompletedLeavesNothing(root, Entry.Import)),
            ("keep off: a completed Local API upload leaves no audio", () => CompletedLeavesNothing(root, Entry.LocalApi)),
            ("keep off: a completed History retry leaves no audio", () => CompletedRetryLeavesNothing(root)),
            ("keep off: a completed retry without trimming leaves no audio", () => CompletedRetryWithoutTrimming(root)),
            ("keep off: a file outside the recordings folder is kept", () => ExternalFileIsKept(root)),
            ("keep off: a failed dictation keeps its audio for a retry", () => FailedDictationKeepsAudio(root)),
            ("keep off: a dictation whose save fails keeps its audio", () => FailedSaveKeepsAudio(root, Entry.Live)),
            ("keep off: an import whose save fails keeps its audio", () => FailedSaveKeepsAudio(root, Entry.Import)),
            ("keep off: a retry whose save fails keeps its audio", () => FailedRetrySaveKeepsAudio(root, cancel: false)),
            ("keep off: a retry cancelled during its save keeps its audio", () => FailedRetrySaveKeepsAudio(root, cancel: true)),
            ("keep off: a cancel after the save keeps the transcript", () => CancelAfterSaveKeepsTranscript(root)),
            ("keep on: both files stay after a dictation", () => KeepOnKeepsBoth(root)),
            ("keep on: a retry removes the trimmed copy it replaces", () => RetryReplacesTrimmed(root)),
            ("a cancelled dictation deletes its trimmed copy", () => CancelledLeavesNothing(root, Entry.Live)),
            ("a cancelled import can be retried", () => CancelledImportCanBeRetried(root)),
            ("a cancelled retry keeps the recording and no trimmed copy", () => CancelledRetryKeepsOnlyRecording(root)),
            ("a failed import can be retried, with Keep audio off too", () => FailedImportCanBeRetried(root)),
            ("a failed import whose failure cannot be saved keeps its audio", () => FailedImportUnsavedKeepsAudio(root)),
            ("a row deleted while transcribing leaves no trimmed copy", () => DeletedRowLeavesNoTrimmed(root)),
            ("a trimmed copy whose save fails is not orphaned", () => UnsavedTrimmedIsNotOrphaned(root)),
            ("a retry that cannot release the old trimmed copy does not orphan it", () => UnreleasedTrimmedIsNotOrphaned(root)),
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
            catch (Exception exception) when (exception is InvalidOperationException or TimeoutException)
            {
                failures.Add(test.Name);
                Console.WriteLine($"FAIL {test.Name}: {exception.Message}");
            }
        }
        Check(failures.Count == 0, $"{failures.Count}/{cases.Length} completed-audio retention tests failed");
        Console.WriteLine("Completed-audio retention tests passed.");
    }

    private enum Entry { Live, Import, LocalApi }

    private static async Task CompletedLeavesNothing(string root, Entry entry)
    {
        using var app = await App.CreateAsync(root, keepAudio: false);
        var result = await app.TranscribeAsync(entry);
        Check(result.IsSuccess && app.SawTrimmedCopy, "the transcription did not complete on a trimmed copy");
        await app.CheckRow(TranscriptStatus.Completed, audio: null, trimmed: null);
        app.CheckFiles();
    }

    private static async Task CompletedRetryLeavesNothing(string root)
    {
        using var app = await App.CreateAsync(root, keepAudio: false);
        var row = await app.AddFailedRowAsync();
        var result = await app.RetryAsync(row);
        Check(result.IsSuccess && app.SawTrimmedCopy, "the retry did not complete on a trimmed copy");
        await app.CheckRow(TranscriptStatus.Completed, audio: null, trimmed: null);
        app.CheckFiles();
    }

    private static async Task CompletedRetryWithoutTrimming(string root)
    {
        using var app = await App.CreateAsync(root, keepAudio: false, trim: false);
        var result = await app.RetryAsync(await app.AddFailedRowAsync());
        Check(result.IsSuccess, "the retry did not complete");
        await app.CheckRow(TranscriptStatus.Completed, audio: null, trimmed: null);
        app.CheckFiles();
    }

    private static async Task ExternalFileIsKept(string root)
    {
        using var app = await App.CreateAsync(root, keepAudio: false, trim: false);
        var picked = app.WriteAudio(Path.Combine(app.Root, "picked.wav"));
        var direct = await app.Workflow.TranscribeFileAsync(picked, App.Request());
        Check(direct.IsSuccess && File.Exists(picked), "a completed transcription deleted the user's own file");
        await app.CheckRow(TranscriptStatus.Completed, audio: picked, trimmed: null);
        await app.History.DeleteAsync((await app.History.ListAsync()).Single().Id);

        var row = new Transcript { Text = "failed", Status = TranscriptStatus.Failed, AudioFilePath = picked };
        await app.History.AddAsync(row);
        var retried = await app.RetryAsync(row);
        Check(retried.IsSuccess && File.Exists(picked), "a completed retry deleted the user's own file");
        await app.CheckRow(TranscriptStatus.Completed, audio: picked, trimmed: null);
    }

    private static async Task FailedDictationKeepsAudio(string root)
    {
        using var app = await App.CreateAsync(root, keepAudio: false);
        app.Transcribe = _ => Task.FromResult(PortableTranscriptionResult.Failed(
            PortableTranscriptionErrorCode.TranscriptionFailed, "expected"));
        Check(!(await app.TranscribeAsync(Entry.Live)).IsSuccess, "the failing dictation succeeded");
        var row = (await app.History.ListAsync()).Single();
        Check(row.Status == TranscriptStatus.Failed && row.AudioFilePath == app.Recording && File.Exists(app.Recording),
            "a failed dictation lost the recording it needs for a retry");
        await app.CheckNoOrphans();

        app.Transcribe = App.Succeed;
        Check((await app.RetryAsync(row)).IsSuccess, "the failed dictation could not be retried");
        await app.CheckRow(TranscriptStatus.Completed, audio: null, trimmed: null);
        app.CheckFiles();
    }

    private static async Task FailedSaveKeepsAudio(string root, Entry entry)
    {
        using var app = await App.CreateAsync(root, keepAudio: false);
        app.Store.OnUpdate = row => row.Status == TranscriptStatus.Completed ? throw new IOException("disk full") : true;
        Check(!(await app.TranscribeAsync(entry)).IsSuccess, "a failed save was reported as a success");
        var row = (await app.History.ListAsync()).Single();
        Check(row.Status == TranscriptStatus.Failed && row.AudioFilePath is not null && File.Exists(row.AudioFilePath),
            $"a failed save lost the audio (row audio '{row.AudioFilePath}')");
        await app.CheckNoOrphans();

        app.Store.OnUpdate = null;
        Check((await app.RetryAsync(row)).IsSuccess, "the unsaved transcription could not be retried");
        app.CheckFiles();
    }

    private static async Task FailedRetrySaveKeepsAudio(string root, bool cancel)
    {
        using var app = await App.CreateAsync(root, keepAudio: false);
        var row = await app.AddFailedRowAsync();
        app.Store.OnUpdate = saving =>
        {
            if (saving.Status != TranscriptStatus.Completed) return true;
            if (!cancel) throw new IOException("disk full");
            _ = app.Workflow.CancelAsync();
            throw new OperationCanceledException();
        };
        Check(!(await app.RetryAsync(row)).IsSuccess, "a failed retry save was reported as a success");
        var saved = (await app.History.ListAsync()).Single();
        Check(saved.Status == TranscriptStatus.Failed && saved.AudioFilePath == row.AudioFilePath && File.Exists(row.AudioFilePath),
            $"a failed retry save lost the audio (row audio '{saved.AudioFilePath}')");
        await app.CheckNoOrphans();
    }

    private static async Task CancelAfterSaveKeepsTranscript(string root)
    {
        using var app = await App.CreateAsync(root, keepAudio: false);
        app.Store.AfterUpdate = row =>
        {
            if (row.Status == TranscriptStatus.Completed) _ = app.Workflow.CancelAsync();
        };
        var result = await app.TranscribeAsync(Entry.Live);
        Check(result.IsSuccess, "a transcript that was already saved was thrown away by a late cancel");
        await app.CheckRow(TranscriptStatus.Completed, audio: null, trimmed: null);
        app.CheckFiles();
    }

    private static async Task KeepOnKeepsBoth(string root)
    {
        using var app = await App.CreateAsync(root, keepAudio: true);
        Check((await app.TranscribeAsync(Entry.Live)).IsSuccess, "the dictation did not complete");
        var row = (await app.History.ListAsync()).Single();
        Check(row.AudioFilePath == app.Recording && row.TrimmedAudioFilePath is not null, "Keep audio on dropped a path");
        app.CheckFiles(row.AudioFilePath, row.TrimmedAudioFilePath);
    }

    private static async Task RetryReplacesTrimmed(string root)
    {
        using var app = await App.CreateAsync(root, keepAudio: true);
        var row = await app.AddFailedRowAsync();
        Check((await app.RetryAsync(row)).IsSuccess, "the retry did not complete");
        var saved = (await app.History.ListAsync()).Single();
        Check(saved.AudioFilePath == row.AudioFilePath && saved.TrimmedAudioFilePath is not null
            && saved.TrimmedAudioFilePath != row.TrimmedAudioFilePath, "the retry did not record its own trimmed copy");
        app.CheckFiles(saved.AudioFilePath, saved.TrimmedAudioFilePath);
    }

    private static async Task CancelledLeavesNothing(string root, Entry entry)
    {
        using var app = await App.CreateAsync(root, keepAudio: true);
        await app.CancelWhileTranscribing(() => app.TranscribeAsync(entry));
        Check((await app.History.ListAsync()).Count == 0, "a cancelled transcription left a History row");
        app.CheckFiles();
    }

    private static async Task CancelledRetryKeepsOnlyRecording(string root)
    {
        using var app = await App.CreateAsync(root, keepAudio: true);
        var row = await app.AddFailedRowAsync();
        await app.CancelWhileTranscribing(() => app.RetryAsync(row));
        await app.CheckRow(TranscriptStatus.Failed, audio: row.AudioFilePath, trimmed: null);
        app.CheckFiles(row.AudioFilePath);
    }

    private static async Task CancelledImportCanBeRetried(string root)
    {
        using var app = await App.CreateAsync(root, keepAudio: true);
        await app.CancelWhileTranscribing(() => app.TranscribeAsync(Entry.Import));
        await RetryKeptImport(app);
    }

    private static async Task RetryKeptImport(App app)
    {
        var row = (await app.History.ListAsync()).Single();
        Check(row.Status == TranscriptStatus.Failed && File.Exists(row.AudioFilePath), $"the file cannot be retried: {row.Status}, '{row.AudioFilePath}'");
        await app.CheckNoOrphans();
        app.Transcribe = _ => Task.FromResult(PortableTranscriptionResult.Success("words", "Test"));
        Check((await app.RetryAsync(row)).IsSuccess, "the retry did not complete");
        Check((await app.History.ListAsync()).Single().Status == TranscriptStatus.Completed, "the retry made another row");
        await app.CheckNoOrphans();
    }

    private static async Task FailedImportCanBeRetried(string root)
    {
        using var app = await App.CreateAsync(root, keepAudio: false);
        app.Transcribe = _ => Task.FromResult(PortableTranscriptionResult.Failed(
            PortableTranscriptionErrorCode.TranscriptionFailed, "expected"));
        Check(!(await app.TranscribeAsync(Entry.Import)).IsSuccess, "the failing import succeeded");
        await RetryKeptImport(app);
        app.CheckFiles();
    }

    private static async Task FailedImportUnsavedKeepsAudio(string root)
    {
        using var app = await App.CreateAsync(root, keepAudio: true);
        app.Transcribe = _ => Task.FromResult(PortableTranscriptionResult.Failed(
            PortableTranscriptionErrorCode.TranscriptionFailed, "expected"));
        app.Store.OnUpdate = row => row.Status == TranscriptStatus.Failed ? throw new IOException("disk full") : true;
        Check(!(await app.TranscribeAsync(Entry.Import)).IsSuccess, "the failing import succeeded");
        // The saved row still names the copy, and the next start turns it into a failed row to retry.
        var row = (await app.History.ListAsync()).Single();
        Check(row.AudioFilePath is not null && File.Exists(row.AudioFilePath), "a saved row points at audio that was deleted");
        await app.CheckNoOrphans();
    }

    private static async Task DeletedRowLeavesNoTrimmed(string root)
    {
        using var app = await App.CreateAsync(root, keepAudio: true);
        app.Transcribe = async _ =>
        {
            await app.History.DeleteAsync((await app.History.ListAsync()).Single().Id);
            return PortableTranscriptionResult.Success("words", "Test");
        };
        Check(!(await app.TranscribeAsync(Entry.Import)).IsSuccess, "a transcription without a row was reported as saved");
        app.CheckFiles();
    }

    private static async Task UnsavedTrimmedIsNotOrphaned(string root)
    {
        using var app = await App.CreateAsync(root, keepAudio: true);
        app.Store.OnUpdate = row => row.Status == TranscriptStatus.Processing ? throw new IOException("busy") : true;
        Check((await app.TranscribeAsync(Entry.Live)).IsSuccess, "a failed trim bookkeeping save failed the dictation");
        await app.CheckNoOrphans();
    }

    private static async Task UnreleasedTrimmedIsNotOrphaned(string root)
    {
        using var app = await App.CreateAsync(root, keepAudio: true);
        var row = await app.AddFailedRowAsync();
        app.Store.OnUpdate = saving => saving.Status == TranscriptStatus.Processing ? throw new IOException("busy") : true;
        Check((await app.RetryAsync(row)).IsSuccess, "a failed bookkeeping save failed the retry");
        await app.CheckNoOrphans();
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class App : IDisposable
    {
        private readonly Recorder _recorder;

        private App(string root, HistoryRepository history, string recordings, bool keepAudio, bool trim, IAppPaths paths)
        {
            Root = root;
            Recordings = recordings;
            History = history;
            Store = new HookedStore(history);
            Recording = Path.Combine(recordings, $"recording-{Guid.NewGuid():N}.wav");
            _recorder = new Recorder(Recording);
            Workflow = new TranscriptionWorkflow(
                _recorder, new Microphone(), new Transcriber(this), Store,
                audioRetention: new CompletedAudioRetention(
                    () => keepAudio, new PortableStorageLifecycleService(paths, new DiskFiles())),
                audioPreprocessor: trim
                    ? new PortableWaveVoiceActivityTrimmer(new PcmEnergyVoiceActivityDetector(), minimumDurationSeconds: 1)
                    : null);
            Workflow.RefreshDevices();
        }

        public string Root { get; }
        public string Recordings { get; }
        public string Recording { get; }
        public HistoryRepository History { get; }
        public HookedStore Store { get; }
        public TranscriptionWorkflow Workflow { get; }
        public bool SawTrimmedCopy { get; private set; }
        public Func<CancellationToken, Task<PortableTranscriptionResult>> Transcribe { get; set; } = Succeed;

        public static Task<PortableTranscriptionResult> Succeed(CancellationToken cancellationToken) =>
            Task.FromResult(PortableTranscriptionResult.Success("words", "Test"));

        public static TranscriptionWorkflowRequest Request() => new(SelectedMode: new Mode { Name = "Test", Language = "en" });

        public static async Task<App> CreateAsync(string parent, bool keepAudio, bool trim = true)
        {
            var root = Path.Combine(parent, Guid.NewGuid().ToString("N"));
            var paths = new Paths(root);
            Directory.CreateDirectory(paths.RecordingsDirectory);
            var database = new ApplicationDb(paths);
            await database.MigrateAsync();
            return new(root, new HistoryRepository(database, paths), paths.RecordingsDirectory, keepAudio, trim, paths);
        }

        public async Task<PortableTranscriptionResult> TranscribeAsync(Entry entry)
        {
            if (entry == Entry.Live)
            {
                WriteAudio(Recording);
                await Workflow.StartRecordingAsync();
                return await Workflow.StopAndTranscribeAsync(Request());
            }
            var prefix = entry == Entry.Import ? "import" : "local-api";
            var path = WriteAudio(Path.Combine(Recordings, $"{prefix}-{Guid.NewGuid():N}.wav"));
            return entry == Entry.Import
                ? await Workflow.TranscribeOwnedFileAsync(path, Request())
                : await Workflow.TranscribeFileAsync(path, Request());
        }

        /// <summary>A failed dictation as an earlier run leaves it: recording plus trimmed copy.</summary>
        public async Task<Transcript> AddFailedRowAsync()
        {
            var row = new Transcript
            {
                Text = "Transcription failed: earlier", FailedReason = "earlier", Status = TranscriptStatus.Failed,
                AudioFilePath = WriteAudio(Recording),
                TrimmedAudioFilePath = WriteAudio(Path.Combine(Recordings, $"vad-{Guid.NewGuid():N}.wav")),
            };
            await History.AddAsync(row);
            return row;
        }

        public Task<PortableTranscriptionResult> RetryAsync(Transcript row) => Workflow.RetryTranscriptAsync(row.Id, Request());

        public async Task CancelWhileTranscribing(Func<Task<PortableTranscriptionResult>> start)
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Transcribe = async token =>
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                throw new InvalidOperationException("unreachable");
            };
            var running = start();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Check(SawTrimmedCopy, "the cancelled transcription had no trimmed copy");
            await Workflow.CancelAsync();
            Check((await running).Failure?.Code == PortableTranscriptionErrorCode.Cancelled, "the transcription was not cancelled");
        }

        public async Task CheckRow(TranscriptStatus status, string? audio, string? trimmed)
        {
            var row = (await History.ListAsync()).Single();
            Check(row.Status == status && row.AudioFilePath == audio && row.TrimmedAudioFilePath == trimmed,
                $"row is {row.Status}, audio '{Name(row.AudioFilePath)}', trimmed '{Name(row.TrimmedAudioFilePath)}'; "
                + $"want {status}, '{Name(audio)}', '{Name(trimmed)}'");
        }

        public void CheckFiles(params string?[] expected)
        {
            var left = Directory.GetFiles(Recordings).Order(StringComparer.Ordinal).ToArray();
            Check(left.SequenceEqual(expected.Order(StringComparer.Ordinal)),
                $"the recordings folder holds [{string.Join(", ", left.Select(Name))}], want [{string.Join(", ", expected.Select(Name))}]");
        }

        public async Task CheckNoOrphans()
        {
            var named = (await History.ListAsync()).SelectMany(row => new[] { row.AudioFilePath, row.TrimmedAudioFilePath }).ToHashSet();
            var orphans = Directory.GetFiles(Recordings).Where(file => !named.Contains(file)).Select(Name).ToArray();
            Check(orphans.Length == 0, $"no History row points at [{string.Join(", ", orphans)}]");
        }

        /// <summary>Two seconds of 16 kHz mono PCM: one of tone, one of silence for the trimmer to drop.</summary>
        public string WriteAudio(string path)
        {
            const int samples = 32_000;
            using var stream = File.Create(path);
            CanonicalPcmWave.WriteHeader(stream, new(16_000, 1, 16, samples * 2), samples * 2);
            var data = new byte[samples * 2];
            for (var index = 0; index < samples / 2; index++)
                BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(index * 2), (short)(8_000 * Math.Sin(index * 0.17)));
            stream.Position = CanonicalPcmWave.HeaderSize;
            stream.Write(data);
            return path;
        }

        public void Dispose() => Workflow.Dispose();

        private static string? Name(string? path) => path is null ? null : Path.GetFileName(path);

        private sealed class Transcriber(App app) : IRecordedAudioTranscriber
        {
            public TranscriptionBackendCapability Capability { get; } = new(true, "Test");
            public Task<PortableTranscriptionResult> TranscribeAsync(
                string audioPath, TranscriptionWorkflowRequest request, CancellationToken cancellationToken = default)
            {
                app.SawTrimmedCopy |= Path.GetFileName(audioPath).StartsWith("vad-", StringComparison.Ordinal);
                return app.Transcribe(cancellationToken);
            }
            public Task<PortableTranscriptionResult> TranscribeAsync(
                string audioPath, string? language, CancellationToken cancellationToken = default) =>
                app.Transcribe(cancellationToken);
        }
    }

    /// <summary>The real store, with a save that can fail before it runs or be observed after it.</summary>
    private sealed class HookedStore(HistoryRepository inner) : ITranscriptionHistoryStore, ITranscriptionRetryStore
    {
        public Func<Transcript, bool>? OnUpdate { get; set; }
        public Action<Transcript>? AfterUpdate { get; set; }
        public Task<Transcript?> GetAsync(Guid id, CancellationToken cancellationToken = default) => inner.GetAsync(id, cancellationToken);
        public Task AddAsync(Transcript transcript, CancellationToken cancellationToken = default) => inner.AddAsync(transcript, cancellationToken);
        public async Task<bool> UpdateAsync(Transcript transcript, CancellationToken cancellationToken = default)
        {
            if (OnUpdate?.Invoke(transcript) == false) return false;
            var saved = await inner.UpdateAsync(transcript, cancellationToken);
            AfterUpdate?.Invoke(transcript);
            return saved;
        }
        public Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken = default) => inner.DeleteAsync(id, cancellationToken);
        public Task<HistoryRetryStartResult> TryBeginRetryAsync(Guid id, DateTime retryDateUtc, CancellationToken cancellationToken = default) =>
            inner.TryBeginRetryAsync(id, retryDateUtc, cancellationToken);
    }

    private sealed class Paths(string root) : IAppPaths
    {
        public string DataDirectory => root;
        public string ConfigDirectory => Path.Combine(root, "config");
        public string CacheDirectory => Path.Combine(root, "cache");
        public string StateDirectory => Path.Combine(root, "state");
        public string LogsDirectory => Path.Combine(root, "logs");
        public string ModelsDirectory => Path.Combine(root, "models");
        public string RecordingsDirectory => Path.Combine(root, "recordings");
        public string RuntimeDirectory => Path.Combine(root, "runtime");
        public string TemporaryDirectory => Path.Combine(root, "tmp");
    }

    private sealed class DiskFiles : IPrivateFileService
    {
        public PlatformResult WriteAllBytesAtomically(string path, ReadOnlySpan<byte> contents) => PlatformResult.Success();
        public PlatformResult WriteAllTextAtomically(string path, string contents) => PlatformResult.Success();
        public PlatformResult<byte[]?> ReadAllBytes(string path) => PlatformResult<byte[]?>.Success(null);
        public PlatformResult<string?> ReadAllText(string path) => PlatformResult<string?>.Success(null);
        public PlatformResult Delete(string path) { File.Delete(path); return PlatformResult.Success(); }
        public PlatformResult<bool> IsRestrictedToCurrentUser(string path) => PlatformResult<bool>.Success(true);
    }

    private sealed class Microphone : IAudioInputDeviceService
    {
        public event EventHandler? DevicesChanged { add { } remove { } }
        public PlatformResult<IReadOnlyList<AudioInputDevice>> GetAvailableDevices() =>
            PlatformResult<IReadOnlyList<AudioInputDevice>>.Success([new AudioInputDevice("test", "Test microphone", true)]);
        public void Dispose() { }
    }

    private sealed class Recorder(string path) : IAudioRecorder
    {
        public event EventHandler<float>? AudioLevelChanged { add { } remove { } }
        public bool IsRecording { get; private set; }
        public TimeSpan Duration => TimeSpan.FromSeconds(2);
        public PlatformResult Start(AudioRecordingOptions options) { IsRecording = true; return PlatformResult.Success(); }
        public PlatformResult<string> Stop() { IsRecording = false; return PlatformResult<string>.Success(path); }
        public void Dispose() { }
    }
}
