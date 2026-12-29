// DICTATIONS A CRASH OR A QUIT CUT OFF: THE HISTORY SIDE
//
// HyperWhisper.InterruptedRecordings.Tests covers the files, the header repair and a second
// crash at each step, over a history in a JSON file. These checks run the same recovery over
// the real HistoryService, its database and its pending store, and drive the real
// AudioRecorderService through a quit and a failed cancel. Everything is in the suite's
// scratch profile.

using System.IO;
using HyperWhisper.Data;
using HyperWhisper.Data.Entities;
using HyperWhisper.Services;
using HyperWhisper.Services.Transcription;
using HyperWhisper.ViewModels;
using Microsoft.EntityFrameworkCore;
using NAudio.Wave;

namespace HyperWhisper.SmokeTests;

internal static class InterruptedRecordingChecks
{
    private const int Second = 32_000; // 16 kHz, 16-bit, mono

    private static HistoryService History => HistoryService.Instance;

    /// <param name="primeRecorder">A recorder that has recorded this many bytes to this path, with no device.</param>
    public static void RunAll(Action<string, Action> run, Func<string, int, AudioRecorderService> primeRecorder)
    {
        run("interrupted recording: becomes one failed row with its start time and duration, playable, once", () => WithCleanHistory(() =>
        {
            var path = Interrupted(3 * Second, out var id);
            var started = File.GetCreationTimeUtc(path);
            var announced = new List<Guid>();
            void OnAdded(object? sender, Transcript t) => announced.Add(t.Id);
            History.TranscriptAdded += OnAdded;
            try
            {
                Assert(Recover() == 1, "the recovery added no row");
                Assert(Recover() == 0, "a second start added a row");
            }
            finally
            {
                History.TranscriptAdded -= OnAdded;
            }

            Assert(announced.SequenceEqual(new[] { id }), $"History was told of {announced.Count} new rows");
            var row = OnlyRow();
            Assert(row.Id == id && row.Status == TranscriptStatus.Failed, $"row {row.Id} is {row.Status}");
            Assert(row.FailedReason == HistoryService.InterruptedReason && row.Text == HistoryService.InterruptedReason,
                $"the row says '{row.Text}' ({row.FailedReason})");
            Assert(Math.Abs((row.Date - started).TotalMilliseconds) < 1, $"dated {row.Date:O}, started {started:O}");
            Assert(row.Duration == 3, $"duration {row.Duration}");
            Assert(row.Mode == null && row.ModeId == null, $"the row claims the mode '{row.Mode}'");
            AssertMoved(row, path);
            using (var audio = AudioFileDecoder.Open(row.AudioFilePath!))
                Assert(Math.Abs(audio.TotalTime.TotalSeconds - 3) < 0.01, $"plays {audio.TotalTime}");

            Assert(History.DeleteTranscript(id).Value && !File.Exists(row.AudioFilePath), "deleting the row kept its audio");
            Assert(Recover() == 0, "a deleted recording came back");
        }));

        run("interrupted recording: plain Retry asks for a mode, and Retry With transcribes it", () => WithCleanHistory(() =>
        {
            var path = Interrupted(Second, out var id);
            Recover();
            var row = OnlyRow();
            var vm = new TranscriptViewModel(row);
            Assert(vm.CanRetry && vm.HasAudio, "the row offers no retry or no playback");
            var mode = new Mode { Name = "Interrupted retry", ProviderType = "cloud", CloudProvider = "openai" };
            // As macOS: a row with no mode never runs on one the user did not pick.
            Assert(RetryModeResolver.ResolveOriginalMode(new[] { mode }, vm.Mode) is null, "a plain Retry picked a mode");

            string? sent = null;
            using var handler = new TranscriptionRetryHandler(
                (audioPath, _, _, _, _, _, _) =>
                {
                    sent = audioPath;
                    return Task.FromResult(new TranscriptionResult("raw", "final", "Provider", null, null));
                },
                t => History.UpdateTranscript(t), History.SaveRecordingId);
            handler.RetryTranscriptionAsync(vm, mode).GetAwaiter().GetResult();

            var saved = OnlyRow();
            Assert(sent == row.AudioFilePath, "the retry sent another file");
            Assert(saved.Status == TranscriptStatus.Completed && saved.Text == "final" && saved.Mode == mode.Name,
                $"after the retry the row is {saved.Status} '{saved.Text}' in mode '{saved.Mode}'");
        }));

        run("interrupted recording: a row whose recovery crashed is finished, not added again", () => WithCleanHistory(() =>
        {
            var path = Interrupted(Second, out var id);
            Assert(new InterruptedRecordingHistory().Add(id, DateTime.UtcNow, 1, path), "the row was not stored");
            Assert(Recover() == 0, "a second row was added");
            AssertMoved(OnlyRow(), path);
        }));

        run("interrupted recording: a file a saved or pending row names gets no second row", () => WithCleanHistory(() =>
        {
            var path = Interrupted(Second, out _);
            var named = History.CreateProcessingTranscript(1, "interrupted named", path);
            Assert(Recover() == 0 && OnlyRow().Id == named.Id, "a file a saved row names got a second row");
            RefuseInserts();
            var pendingPath = Interrupted(Second, out _);
            History.CreateProcessingTranscript(1, null, pendingPath);
            AllowInserts();
            Assert(History.PendingTranscriptCount == 1, "the setup row is not pending");
            Assert(Recover() == 0 && History.GetAllTranscripts().Count == 2, "a file a pending row names got a second row");
            Assert(File.Exists(path) && File.Exists(pendingPath), "a row's audio was deleted");
        }));

        run("interrupted recording: a database that refuses the row keeps it pending, playable, and the next start moves it", () => WithCleanHistory(() =>
        {
            var path = Interrupted(Second, out var id);
            RefuseInserts();
            Assert(Recover() == 1, "the refused row was not kept");
            var pending = OnlyRow();
            Assert(History.PendingTranscriptCount == 1 && pending.Id == id && pending.AudioFilePath == path, "the pending row does not name the temp file");
            using (var audio = new WaveFileReader(path)) Assert(audio.Length == Second, "the pending row's audio does not play");

            AllowInserts();
            RestartPendingStore();
            Assert(History.FlushPendingTranscripts() == 1, "the next start did not save the pending row");
            Assert(Recover() == 0, "the next start added a second row");
            AssertMoved(OnlyRow(), path);
        }));

        run("interrupted recording: a row held only in memory leaves the file for the next start", () => WithCleanHistory(() =>
        {
            var path = Interrupted(Second, out _);
            var before = File.ReadAllBytes(path);
            RefuseInserts();
            var blocker = Path.GetTempFileName();
            var store = History.ReplacePendingStoreForTests(new PendingHistoryStore(Path.Combine(blocker, "pending.json")));
            Assert(Recover() == 0, "a row that an exit loses counted as added");
            Assert(File.ReadAllBytes(path).SequenceEqual(before), "the file was changed, so the next start would skip it");

            History.ReplacePendingStoreForTests(store);
            File.Delete(blocker);
            AllowInserts();
            Assert(Recover() == 1, "the next start did not recover it");
            AssertMoved(OnlyRow(), path);
        }));

        run("interrupted recording: a History subscriber that throws leaves a row that plays, and the next start finishes it", () => WithCleanHistory(() =>
        {
            void Throws(object? sender, Transcript t) => throw new InvalidOperationException("a subscriber failed");

            var path = Interrupted(Second, out _);
            History.TranscriptAdded += Throws;
            try { Assert(Recover() == 1, "the stored row was not finished"); }
            finally { History.TranscriptAdded -= Throws; }
            AssertMoved(OnlyRow(), path);
            using (var audio = new WaveFileReader(OnlyRow().AudioFilePath!)) Assert(audio.Length == Second, "the row's audio does not play");
            History.DeleteTranscript(OnlyRow().Id);

            path = Interrupted(Second, out _);
            History.TranscriptUpdated += Throws;
            try { Recover(); }
            finally { History.TranscriptUpdated -= Throws; }
            using (var audio = new WaveFileReader(OnlyRow().AudioFilePath!)) Assert(audio.Length == Second, "the moved row's audio does not play");
            Assert(Recover() == 0, "the next start added a second row");
            AssertMoved(OnlyRow(), path);

            // Not in the database yet: the untouched file must stay the lasting record.
            History.DeleteTranscript(OnlyRow().Id);
            path = Interrupted(Second, out _);
            var before = File.ReadAllBytes(path);
            RefuseInserts();
            History.TranscriptAdded += Throws;
            try { Assert(Recover() == 0, "a row the database refused counted as stored"); }
            finally { History.TranscriptAdded -= Throws; }
            Assert(File.ReadAllBytes(path).SequenceEqual(before), "the file of an unsaved row was changed");
            AllowInserts();
        }));

        run("interrupted recording: deleting a row whose move the database refused leaves no audio", () => WithCleanHistory(() =>
        {
            var path = Interrupted(Second, out var id);
            var copy = Path.Combine(StorageService.Instance.GetRecordingsFolder(), $"{id}.wav");
            Sql("CREATE TRIGGER interrupted_refuse BEFORE UPDATE ON Transcripts BEGIN SELECT RAISE(ABORT, 'refused'); END;");
            Assert(Recover() == 1 && OnlyRow().AudioFilePath == path && File.Exists(path), "the row does not name the temp file");
            Assert(!File.Exists(copy), "a copy no row names was left behind");
            Assert(History.DeleteTranscript(id).Value && !File.Exists(path), "deleting the row kept its audio");
            Assert(Recover() == 0, "a deleted recording came back");
        }));

        run("interrupted recording: a quit mid-recording is recovered, a stopped recording is not", () => WithCleanHistory(() =>
        {
            var quit = InterruptedRecordingFiles.NewPath(onboarding: false);
            primeRecorder(quit, Second).Dispose();
            var stopped = InterruptedRecordingFiles.NewPath(onboarding: false);
            using (var recorder = primeRecorder(stopped, Second)) Assert(recorder.StopRecording().IsSuccess, "the stop failed");

            Assert(Recover() == 1, "not exactly one recording was recovered");
            AssertMoved(OnlyRow(), quit);
            Assert(File.Exists(stopped), "the stopped recording was deleted");
            File.Delete(stopped);
        }));

        run("interrupted recording: a cancel whose stop failed discards the file", () => WithCleanHistory(() =>
        {
            var path = InterruptedRecordingFiles.NewPath(onboarding: false);
            using var recorder = primeRecorder(path, Second);
            // The writer fails to finish the header, as on a full disk.
            var writer = typeof(AudioRecorderService).GetField("_writer", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            ((WaveFileWriter)writer.GetValue(recorder)!).Dispose();
            var closed = new MemoryStream();
            writer.SetValue(recorder, new WaveFileWriter(closed, new WaveFormat(16000, 16, 1)));
            closed.Dispose();
            InterruptedRecordingFiles.MarkInterrupted(path);

            Assert(recorder.StopRecording() is { IsFailure: true, Exception: not null }, "the stop did not fail");
            recorder.DiscardFailedStop();
            Assert(!File.Exists(path) && Recover() == 0, "the cancelled recording was kept");
        }));
    }

    /// <summary>The recovery as App.OnStartup runs it, over this profile.</summary>
    private static int Recover() => InterruptedRecordingRecovery.Run(
        InterruptedRecordingFiles.Folder, DateTime.UtcNow.AddSeconds(1), new InterruptedRecordingHistory());

    /// <summary>A recording as a kill leaves it: NAudio's writer, never disposed.</summary>
    private static string Interrupted(int bytes, out Guid id)
    {
        var path = InterruptedRecordingFiles.NewPath(onboarding: false);
        Assert(Path.GetFullPath(path).StartsWith(Path.GetFullPath(AppPaths.AppDataRoot), StringComparison.OrdinalIgnoreCase),
            $"{path} is outside the scratch profile");
        InterruptedRecordingFiles.IsDictation(path, out id);
        var stream = new MemoryStream();
        new WaveFileWriter(stream, new WaveFormat(16000, 16, 1)).Write(new byte[bytes], 0, bytes);
        File.WriteAllBytes(path, stream.ToArray());
        return path;
    }

    private static Transcript OnlyRow()
    {
        var rows = History.GetAllTranscripts();
        Assert(rows.Count == 1, $"History has {rows.Count} rows, expected 1");
        return rows[0];
    }

    private static void AssertMoved(Transcript row, string tempPath)
    {
        Assert(Path.GetDirectoryName(row.AudioFilePath) == Path.TrimEndingDirectorySeparator(StorageService.Instance.GetRecordingsFolder()),
            $"the audio is in {row.AudioFilePath}");
        Assert(File.Exists(row.AudioFilePath), "the row's audio is missing");
        Assert(!File.Exists(tempPath), "the temp file is still there");
    }

    private static PendingHistoryStore RestartPendingStore() =>
        History.ReplacePendingStoreForTests(new PendingHistoryStore(PendingHistoryStore.DefaultPath));

    /// <summary>Refuses a row with no mode at once, so no check waits 30 s for a lock.</summary>
    private static void RefuseInserts() => Sql(
        "CREATE TRIGGER interrupted_refuse BEFORE INSERT ON Transcripts WHEN NEW.Mode IS NULL BEGIN SELECT RAISE(ABORT, 'refused'); END;");

    private static void AllowInserts() => Sql("DROP TRIGGER IF EXISTS interrupted_refuse;");

    private static void Sql(string sql)
    {
        using var context = new HyperWhisperDbContext();
        context.Database.ExecuteSqlRaw(sql);
    }

    /// <summary>Runs the check with an empty History and pending store, and puts the earlier rows back.</summary>
    private static void WithCleanHistory(Action check)
    {
        DatabaseInitializer.InitializeAsync().GetAwaiter().GetResult();
        List<Transcript> earlier;
        using (var context = new HyperWhisperDbContext())
        {
            earlier = context.Transcripts.AsNoTracking().ToList();
            context.Transcripts.ExecuteDelete();
        }
        var previous = History.ReplacePendingStoreForTests(new PendingHistoryStore(PendingHistoryStore.DefaultPath));
        // No wait below may land on a WPF context an earlier case left on this thread.
        var synchronization = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            check();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(synchronization);
            AllowInserts();
            foreach (var row in History.GetAllTranscripts()) History.DeleteTranscript(row.Id);
            History.ReplacePendingStoreForTests(previous);
            using var context = new HyperWhisperDbContext();
            context.Transcripts.AddRange(earlier);
            context.SaveChanges();
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
