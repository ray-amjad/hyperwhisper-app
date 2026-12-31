using HyperWhisper.Data.Entities;
using HyperWhisper.FileTranscription;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.PortableApplication.Persistence;
using HyperWhisper.PortableApplication.Transcription;
using HyperWhisper.PortableApplication.ViewModels;

/// <summary>TranscribeOpenedFileAsync, the import a file opened with Open With runs (#656).</summary>
static class OpenedFileTests
{
    public static async Task KeepsTheTypedPath(string root)
    {
        var (viewModel, metadata, transcriber, history) = Create(root);
        using (viewModel)
        {
            viewModel.FilePath = "/typed/by the user.wav";
            string? nameWhenShown = null;
            viewModel.FileTranscribed += (_, _) => throw new InvalidOperationException("an opened file must wait for the ones after it");
            viewModel.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(viewModel.IsImporting) && viewModel.IsImporting) nameWhenShown = viewModel.ImportFileName;
            };
            var opened = Source(root);
            var import = viewModel.TranscribeOpenedFileAsync(opened);
            await metadata.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Check(viewModel.FilePath == "/typed/by the user.wav", "the opened file replaced the typed path");
            Check(nameWhenShown == Path.GetFileName(opened), $"the progress window would name '{nameWhenShown}'");
            metadata.Release.SetResult();
            Check(await import, "a transcribed file was reported as not taken");
            Check(transcriber.Path is not null && history.Count == 1 && viewModel.State == "Completed",
                $"the opened file was not transcribed ({viewModel.ErrorCode}: {viewModel.Message})");
            Check(viewModel.LastFileTranscribed, "a transcribed file does not count as one");
            await viewModel.TranscribeOpenedFileAsync(Path.Combine(root, "gone.wav"));
            Check(!viewModel.LastFileTranscribed, "a file that failed counts as transcribed");
        }
    }

    // The dictation starts while the file converts. Taken or not, the file must come out in the end.
    // (FakeRecorder has no audio to give, so the one history row is the file.)
    public static async Task ADictationDoesNotLoseTheFile(string root)
    {
        var (viewModel, metadata, transcriber, history) = Create(root);
        using (viewModel)
        {
            viewModel.RefreshDevices();
            var opened = Source(root);
            var import = viewModel.TranscribeOpenedFileAsync(opened);
            await metadata.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await viewModel.StartAsync();
            metadata.Release.SetResult();
            await Task.WhenAny(import, Task.Delay(500));
            Check(transcriber.Path is null && viewModel.CanStop, "the dictation did not go on undisturbed");

            await viewModel.StopAsync();
            if (!await import.WaitAsync(TimeSpan.FromSeconds(10)))
                Check(await viewModel.TranscribeOpenedFileAsync(opened), "the file could not be transcribed after the dictation");
            Check(history.Count == 1, $"the file was lost or doubled: {history.Count} history rows");
        }
    }

    // The dictation starts in the last moment: the import is over and the workflow has just got the file.
    public static async Task ADictationAtTheHandoverDoesNotLoseTheFile(string root)
    {
        var (viewModel, metadata, transcriber, history) = Create(root);
        using (viewModel)
        {
            viewModel.RefreshDevices();
            var import = viewModel.TranscribeOpenedFileAsync(Source(root));
            await metadata.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Task? dictation = null;
            viewModel.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(viewModel.IsImporting) && !viewModel.IsImporting) dictation ??= viewModel.StartAsync();
            };
            metadata.Release.SetResult();
            Check(await import.WaitAsync(TimeSpan.FromSeconds(10)), "a transcribed file was reported as not taken");
            Check(transcriber.Path is not null && !viewModel.IsOpenedFileUnfinished, "a transcribed file counts as unfinished");
            await dictation!;
            await viewModel.StopAsync();
            Check(history.Count == 1, $"the file was lost or doubled: {history.Count} history rows");
        }
    }

    // Without an importer nothing waits: the workflow refuses the file while a dictation runs.
    public static async Task ARefusedFileIsNotTaken(string root)
    {
        var (viewModel, _, transcriber, history) = Create(root, imports: false);
        using (viewModel)
        {
            viewModel.RefreshDevices();
            var opened = Source(root);
            await viewModel.StartAsync();
            Check(!await viewModel.TranscribeOpenedFileAsync(opened), "a file the dictation kept out was reported as taken");
            Check(transcriber.Path is null && !viewModel.HasError && viewModel.IsOpenedFileUnfinished,
                "a file that was kept out counts as finished or failed");
            await viewModel.StopAsync();
            Check(await viewModel.TranscribeOpenedFileAsync(opened) && history.Count == 1,
                $"the file was lost or doubled: {history.Count} history rows");
        }
    }

    public static async Task FailedAndCancelledFilesAreTaken(string root)
    {
        var (viewModel, metadata, _, _) = Create(root);
        using (viewModel)
        {
            Check(await viewModel.TranscribeOpenedFileAsync(Path.Combine(root, "gone.wav")) && viewModel.HasError,
                "a missing file was not reported as a failed import");
            var import = viewModel.TranscribeOpenedFileAsync(Source(root));
            await metadata.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await viewModel.CancelAsync();
            var taken = await import;
            Check(taken && viewModel.ErrorCode?.EndsWith(".cancelled") == true, $"a cancelled file would be started again (taken {taken}, {viewModel.ErrorCode})");
        }
    }

    // What the quit asks before it cancels. The answer must not wait for the call to return: a cancelled
    // transcription can take long to unwind, and the user can start another job meanwhile.
    public static async Task UnfinishedUntilItsOwnEnd(string root)
    {
        var transcriber = new SlowTranscriber();
        var (viewModel, metadata, _, _) = Create(root, transcriber);
        using (viewModel)
        {
            viewModel.RefreshDevices();
            async Task Transcribes()
            {
                await transcriber.Entered.WaitAsync(TimeSpan.FromSeconds(5));
                for (var i = 0; i < 500 && viewModel.IsImporting; i++) await Task.Delay(10);
                Check(!viewModel.IsImporting, "the import did not end");
            }
            Check(!viewModel.IsOpenedFileUnfinished, "unfinished without a file");
            var import = viewModel.TranscribeOpenedFileAsync(Source(root));
            await metadata.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Check(viewModel.IsOpenedFileUnfinished, "a file that converts counts as finished");
            await viewModel.CancelAsync();
            Check(!viewModel.IsOpenedFileUnfinished, "a file cancelled during the conversion counts as unfinished");
            await import;

            metadata.Release.SetResult();
            import = viewModel.TranscribeOpenedFileAsync(Source(root));
            await Transcribes();
            Check(viewModel.IsOpenedFileUnfinished, "a file that is transcribed counts as finished");
            await viewModel.CancelAsync();
            Check(!import.IsCompleted && !viewModel.IsOpenedFileUnfinished, "a file cancelled during the transcription counts as unfinished");
            var finishCancelled = transcriber.Finish;
            viewModel.FilePath = Source(root);
            var another = viewModel.TranscribeFileAsync();
            // It may start now, or wait until the cancelled one has unwound.
            var anotherRuns = transcriber.Entered;
            await Task.WhenAny(anotherRuns, Task.Delay(500));
            Check(!import.IsCompleted && !viewModel.IsOpenedFileUnfinished, "the user's next job made the cancelled file unfinished again");
            finishCancelled(PortableTranscriptionResult.Success("text", "test"));
            await import;
            await anotherRuns.WaitAsync(TimeSpan.FromSeconds(5));
            transcriber.Finish(PortableTranscriptionResult.Success("text", "test"));
            await another;

            foreach (var (result, end) in new[]
            {
                (PortableTranscriptionResult.Success("text", "test"), "Completed"),
                (PortableTranscriptionResult.Failed(PortableTranscriptionErrorCode.TranscriptionFailed, "no"), "Failed"),
            })
            {
                // The last one counts: when an import ends, the state of the job before it shows for a moment.
                bool? atTheEnd = null;
                viewModel.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(viewModel.State) && viewModel.State == end) atTheEnd = viewModel.IsOpenedFileUnfinished;
                };
                import = viewModel.TranscribeOpenedFileAsync(Source(root));
                await Transcribes();
                Check(viewModel.IsOpenedFileUnfinished, "the next file counts as finished");
                transcriber.Finish(result);
                await import;
                Check(viewModel.State == end && atTheEnd == false && !viewModel.IsOpenedFileUnfinished,
                    $"a file that ended as {end} counts as unfinished ({viewModel.State}, {atTheEnd})");
            }

            await viewModel.TranscribeOpenedFileAsync(Path.Combine(root, "gone.wav"));
            Check(viewModel.HasError && !viewModel.IsOpenedFileUnfinished, "a file that could not be imported counts as unfinished");
        }
    }

    private static string Source(string root)
    {
        var path = Path.Combine(root, $"{Guid.NewGuid():N}-opened.ogg");
        File.WriteAllBytes(path, [9, 8, 7, 6]);
        return path;
    }

    private static (TranscriptionWorkflowViewModel, BlockingMetadata, CapturingTranscriber, CountingHistory) Create(
        string root, IRecordedAudioTranscriber? other = null, bool imports = true)
    {
        var paths = new TestPaths(Path.Combine(root, Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(paths.RecordingsDirectory);
        var transcriber = new CapturingTranscriber(PortableTranscriptionResult.Success("text", "test"));
        var history = new CountingHistory();
        var metadata = new BlockingMetadata(4);
        var workflow = new TranscriptionWorkflow(new FakeRecorder(), new OneMicrophone(), other ?? transcriber, history);
        var mode = new Mode
        {
            Name = "Cloud", ProviderType = "cloud", CloudProvider = "openai",
            CloudTranscriptionModel = "whisper-1", Language = "en",
        };
        return (new TranscriptionWorkflowViewModel(
            workflow, () => new TranscriptionWorkflowRequest(SelectedMode: mode),
            imports ? new DurableAudioImportService(new UnixPrivateFiles(), paths, normalizer: new FakeNormalizer()) : null,
            new PortableFileTranscriptionPreflight(new MissingFileAware(metadata), new FakeReadiness(), new FakeCredentials())),
            metadata, transcriber, history);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class MissingFileAware(IFileAudioMetadataSource inner) : IFileAudioMetadataSource
    {
        public ValueTask<FileAudioMetadata?> ReadAsync(string path, CancellationToken cancellationToken = default) =>
            File.Exists(path) ? inner.ReadAsync(path, cancellationToken) : ValueTask.FromResult<FileAudioMetadata?>(null);
    }

    /// <summary>Ends only when told to, cancelled or not.</summary>
    private sealed class SlowTranscriber : IRecordedAudioTranscriber
    {
        private readonly SemaphoreSlim _entered = new(0);
        public Task Entered => _entered.WaitAsync();
        public TranscriptionBackendCapability Capability => new(true, "test");
        public Action<PortableTranscriptionResult> Finish { get; private set; } = _ => { };
        public Task<PortableTranscriptionResult> TranscribeAsync(string audioPath, TranscriptionWorkflowRequest request, CancellationToken token = default)
        {
            var result = new TaskCompletionSource<PortableTranscriptionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            Finish = result.SetResult;
            _entered.Release();
            return result.Task;
        }
        public Task<PortableTranscriptionResult> TranscribeAsync(string audioPath, string? language, CancellationToken token = default) =>
            throw new NotSupportedException();
    }

    private sealed class OneMicrophone : IAudioInputDeviceService
    {
        public event EventHandler? DevicesChanged { add { } remove { } }
        public PlatformResult<IReadOnlyList<AudioInputDevice>> GetAvailableDevices() =>
            PlatformResult<IReadOnlyList<AudioInputDevice>>.Success([new("mic", "Microphone", true)]);
        public void Dispose() { }
    }

    private sealed class CountingHistory : ITranscriptionHistoryStore
    {
        private readonly MemoryHistory _inner = new();
        public int Count { get; private set; }
        public Task<Transcript?> GetAsync(Guid id, CancellationToken token = default) => _inner.GetAsync(id, token);
        public Task AddAsync(Transcript transcript, CancellationToken token = default) { Count++; return _inner.AddAsync(transcript, token); }
        public Task<bool> UpdateAsync(Transcript transcript, CancellationToken token = default) => _inner.UpdateAsync(transcript, token);
        public Task<bool> DeleteAsync(Guid id, CancellationToken token = default) => _inner.DeleteAsync(id, token);
    }
}
