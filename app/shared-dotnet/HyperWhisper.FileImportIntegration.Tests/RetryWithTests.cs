using HyperWhisper.Data.Entities;
using HyperWhisper.PortableApplication.Transcription;
using HyperWhisper.PortableApplication.ViewModels;

/// <summary>
/// "Retry With…" in History transcribes any recording again in another mode, on a copy of its audio and
/// into a row of its own (macOS TranscriptActionHandler). The first row stays as it was.
/// </summary>
static partial class ImportDuringOtherJobTests
{
    public static Task RetryWithMakesANewRow(string root) => RunAsync(root, async rig =>
    {
        foreach (var status in new[] { TranscriptStatus.Completed, TranscriptStatus.Failed })
        {
            var source = await rig.AddRowAsync(status, ".mp3");
            var history = rig.HistoryPage();
            await history.RefreshAsync();
            history.UpdateSelection([history.Items.Single(item => item.Id == source.Id)]);
            var answer = new TaskCompletionSource<PortableTranscriptionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            rig.Transcriber.Answer = (_, _) => answer.Task;
            Check(history.CanRetryWith, $"a {status} recording cannot be transcribed in another mode");

            var retry = history.RetryWithAsync(new Mode { Id = Guid.NewGuid(), Name = "Letters", ProviderType = "cloud", CloudProvider = "openai" });
            await rig.UntilAsync(() => history.Selected is { Status: TranscriptStatus.Processing, Mode: "Letters" }, "the new row was not shown while it runs");
            Check(!history.CanRetryWith, "a row that is transcribed can be retried");
            answer.SetResult(PortableTranscriptionResult.Success("dear reader", "test"));
            await retry.WaitAsync(Rig.Limit);

            var rows = await rig.History.ListAsync();
            var first = rows.Single(row => row.Id == source.Id);
            Check(first.Status == status && first.Text == source.Text && first.AudioFilePath == source.AudioFilePath
                && File.Exists(first.AudioFilePath) && first.RetryCount == 0, "the first row was changed");
            var added = rows.Single(row => row.Mode == "Letters" && row.Id != source.Id);
            Check(added is { Status: TranscriptStatus.Completed, Text: "dear reader", Duration: 12 }
                && added.AudioFilePath != source.AudioFilePath && File.Exists(added.AudioFilePath)
                && Path.GetExtension(added.AudioFilePath) == ".mp3", $"the new row is {added.Status}, {added.Duration} s, {added.AudioFilePath}");
            Check(history.Selected?.Id == added.Id, "the new row is not the one shown");
            await rig.History.DeleteAsync(added.Id);
        }
    }, lane: true);

    public static Task RetryWithConvertsForAWaveOnlyMode(string root) => RunAsync(root, async rig =>
    {
        rig.Normalizer.Release.SetResult();
        Mode[] waveOnly =
        [
            new() { ProviderType = "local", LocalEngine = "parakeet" },
            new() { ProviderType = "cloud", CloudProvider = "meta" },
            new() { ProviderType = "cloud", CloudAccuracyTier = "metaMuse" },
            new() { ProviderType = "cloud", CloudProvider = "assemblyai", CloudTranscriptionModel = "dictation" },
        ];
        foreach (var mode in waveOnly)
        {
            var source = await rig.AddRowAsync(TranscriptStatus.Completed, ".mp3");
            var result = await rig.Files.TranscribeCopyAsync(source, new TranscriptionWorkflowRequest(SelectedMode: mode));
            Check(result.IsSuccess && Path.GetExtension(rig.Transcriber.Paths[^1]) == ".wav",
                $"{mode.CloudProvider ?? mode.LocalEngine ?? mode.CloudAccuracyTier} was given {rig.Transcriber.Paths[^1]} ({result.Failure?.Message})");
        }

        // An imported WAV can be a kind the two cloud ones refuse. The file a retry sends is converted, not the kept one.
        foreach (var mode in waveOnly.Skip(1))
        {
            foreach (var (rate, converts) in new[] { (44_100u, true), (16_000u, false) })
            {
                var source = await rig.AddRowAsync(TranscriptStatus.Failed, ".wav");
                var kept = WaveFixture.Canonical(rate, 3200);
                File.WriteAllBytes(source.AudioFilePath!, kept);
                var sent = Array.Empty<byte>();
                rig.Transcriber.Answer = (path, _) =>
                {
                    sent = File.ReadAllBytes(path);
                    return Task.FromResult(PortableTranscriptionResult.Success("again", "test"));
                };
                await rig.Files.TranscribeCopyAsync(source, new TranscriptionWorkflowRequest(SelectedMode: mode));
                Check(sent.Length > 44 && sent.SequenceEqual(kept) != converts, $"Retry With sent a {rate} Hz WAV wrongly");
                sent = [];
                await rig.Files.RetryTranscriptAsync(source.Id, new TranscriptionWorkflowRequest(SelectedMode: mode));
                Check(sent.Length > 44 && sent.SequenceEqual(kept) != converts, $"Retry sent a {rate} Hz WAV wrongly");
                Check(File.ReadAllBytes(source.AudioFilePath!).SequenceEqual(kept), "the kept recording was changed");
            }
        }
    }, lane: true);

    public static Task RetryWithSaysWhyItCannotStart(string root) => RunAsync(root, async rig =>
    {
        var source = await rig.AddRowAsync(TranscriptStatus.Completed, ".wav");
        File.Delete(source.AudioFilePath!);
        var history = rig.HistoryPage();
        await history.RefreshAsync();
        await history.RetryWithAsync(Rig.Mode());
        Check(history.Status.Message == "Cannot retry: Audio file not found", $"a missing file reads '{history.Status.Message}'");
        Check((await rig.History.ListAsync()).Count == 1, "a retry without audio made a row");

        // A failure belongs to the new row.
        source = await rig.AddRowAsync(TranscriptStatus.Completed, ".wav");
        rig.Transcriber.Answer = (_, _) => Task.FromResult(PortableTranscriptionResult.Failed(PortableTranscriptionErrorCode.TranscriptionFailed, "no"));
        await history.RefreshAsync();
        history.UpdateSelection([history.Items.Single(item => item.Id == source.Id)]);
        await history.RetryWithAsync(Rig.Mode());
        var rows = await rig.History.ListAsync();
        Check(rows.Count == 3 && rows.Single(row => row.Status == TranscriptStatus.Failed).AudioFilePath is { } kept && File.Exists(kept)
            && rows.Single(row => row.Id == source.Id).Status == TranscriptStatus.Completed, "the failure is not in a row of its own");
    }, lane: true);

    private sealed partial class Rig
    {
        public async Task<Transcript> AddRowAsync(TranscriptStatus status, string extension)
        {
            var path = Path.Combine(Paths.RecordingsDirectory, $"kept-{Guid.NewGuid():N}{extension}");
            File.WriteAllBytes(path, extension == ".wav" ? WaveFixture.Canonical(16_000, 3200) : [1, 2, 3]);
            var row = new Transcript
            {
                Id = Guid.NewGuid(), Text = "first words", Mode = "Local", Duration = 12, Status = status,
                Date = DateTime.UtcNow.AddMinutes(-5), AudioFilePath = path,
            };
            await History.AddAsync(row);
            return row;
        }

        public HistoryViewModel HistoryPage() => new(History, workflow: Workflow, retryInNewRow: (item, mode, added, token) =>
            Files.TranscribeCopyAsync(item, new TranscriptionWorkflowRequest(SelectedMode: mode, ModeName: mode.Name), added, token));
    }
}
