using System.Net;
using System.Text;
using System.IO.Compression;
using HyperWhisper.Data.Entities;
using HyperWhisper.Diagnostics;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.PortableApplication.Persistence;
using HyperWhisper.PortableApplication.Transcription;
using HyperWhisper.SharedCore;
using HyperWhisper.TranscriptionRouting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using IMigrator = Microsoft.EntityFrameworkCore.Migrations.IMigrator;

// One recording keeps one random id on every HyperWhisper Cloud request until its final text is
// saved. These run the real workflow, router, core request builder and SQLite store; only the HTTP
// handler, the credentials and the retry delay are fakes.
static class RecordingIdTests
{
    private const string Header = "X-HyperWhisper-Recording-Id";
    private const string PreviousMigration = "20261215120000_AddTranscriptionModelLabel";

    public static async Task RunAsync(Func<string, IAppPaths> pathsFor, string root)
    {
        Directory.CreateDirectory(root);
        var harness = new Harness(pathsFor, root);
        await AutomaticRetriesManualRetryAndSuccessAsync(harness);
        await RestartKeepsTheIdAsync(harness);
        await FailedFinalSaveKeepsTheIdAsync(harness);
        await RowWithoutAnIdGetsOneAsync(harness);
        await CancelledRetryKeepsTheIdAsync(harness);
        await NoSpeechKeepsTheIdAsync(harness);
        await RawTextSaveRetiresTheIdAsync(harness);
        await OwnKeyAndLocalModesSendNoIdAsync(harness);
        await MigrationKeepsOldRowsAsync(harness);
        await IdStaysOutOfExportsAsync(harness, pathsFor);
    }

    private static async Task AutomaticRetriesManualRetryAndSuccessAsync(Harness harness)
    {
        var store = await harness.OpenAsync("retries");
        var saved = new List<Guid?>();
        // Two 500s then a refusal: three sends inside one attempt, then a failed row.
        var cloud = new FakeCloud(500, 500, 401)
        {
            // Read through a second connection: the id is on disk before the request leaves.
            OnSend = async () => saved.Add((await new HistoryRepository(harness.Reopen("retries")).ListAsync()).Single().RecordingId),
        };
        var cleanUp = new CapturingPostProcessor();
        using var workflow = harness.Workflow(cloud, store, cleanUp);
        var failed = await workflow.TranscribeFileAsync(harness.Audio, Request(CloudMode(postProcess: true)));
        var row = (await store.ListAsync()).Single();
        Check(!failed.IsSuccess && row.Status == TranscriptStatus.Failed, "the refused upload did not leave a failed row");
        Check(cloud.Ids.Count == 3 && cloud.Ids.Distinct().Count() == 1, $"automatic retries sent {string.Join(",", cloud.Ids)}");
        var id = cloud.Ids[0]!;
        Check(id.Length == 36 && id == id.ToLowerInvariant() && id[14] == '4', $"'{id}' is not a lower-case UUID v4");
        Check(row.RecordingId?.ToString("D") == id && saved.All(value => value == row.RecordingId), "the id was not saved before the send");
        Check(row.RecordingId != row.Id, "the recording id is the row's own id");

        cloud.Enqueue(200);
        var retried = await workflow.RetryTranscriptAsync(row.Id, Request(CloudMode(postProcess: true)));
        row = (await store.ListAsync()).Single();
        Check(retried.IsSuccess && row.Status == TranscriptStatus.Completed, "the manual retry did not complete");
        Check(cloud.Ids.Count == 4 && cloud.Ids[3] == id, "the manual retry sent another id");
        Check(cleanUp.Ids.SequenceEqual([Guid.Parse(id)]), "the clean-up did not get the recording's id");
        Check(row.RecordingId is null, "the saved final text did not retire the id");

        cloud.Enqueue(200);
        await workflow.TranscribeFileAsync(harness.Audio, Request(CloudMode()));
        Check(cloud.Ids[4] is { } next && next != id, "a new recording of the same file reused the id");
    }

    private static async Task RestartKeepsTheIdAsync(Harness harness)
    {
        var store = await harness.OpenAsync("before-crash");
        Directory.CreateDirectory(harness.PathOf("after-crash"));
        var cloud = new FakeCloud(200)
        {
            // The database as a crash during the upload would leave it.
            OnSend = async () =>
            {
                await using var context = harness.Reopen("before-crash").CreateContext();
                await context.Database.ExecuteSqlRawAsync(
                    "VACUUM INTO {0}", Path.Combine(harness.PathOf("after-crash"), "hyperwhisper.db"));
            },
        };
        using (var workflow = harness.Workflow(cloud, store))
            await workflow.TranscribeFileAsync(harness.Audio, Request(CloudMode()));

        var reopened = await harness.OpenAsync("after-crash");
        Check(await reopened.FailOrphanedProcessingAsync() == 1, "the crash copy held no unfinished row");
        var row = (await reopened.ListAsync()).Single();
        var afterRestart = new FakeCloud(200);
        using (var workflow = harness.Workflow(afterRestart, reopened))
            Check((await workflow.RetryTranscriptAsync(row.Id, Request(CloudMode()))).IsSuccess, "the retry after a restart failed");
        Check(afterRestart.Ids.Single() == cloud.Ids.Single(), "a restart changed the id");
    }

    private static async Task FailedFinalSaveKeepsTheIdAsync(Harness harness)
    {
        var history = await harness.OpenAsync("save-fails");
        var store = new FinalSaveFailsOnce(history);
        var cloud = new FakeCloud(200, 200);
        using var workflow = harness.Workflow(cloud, store);
        var result = await workflow.TranscribeFileAsync(harness.Audio, Request(CloudMode()));
        var row = (await history.ListAsync()).Single();
        Check(!result.IsSuccess && row.Status == TranscriptStatus.Failed, "the failed final save did not leave a failed row");
        Check(row.RecordingId?.ToString("D") == cloud.Ids[0], "a failed final save lost the id");
        Check((await workflow.RetryTranscriptAsync(row.Id, Request(CloudMode()))).IsSuccess, "the retry after a failed save failed");
        Check(cloud.Ids[1] == cloud.Ids[0], "the retry after a failed save sent another id");
        Check((await history.ListAsync()).Single().RecordingId is null, "the second save did not retire the id");
    }

    private static async Task RowWithoutAnIdGetsOneAsync(Harness harness)
    {
        var store = await harness.OpenAsync("old-row");
        var old = harness.FailedRow();
        await store.AddAsync(old);
        Guid? atSend = null;
        var cloud = new FakeCloud(200) { OnSend = async () => atSend = (await store.GetAsync(old.Id))!.RecordingId };
        using var workflow = harness.Workflow(cloud, store);
        Check((await workflow.RetryTranscriptAsync(old.Id, Request(CloudMode()))).IsSuccess, "an old row could not be retried");
        Check(cloud.Ids.Single() is { } sent && atSend?.ToString("D") == sent, "an old row was sent without a saved id");
    }

    private static async Task CancelledRetryKeepsTheIdAsync(Harness harness)
    {
        var store = await harness.OpenAsync("cancelled-retry");
        var old = harness.FailedRow();
        await store.AddAsync(old);
        TranscriptionWorkflow? workflow = null;
        var cloud = new FakeCloud(200, 200) { OnSend = () => workflow!.CancelAsync() };
        using (workflow = harness.Workflow(cloud, store))
        {
            var cancelled = await workflow.RetryTranscriptAsync(old.Id, Request(CloudMode()));
            var row = (await store.GetAsync(old.Id))!;
            Check(cancelled.Failure?.Code == PortableTranscriptionErrorCode.Cancelled && row.Status == TranscriptStatus.Failed,
                "the retry was not cancelled");
            Check(row.RecordingId?.ToString("D") == cloud.Ids[0], "a cancelled retry dropped the id");
            cloud.OnSend = null;
            await workflow.RetryTranscriptAsync(old.Id, Request(CloudMode()));
            Check(cloud.Ids[1] == cloud.Ids[0], "the retry after a cancel sent another id");
        }
    }

    private static async Task NoSpeechKeepsTheIdAsync(Harness harness)
    {
        var store = await harness.OpenAsync("no-speech");
        var cloud = new FakeCloud(200) { Text = "" };
        using var workflow = harness.Workflow(cloud, store);
        await workflow.TranscribeFileAsync(harness.Audio, Request(CloudMode()));
        var row = (await store.ListAsync()).Single();
        Check(row.Status == TranscriptStatus.Failed && row.RecordingId?.ToString("D") == cloud.Ids.Single(), "no speech dropped the id");
    }

    private static async Task RawTextSaveRetiresTheIdAsync(Harness harness)
    {
        var store = await harness.OpenAsync("raw-text");
        var cleanUp = new CapturingPostProcessor { Fails = true };
        var cloud = new FakeCloud(200);
        using var workflow = harness.Workflow(cloud, store, cleanUp);
        await workflow.TranscribeFileAsync(harness.Audio, Request(CloudMode(postProcess: true)));
        var row = (await store.ListAsync()).Single();
        Check(cleanUp.Ids.Count == 1 && row is { Status: TranscriptStatus.Completed, PostProcessedText: null, RecordingId: null },
            "raw text saved after a failed clean-up did not retire the id");
    }

    private static async Task OwnKeyAndLocalModesSendNoIdAsync(Harness harness)
    {
        var store = await harness.OpenAsync("own-key");
        var cloud = new FakeCloud(200, 401);
        using var workflow = harness.Workflow(cloud, store);
        var ownKey = CloudMode();
        ownKey.CloudProvider = "groq";
        Check((await workflow.TranscribeFileAsync(harness.Audio, Request(ownKey))).IsSuccess, "the own-key run failed");
        Check(cloud.Ids.SequenceEqual(new string?[] { null }), "an own-key request carried the id");
        var local = new Mode { Id = Guid.NewGuid(), Name = "Local", ProviderType = "local", Language = "en" };
        Check((await workflow.TranscribeFileAsync(harness.Audio, Request(local))).IsSuccess, "the local run failed");
        Check(cloud.Ids.Count == 1, "a local mode sent a request");
        // A row that failed in the cloud and is retried locally is still saved and retired.
        await workflow.TranscribeFileAsync(harness.Audio, Request(CloudMode()));
        var failed = (await store.ListAsync()).Single(row => row.Status == TranscriptStatus.Failed);
        Check(failed.RecordingId is not null && cloud.Ids[1] is not null, "the refused cloud run kept no id");
        await workflow.RetryTranscriptAsync(failed.Id, Request(local));
        Check((await store.GetAsync(failed.Id)) is { Status: TranscriptStatus.Completed, RecordingId: null } && cloud.Ids.Count == 2,
            "a local retry did not finish and retire the id");
    }

    private static async Task MigrationKeepsOldRowsAsync(Harness harness)
    {
        var database = harness.Reopen("migration");
        var oldId = Guid.NewGuid();
        await using (var context = database.CreateContext())
        {
            await context.Database.GetService<IMigrator>().MigrateAsync(PreviousMigration);
            await context.Database.ExecuteSqlRawAsync(
                "INSERT INTO \"Transcripts\" (\"Id\", \"Text\", \"Date\", \"Duration\", \"Status\", \"RetryCount\") "
                + "VALUES ({0}, 'old', '2026-01-01 00:00:00', 1.0, 2, 0)", oldId);
        }
        await database.MigrateAsync();
        await using (var context = database.CreateContext())
        {
            var old = await context.Transcripts.SingleAsync();
            Check(old.Id == oldId && old.Text == "old" && old.RecordingId is null, "the migration changed an old row");
            Check(!context.Database.HasPendingModelChanges(), "the model snapshot does not match the entity");
            // What the previous app version writes: it names no RecordingId column.
            await context.Database.ExecuteSqlRawAsync(
                "INSERT INTO \"Transcripts\" (\"Id\", \"Text\", \"Date\", \"Duration\", \"Status\", \"RetryCount\") "
                + "VALUES ({0}, 'downgraded', '2026-01-02 00:00:00', 1.0, 1, 0)", Guid.NewGuid());
        }
        await using (var context = database.CreateContext())
            Check((await context.Transcripts.SingleAsync(row => row.Text == "downgraded")).RecordingId is null,
                "a row the previous version wrote does not read back");
    }

    private static async Task IdStaysOutOfExportsAsync(Harness harness, Func<string, IAppPaths> pathsFor)
    {
        var store = await harness.OpenAsync("exports");
        var row = harness.FailedRow();
        row.RecordingId = Guid.NewGuid();
        await store.AddAsync(row);
        var paths = pathsFor(harness.PathOf("exports"));
        var backup = await new ApplicationBackupService(
            harness.Reopen("exports"), new PortableSettingsService(new NoFiles(), paths)).ExportAsync();
        Check(!Holds(backup, row.RecordingId.Value), "a backup holds the recording id");

        var archivePath = Path.Combine(harness.PathOf("exports"), "support.zip");
        var logs = harness.PathOf("exports");
        Check((await new DiagnosticArchiveExporter(logs).ExportAsync(
            archivePath,
            DiagnosticSystemInfo.Create("1", "Linux", "Linux", "kernel", "X64", "GNOME", "x11"),
            new DiagnosticCapabilities(true, true, true, true, true, true, true))).Success, "the diagnostics export failed");
        using var archive = ZipFile.OpenRead(archivePath);
        foreach (var entry in archive.Entries)
        {
            Check(!entry.FullName.EndsWith(".db", StringComparison.OrdinalIgnoreCase), "the diagnostics archive holds the database");
            using var reader = new StreamReader(entry.Open(), Encoding.Latin1);
            Check(!Holds(await reader.ReadToEndAsync(), row.RecordingId.Value), "the diagnostics archive holds the recording id");
        }
    }

    private static bool Holds(string text, Guid id) =>
        text.Contains("recordingId", StringComparison.OrdinalIgnoreCase)
        || text.Contains(id.ToString("D"), StringComparison.OrdinalIgnoreCase)
        || text.Contains(id.ToString("N"), StringComparison.OrdinalIgnoreCase);

    private static Mode CloudMode(bool postProcess = false) => new()
    {
        Id = Guid.NewGuid(), Name = "Cloud", Language = "en", ProviderType = "cloud", CloudProvider = "hyperwhisper",
        PostProcessingMode = postProcess ? 1 : 0, PostProcessingProvider = postProcess ? "hyperwhispercloud" : null,
    };

    private static TranscriptionWorkflowRequest Request(Mode mode) => new(SelectedMode: mode, ModeId: mode.Id, ModeName: mode.Name);

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Recording id: " + message);
    }

    private sealed class Harness(Func<string, IAppPaths> pathsFor, string root)
    {
        public string Audio { get; } = WriteAudio(Path.Combine(root, "recording.wav"));
        public string PathOf(string name) => Path.Combine(root, name);
        public ApplicationDb Reopen(string name)
        {
            Directory.CreateDirectory(PathOf(name));
            return new ApplicationDb(pathsFor(PathOf(name)));
        }
        public async Task<HistoryRepository> OpenAsync(string name)
        {
            var database = Reopen(name);
            await database.MigrateAsync();
            return new HistoryRepository(database);
        }
        public Transcript FailedRow() => new()
        {
            Text = "failed", Status = TranscriptStatus.Failed, FailedReason = "failed", AudioFilePath = Audio,
        };
        public TranscriptionWorkflow Workflow(
            FakeCloud cloud, ITranscriptionHistoryStore store, ITranscriptionPostProcessor? cleanUp = null) => new(
            new NoRecorder(), new NoDevices(),
            new ModeAwareTranscriptionRouter(new LocalEngine(), new LocalEngine(), new SharedCoreBatchCloudClient(
                new CloudTranscriptionService(cloud, new Credentials(), () => true, new NoDelay(), retryBudgetMs: 0)), ownsDependencies: true),
            store, cleanUp, ownsDependencies: true);

        private static string WriteAudio(string path)
        {
            File.WriteAllBytes(path, [1, 2, 3, 4]);
            return path;
        }
    }

    private sealed class FakeCloud(params int[] statuses) : HttpMessageHandler
    {
        private readonly Queue<int> _statuses = new(statuses);
        public List<string?> Ids { get; } = [];
        public string Text { get; init; } = "cloud words";
        public Func<Task>? OnSend { get; set; }
        public void Enqueue(int status) => _statuses.Enqueue(status);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Ids.Add(request.Headers.TryGetValues(Header, out var values) ? values.Single() : null);
            if (OnSend is not null) await OnSend();
            cancellationToken.ThrowIfCancellationRequested();
            var status = _statuses.Dequeue();
            return new HttpResponseMessage((HttpStatusCode)status)
            {
                Content = new StringContent(
                    status == 200 ? $"{{\"text\":\"{Text}\"}}" : "{\"error\":\"refused\"}", Encoding.UTF8, "application/json"),
            };
        }
    }

    private sealed class CapturingPostProcessor : ITranscriptionPostProcessor
    {
        public List<Guid?> Ids { get; } = [];
        public bool Fails { get; init; }
        public Task<PortablePostProcessingResult> ProcessAsync(
            string transcript, Mode mode, ApplicationContextSnapshot? applicationContext, Guid? recordingId, CancellationToken cancellationToken = default)
        {
            Ids.Add(recordingId);
            return Task.FromResult(Fails
                ? PortablePostProcessingResult.Skipped(transcript, "postprocessing.failed", "failed")
                : PortablePostProcessingResult.Applied("clean words", "HyperWhisper Cloud"));
        }
        public Task<PortablePostProcessingResult> ProcessAsync(string transcript, Mode mode, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The recording id was dropped.");
    }

    private sealed class FinalSaveFailsOnce(HistoryRepository inner) : ITranscriptionHistoryStore, ITranscriptionRetryStore
    {
        private bool _failed;
        public Task<Transcript?> GetAsync(Guid id, CancellationToken cancellationToken = default) => inner.GetAsync(id, cancellationToken);
        public Task AddAsync(Transcript transcript, CancellationToken cancellationToken = default) => inner.AddAsync(transcript, cancellationToken);
        public Task<bool> UpdateAsync(Transcript transcript, CancellationToken cancellationToken = default)
        {
            if (_failed || transcript.Status != TranscriptStatus.Completed) return inner.UpdateAsync(transcript, cancellationToken);
            _failed = true;
            throw new IOException("disk full");
        }
        public Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken = default) => inner.DeleteAsync(id, cancellationToken);
        public Task<HistoryRetryStartResult> TryBeginRetryAsync(Guid id, DateTime retryDateUtc, CancellationToken cancellationToken = default) =>
            inner.TryBeginRetryAsync(id, retryDateUtc, cancellationToken);
    }

    private sealed class LocalEngine : IRecordedAudioTranscriber
    {
        public TranscriptionBackendCapability Capability { get; } = new(true, "Local");
        public Task<PortableTranscriptionResult> TranscribeAsync(string audioPath, string? language, CancellationToken cancellationToken = default) =>
            Task.FromResult(PortableTranscriptionResult.Success("local words", "Local"));
    }

    private sealed class Credentials : ICloudCredentialSource
    {
        public ValueTask<CloudCredential?> GetCredentialAsync(CloudTranscriptionProvider provider, CancellationToken cancellationToken) =>
            ValueTask.FromResult<CloudCredential?>(new("test-api-key", "test-license-key", "test-device"));
    }

    private sealed class NoDelay : ICloudTranscriptionDelay
    {
        public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class NoFiles : IPrivateFileService
    {
        public PlatformResult WriteAllBytesAtomically(string path, ReadOnlySpan<byte> contents) => PlatformResult.Success();
        public PlatformResult WriteAllTextAtomically(string path, string contents) => PlatformResult.Success();
        public PlatformResult<byte[]?> ReadAllBytes(string path) => PlatformResult<byte[]?>.Success(null);
        public PlatformResult<string?> ReadAllText(string path) => PlatformResult<string?>.Success(null);
        public PlatformResult Delete(string path) => PlatformResult.Success();
        public PlatformResult<bool> IsRestrictedToCurrentUser(string path) => PlatformResult<bool>.Success(true);
    }

    private sealed class NoRecorder : IAudioRecorder
    {
        public event EventHandler<float>? AudioLevelChanged { add { } remove { } }
        public bool IsRecording => false;
        public TimeSpan Duration => TimeSpan.Zero;
        public PlatformResult Start(AudioRecordingOptions options) => PlatformResult.Success();
        public PlatformResult<string> Stop() => throw new NotSupportedException();
        public void Dispose() { }
    }

    private sealed class NoDevices : IAudioInputDeviceService
    {
        public event EventHandler? DevicesChanged { add { } remove { } }
        public PlatformResult<IReadOnlyList<AudioInputDevice>> GetAvailableDevices() =>
            PlatformResult<IReadOnlyList<AudioInputDevice>>.Success([]);
        public void Dispose() { }
    }
}
