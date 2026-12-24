using HyperWhisper.Data.Entities;
using HyperWhisper.FileTranscription;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.PortableApplication.Audio;
using HyperWhisper.PortableApplication.Persistence;
using HyperWhisper.PortableApplication.Transcription;
using HyperWhisper.PortableApplication.ViewModels;
using HyperWhisper.Storage;

/// <summary>
/// Home "Transcribe file" with "Keep audio files" off: the import copy was deleted when the
/// transcription completed, but the silence-trimmed copy made beside it stayed on disk.
/// </summary>
static class ImportedAudioRetentionTests
{
    public static async Task CompletedImportLeavesNoAudio(string root)
    {
        var source = Path.Combine(root, $"{Guid.NewGuid():N}-picked.mp3");
        File.WriteAllBytes(source, [1, 2, 3, 4]);
        var paths = new TestPaths(Path.Combine(root, Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(paths.RecordingsDirectory);
        var transcriber = new CapturingTranscriber(PortableTranscriptionResult.Success("words", "Whisper"));
        var history = new MemoryHistory();
        var workflow = new TranscriptionWorkflow(
            new FakeRecorder(), new FakeDevices(), transcriber, history,
            audioRetention: new CompletedAudioRetention(
                () => false, new PortableStorageLifecycleService(paths, new UnixPrivateFiles())),
            audioPreprocessor: new PortableWaveVoiceActivityTrimmer(new EveryOtherWindow(), minimumDurationSeconds: 1));
        var mode = new Mode
        {
            Name = "Local", ProviderType = "local", LocalEngine = "whisper",
            Model = "base", ModelType = "base", Language = "en",
        };
        using var viewModel = new TranscriptionWorkflowViewModel(
            workflow, () => new TranscriptionWorkflowRequest(SelectedMode: mode),
            new DurableAudioImportService(new UnixPrivateFiles(), paths, normalizer: new FakeNormalizer { OutputDataBytes = 64_000 }),
            new PortableFileTranscriptionPreflight(
                new StreamingFileAudioMetadataSource(), new FakeReadiness(), new FakeCredentials()))
        { FilePath = source };

        await viewModel.TranscribeFileAsync();

        Check(viewModel.ErrorCode is null && Path.GetFileName(transcriber.Path)?.StartsWith("vad-", StringComparison.Ordinal) == true,
            $"the import did not complete on a trimmed copy ({viewModel.ErrorCode}: {viewModel.Message})");
        var left = Directory.GetFiles(paths.RecordingsDirectory).Select(Path.GetFileName).ToArray();
        Check(left.Length == 0, $"a completed import left [{string.Join(", ", left)}] in the recordings folder");
        Check(File.Exists(source), "a completed import deleted the user's picked file");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}

/// <summary>Hears speech in every second window, so the real trimmer always writes a shorter copy.</summary>
internal sealed class EveryOtherWindow : IVoiceActivityDetector
{
    private bool _speech;
    public ValueTask<PlatformResult<bool>> ContainsSpeechAsync(
        ReadOnlyMemory<float> mono16KhzPcm, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(PlatformResult<bool>.Success(_speech = !_speech));
}
