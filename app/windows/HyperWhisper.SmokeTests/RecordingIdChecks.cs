// RECORDING ID
//
// One recording keeps one random id on every HyperWhisper Cloud request until its
// final text is saved. These checks run the real orchestrator, retry handler, cloud
// services, core request builders and the suite's scratch database. Only the HTTP
// handler, the account key and (for a dictation) the microphone and the paste
// target are fakes.

using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using HyperWhisper.Data;
using HyperWhisper.Data.Entities;
using HyperWhisper.Models;
using HyperWhisper.Services;
using HyperWhisper.Services.Transcription;
using HyperWhisper.ViewModels;
using Microsoft.EntityFrameworkCore;

namespace HyperWhisper.SmokeTests;

internal static class RecordingIdChecks
{
    private const string Header = "X-HyperWhisper-Recording-Id";
    private const string RowMode = "recording-id row";
    private const string RefusedMode = "recording-id refused save";

    public static void RunAll(Action<string, Action> run)
    {
        run("recording id: a dictation saves its id before the send, repeats it on the retry and the clean-up, then drops it", () => WithRig(rig =>
        {
            var mode = HostedMode(cleanUp: true);
            var savedAtSend = new List<Guid?>();
            rig.Cloud.OnSend = () => savedAtSend.Add(SavedId(mode.Name));

            rig.Cloud.Reply(503, 200, 200);
            ScriptGuardPorts.DictateOnce(rig.Orchestrator, mode);
            Assert(rig.Cloud.Paths.SequenceEqual(new[] { "/transcribe", "/transcribe", "/post-process" }),
                $"the dictation sent {string.Join(",", rig.Cloud.Paths)}");
            var id = rig.Cloud.Ids[0];
            Assert(id is { Length: 36 } && id == id.ToLowerInvariant() && id[14] == '4', $"'{id}' is not a lower-case UUID v4");
            Assert(rig.Cloud.Ids.All(sent => sent == id), "one dictation sent more than one id");
            Assert(savedAtSend.All(saved => saved?.ToString("D") == id), "the id was not in the database before each send");
            var row = Rows(mode.Name).Single();
            Assert(row.Status == TranscriptStatus.Completed && row.RecordingId == null, $"the {row.Status} row kept its id");
            Assert(row.Id.ToString("D") != id, "the id is the row's own id");

            rig.Cloud.OnSend = null;
            rig.Cloud.Reply(200, 200);
            ScriptGuardPorts.DictateOnce(rig.Orchestrator, mode);
            Assert(rig.Cloud.Ids[3] is { } next && next != id && rig.Cloud.Ids[4] == next, "the next dictation did not get its own id");
        }));

        run("recording id: History Retry repeats it after a failure and a restart, and success drops it", () => WithRig(rig =>
        {
            var row = rig.FailedRow();
            var id = row.RecordingId!.Value.ToString("D");
            // A refused retry, then the app starts again and another mode is picked.
            rig.Cloud.Reply(400);
            Assert(!rig.Retry(row.Id, HostedMode()), "the refused retry succeeded");
            HistoryService.Instance.RecoverOrphanedProcessingTranscripts();
            rig.Cloud.Reply(200, 200);
            Assert(rig.Retry(row.Id, HostedMode(cleanUp: true)), "the second retry failed");
            Assert(rig.Cloud.Ids.Count == 3 && rig.Cloud.Ids.All(sent => sent == id), "a retry changed the id");
            Assert(Saved(row.Id).RecordingId == null, "the final text left the id on the row");
        }));

        run("recording id: an interrupted recording is retried after a restart with the id it was sent with", () => WithRig(rig =>
        {
            var row = HistoryService.Instance.CreateProcessingTranscript(1, RowMode, rig.Audio);
            var id = row.RecordingId!.Value.ToString("D");
            HistoryService.Instance.RecoverOrphanedProcessingTranscripts();
            Assert(Saved(row.Id).Status == TranscriptStatus.Failed, "the interrupted row was not recovered");
            rig.Cloud.Reply(200);
            Assert(rig.Retry(row.Id, HostedMode()) && rig.Cloud.Ids.Single() == id, "the retry after a restart changed the id");
        }));

        run("recording id: a refused final save keeps it for the next retry", () => WithRig(rig =>
        {
            var row = rig.FailedRow();
            var id = row.RecordingId!.Value.ToString("D");
            var refused = HostedMode();
            refused.Name = RefusedMode;
            ExecSql("CREATE TRIGGER recording_id_refuse BEFORE UPDATE ON Transcripts " +
                $"WHEN NEW.Mode = '{RefusedMode}' BEGIN SELECT RAISE(ABORT, 'refused'); END;");
            rig.Cloud.Reply(200);
            Assert(!rig.Retry(row.Id, refused), "the refused final save was reported as a success");
            Assert(Saved(row.Id) is { Status: TranscriptStatus.Failed } kept && kept.RecordingId == row.RecordingId,
                "a refused final save lost the id");
            ExecSql("DROP TRIGGER recording_id_refuse;");
            rig.Cloud.Reply(200);
            Assert(rig.Retry(row.Id, refused), "the retry after a refused save failed");
            Assert(rig.Cloud.Ids.SequenceEqual(new[] { id, id }), "the retry after a refused save changed the id");
            Assert(Saved(row.Id).RecordingId == null, "the second save left the id on the row");
        }));

        run("recording id: a row from before the column gets one, saved before the send, and a refused save does not stop the retry", () => WithRig(rig =>
        {
            var old = rig.FailedRow(withId: false);
            Guid? atSend = null;
            rig.Cloud.OnSend = () => atSend = Saved(old.Id).RecordingId;
            rig.Cloud.Reply(200);
            Assert(rig.Retry(old.Id, HostedMode()), "an old row could not be retried");
            Assert(rig.Cloud.Ids[0] is { } sent && atSend?.ToString("D") == sent, "an old row was sent without a saved id");

            var locked = rig.FailedRow(withId: false);
            rig.Cloud.OnSend = null;
            ExecSql("CREATE TRIGGER recording_id_refuse BEFORE UPDATE ON Transcripts " +
                "WHEN NEW.RecordingId IS NOT NULL BEGIN SELECT RAISE(ABORT, 'refused'); END;");
            rig.Cloud.Reply(200, 200);
            Assert(rig.Retry(locked.Id, HostedMode(cleanUp: true)), "an id that could not be saved stopped the retry");
            Assert(rig.Cloud.Ids[1] is { } unsaved && rig.Cloud.Ids[2] == unsaved, "the unsaved id was not kept for the clean-up");
        }));

        run("recording id: a row the database refused keeps it in the pending file until its text is final", () => WithRig(rig =>
        {
            var folder = Path.GetDirectoryName(rig.Audio)!;
            var path = Path.Combine(folder, PendingHistoryStore.FileName);
            var previous = HistoryService.Instance.ReplacePendingStoreForTests(new PendingHistoryStore(path));
            try
            {
                ExecSql("CREATE TRIGGER recording_id_refuse BEFORE INSERT ON Transcripts " +
                    $"WHEN NEW.Mode = '{RowMode}' BEGIN SELECT RAISE(ABORT, 'refused'); END;");
                var row = HistoryService.Instance.CreateProcessingTranscript(1, RowMode, rig.Audio);
                var id = row.RecordingId;
                Assert(id != null && new PendingHistoryStore(path).Get(row.Id)?.RecordingId == id, "the pending file does not hold the id");

                row.Status = TranscriptStatus.Completed;
                HistoryService.Instance.UpdateTranscript(row);
                Assert(row.RecordingId == null && new PendingHistoryStore(path).Get(row.Id) is { RecordingId: null },
                    "the final text left the id in the pending file");
            }
            finally
            {
                foreach (var row in HistoryService.Instance.GetAllTranscripts().Where(t => t.Mode == RowMode).ToList())
                    HistoryService.Instance.DeleteTranscript(row.Id);
                HistoryService.Instance.ReplacePendingStoreForTests(previous);
            }
        }));

        run("recording id: a call with no History row gets one of its own; text-only clean-up, own keys and local modes send none", () => WithRig(rig =>
        {
            rig.Cloud.Reply(200, 200, 200);
            rig.Transcribe(HostedMode(cleanUp: true));
            rig.Transcribe(HostedMode());
            var ids = rig.Cloud.Ids.ToArray();
            Assert(ids[0] != null && ids[1] == ids[0] && ids[2] != null && ids[2] != ids[0], "two calls did not send one id each");

            rig.Cloud.Reply(200);
            Await(rig.PostProcessing.ProcessPreservingBreaksAsync("some text", HostedMode(cleanUp: true), new ApplicationContext()));
            Assert(rig.Cloud.Paths[3] == "/post-process" && rig.Cloud.Ids[3] == null, "a text-only clean-up sent an id");

            var ownKey = HostedMode();
            ownKey.CloudProvider = "openai";
            ownKey.CloudTranscriptionModel = null;
            rig.Cloud.Reply(200);
            rig.Transcribe(ownKey);
            Assert(rig.Cloud.Ids.Count == 5 && rig.Cloud.Ids[4] == null, "an own-key request sent an id");

            var local = HostedMode();
            local.ProviderType = "local";
            rig.Transcribe(local, new LocalEngine());
            Assert(rig.Cloud.Ids.Count == 5, "a local mode sent a request");
        }));

        run("hosted cleanup: rejected markers keep the transcript after one request", () => WithRig(rig =>
        {
            var mode = HostedMode(cleanUp: true);
            foreach (var corrected in new[] { "<<", "--transcript--hello world--endtranscript--", "<screen_context>sample</screen_context>" })
            {
                rig.Cloud.Corrected = corrected;
                rig.Cloud.Reply(200);
                var before = rig.Cloud.Paths.Count;
                var result = Await(rig.PostProcessing.ProcessAsync("hello world", mode, new ApplicationContext()));
                Assert(rig.Cloud.Paths.Count == before + 1 && rig.Cloud.Paths[^1] == "/post-process", "expected one cleanup request");
                Assert(!result.WasApplied && result.Text == "hello world", $"accepted hosted markers: {corrected}");
            }
        }));

        run("recording id: the routed Azure and Google requests carry it", () => WithRig(rig =>
        {
            foreach (var provider in new[] { "azure-mai", "google-chirp" })
            {
                var id = Guid.NewGuid();
                rig.Cloud.Reply(200);
                using var client = new HttpClient(rig.Cloud, disposeHandler: false);
                Await(HyperWhisperRoutedTranscriptionClient.TranscribeAsync(
                    client, provider, "Routed test", rig.Audio, language: "en", vocabulary: null, CancellationToken.None,
                    identity: ("test-key", true), recordingId: id));
                Assert(rig.Cloud.Ids[^1] == id.ToString("D"), $"{provider} sent '{rig.Cloud.Ids[^1]}'");
            }
        }));

        run("recording id: it stays out of the diagnostics archive and its logs", () => WithRig(rig =>
        {
            var row = rig.FailedRow();
            rig.Cloud.Reply(400);
            rig.Retry(row.Id, HostedMode());
            rig.Cloud.Reply(503, 200, 200);
            rig.Retry(row.Id, HostedMode(cleanUp: true));
            var id = rig.Cloud.Ids.Distinct().Single()!;

            var zip = Path.Combine(Path.GetDirectoryName(rig.Audio)!, "diagnostics.zip");
            LoggingService.ExportDiagnostics(zip);
            using var archive = ZipFile.OpenRead(zip);
            var sawRetry = false;
            foreach (var entry in archive.Entries)
            {
                using var reader = new StreamReader(entry.Open());
                var text = reader.ReadToEnd();
                sawRetry |= text.Contains(row.Id.ToString(), StringComparison.OrdinalIgnoreCase);
                Assert(!text.Contains(id, StringComparison.OrdinalIgnoreCase), $"{entry.FullName} holds the id");
            }
            Assert(sawRetry, "the archive does not hold this check's log lines");
        }));
    }

    // =========================================================================
    // RIG
    // =========================================================================

    private sealed class Rig : IDisposable
    {
        private readonly TranscriptionRetryHandler _retry;
        public FakeCloud Cloud { get; } = new();
        public PostProcessingService PostProcessing { get; }
        public TranscriptionOrchestrator Orchestrator { get; }
        public string Audio { get; }

        public Rig(string audio)
        {
            Audio = audio;
            var hosted = new HyperWhisperCloudService(
                () => new HttpClient(Cloud, disposeHandler: false), () => DateTime.UtcNow, () => ("test-key", true));
            PostProcessing = new PostProcessingService(
                new HttpClient(Cloud, disposeHandler: false), new LocalLlmModelService(), new LocalLlmService(), hosted);
            Orchestrator = new TranscriptionOrchestrator(
                new TranscriptionProviderFactory(_ => "test-key", Cloud, hosted), PostProcessing);
            _retry = new TranscriptionRetryHandler(
                TranscriptionRetryHandler.TranscribeWith(Orchestrator),
                transcript => HistoryService.Instance.UpdateTranscript(transcript),
                HistoryService.Instance.SaveRecordingId);
        }

        public Transcript FailedRow(bool withId = true)
        {
            var row = HistoryService.Instance.CreateProcessingTranscript(1, RowMode, Audio);
            Assert(row.RecordingId != null, "a new row has no id");
            if (!withId) row.RecordingId = null;
            row.Status = TranscriptStatus.Failed;
            HistoryService.Instance.UpdateTranscript(row);
            return row;
        }

        /// <summary>Retries the row as the database holds it now. False when the retry threw.</summary>
        public bool Retry(Guid rowId, Mode mode)
        {
            try
            {
                Await(_retry.RetryTranscriptionAsync(new TranscriptViewModel(Saved(rowId)), mode));
                return true;
            }
            catch (Exception ex) when (ex is TranscriptionException or DbUpdateException or Microsoft.Data.Sqlite.SqliteException)
            {
                return false;
            }
        }

        public void Transcribe(Mode mode, ITranscriptionProvider? local = null) =>
            Await(Orchestrator.TranscribeAsync(Audio, mode, vocabulary: null, localTranscriptionProvider: local, applicationContext: new ApplicationContext()));

        public void Dispose()
        {
            _retry.Dispose();
            Orchestrator.Dispose();
        }
    }

    private sealed class FakeCloud : HttpMessageHandler
    {
        private readonly Queue<int> _statuses = new();
        public List<string?> Ids { get; } = new();
        public List<string> Paths { get; } = new();
        public Action? OnSend { get; set; }
        public string Corrected { get; set; } = "clean words";

        public void Reply(params int[] statuses)
        {
            foreach (var status in statuses) _statuses.Enqueue(status);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            // The app warms the connection up when a dictation starts.
            if (request.RequestUri!.AbsolutePath == "/warmup")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            Ids.Add(request.Headers.TryGetValues(Header, out var values) ? values.Single() : null);
            Paths.Add(request.RequestUri.AbsolutePath);
            OnSend?.Invoke();
            var status = _statuses.Dequeue();
            var response = new HttpResponseMessage((HttpStatusCode)status)
            {
                Content = new StringContent(status == 200
                    ? System.Text.Json.JsonSerializer.Serialize(new { text = "cloud words", corrected = Corrected })
                    : "{\"error\":\"refused\"}"),
            };
            if (status == 503) response.Headers.TryAddWithoutValidation("Retry-After", "0");
            return Task.FromResult(response);
        }
    }

    private sealed class LocalEngine : ITranscriptionProvider
    {
        public bool IsAvailable => true;
        public string Name => "Local test";
        public Task<string> TranscribeAsync(
            string audioPath, string? language = null, IReadOnlyList<string>? vocabulary = null, CancellationToken cancellationToken = default) =>
            Task.FromResult("local words");
    }

    private static Mode HostedMode(bool cleanUp = false)
    {
        var mode = ModeDefaults.GetDefaultModes().Single();
        mode.Id = Guid.NewGuid();
        mode.Name = $"recording-id {mode.Id:N}";
        mode.ProviderType = "cloud";
        mode.CloudProvider = "hyperwhisper";
        mode.PostProcessingMode = cleanUp ? 1 : 0;
        mode.PostProcessingProvider = "hyperwhisper";
        mode.EnableScreenOCR = false;
        return mode;
    }

    private static Transcript Saved(Guid id) => HistoryService.Instance.GetTranscript(id)
        ?? throw new InvalidOperationException("the row is gone");

    private static List<Transcript> Rows(string mode)
    {
        using var db = new HyperWhisperDbContext();
        return db.Transcripts.AsNoTracking().Where(t => t.Mode == mode).ToList();
    }

    private static Guid? SavedId(string mode) => Rows(mode).Single().RecordingId;

    private static void ExecSql(string sql)
    {
        using var db = new HyperWhisperDbContext();
        db.Database.ExecuteSqlRaw(sql);
    }

    private static void WithRig(Action<Rig> check)
    {
        DatabaseInitializer.InitializeAsync().GetAwaiter().GetResult();
        var folder = Path.Combine(Path.GetTempPath(), "HyperWhisper.SmokeTests", $"recording-id-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        var audio = Path.Combine(folder, "recording.wav");
        File.WriteAllBytes(audio, new byte[44]);

        // No await below may wait on a WPF context an earlier case left on this thread.
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        using var rig = new Rig(audio);
        try
        {
            check(rig);
        }
        finally
        {
            ExecSql("DROP TRIGGER IF EXISTS recording_id_refuse;");
            using (var db = new HyperWhisperDbContext())
            {
                foreach (var id in db.Transcripts.Where(t => t.Mode != null && t.Mode.StartsWith("recording-id ")).Select(t => t.Id).ToList())
                    HistoryService.Instance.DeleteTranscript(id);
            }
            SynchronizationContext.SetSynchronizationContext(previous);
            try { Directory.Delete(folder, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static T Await<T>(Task<T> task) => task.GetAwaiter().GetResult();

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
