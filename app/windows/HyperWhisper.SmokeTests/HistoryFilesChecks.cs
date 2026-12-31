// HISTORY: "RETRY WITH...", EDITING, THE FILE AND ITS TRIMMED VERSION
//
// The window half. What happens to rows and files is in HyperWhisper.HistoryFiles.Tests,
// which runs without Windows.

using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using HyperWhisper.Data;
using HyperWhisper.Data.Entities;
using HyperWhisper.Localization;
using HyperWhisper.Services;
using HyperWhisper.Services.FileJobs;
using HyperWhisper.Services.Transcription;
using HyperWhisper.ViewModels;

namespace HyperWhisper.SmokeTests;

internal static class HistoryFilesChecks
{
    public static void RunAll(Action<string, Action> run)
    {
        run("retry with: a completed recording gets a new row in the picked mode and keeps its own text", () => WithRow(row =>
        {
            var mode = new Mode { Id = Guid.NewGuid(), Name = "Second mode", ProviderType = "cloud", CloudProvider = "openai" };
            var history = Page(row, (_, picked, _, _, _, _, _) =>
                Task.FromResult(new TranscriptionResult("second raw", "second words", picked.Name)));
            history.FindModeOverride = _ => mode;
            Assert(history.SelectedTranscript!.CanTranscribeAgain && !history.SelectedTranscript.CanRetryNow,
                "a completed row must offer Retry With... and not Retry");

            history.RetryWithModeCommand.ExecuteAsync(mode).GetAwaiter().GetResult();

            var made = HistoryService.Instance.GetAllTranscripts().Single(t => t.Mode == mode.Name);
            try
            {
                Assert(made.Text == "second words" && made.Status == TranscriptStatus.Completed && made.RetryCount == 0,
                    $"the new row is {made.Status}, '{made.Text}', {made.RetryCount}");
                Assert(HistoryService.Instance.GetTranscript(row.Id)!.Text == "first words", "the first row lost its text");
            }
            finally
            {
                HistoryService.Instance.DeleteTranscript(made.Id);
            }
        }));

        run("retry with: a failure is on the new row and shows no box; a deleted mode sends nothing and says so", () => WithRow(row =>
        {
            var mode = new Mode { Id = Guid.NewGuid(), Name = "Failing mode", ProviderType = "cloud", CloudProvider = "openai" };
            var calls = 0;
            var boxes = new List<string>();
            var history = Page(row, (_, _, _, _, _, _, _) =>
            {
                calls++;
                return Task.FromException<TranscriptionResult>(new InvalidOperationException("boom"));
            });
            history.ShowRetryFailedOverride = boxes.Add;

            history.FindModeOverride = _ => null;
            history.RetryWithModeCommand.ExecuteAsync(mode).GetAwaiter().GetResult();
            Assert(calls == 0 && boxes.SequenceEqual([Loc.S("errors.noModeSelected")]), $"{calls} calls, [{string.Join(" | ", boxes)}]");

            boxes.Clear();
            history.FindModeOverride = _ => mode;
            history.RetryWithModeCommand.ExecuteAsync(mode).GetAwaiter().GetResult();
            var made = HistoryService.Instance.GetAllTranscripts().Single(t => t.Mode == mode.Name);
            try
            {
                Assert(calls == 1 && boxes.Count == 0 && made.Status == TranscriptStatus.Failed && made.FailedReason == "boom",
                    $"{calls} calls, {boxes.Count} boxes, the new row is {made.Status}, '{made.FailedReason}'");
                Assert(!history.FileJobs.IsBusy, "the gate stayed held");
            }
            finally
            {
                HistoryService.Instance.DeleteTranscript(made.Id);
            }
        }));

        run("edit: Done saves the draft, another selection drops it, and a row that is retried has no editor", () => WithRow(row =>
        {
            var history = Page(row, (_, _, _, _, _, _, _) => throw new InvalidOperationException("not used"));
            var shown = history.SelectedTranscript!;
            history.ToggleTextEditCommand.Execute(null);
            Assert(history.IsEditingText && history.EditedText == "first words", $"the draft is '{history.EditedText}'");
            history.EditedText = "my words";
            Assert(HistoryService.Instance.GetTranscript(row.Id)!.Text == "first words", "the draft was saved before Done");
            history.ToggleTextEditCommand.Execute(null);
            Assert(!history.IsEditingText && HistoryService.Instance.GetTranscript(row.Id)!.Text == "my words", "Done did not save");

            history.ToggleTextEditCommand.Execute(null);
            history.ShowRawText = true;
            Assert(!history.CanEditText, "the raw text can be edited");
            history.ShowRawText = false;
            shown.IsRetrying = true;
            Assert(!history.CanEditText, "a row that is retried can be edited");
        }));

        run("folder: the selected recording's file is shown; a file that is gone says so", () => WithRow(row =>
        {
            var history = Page(row, (_, _, _, _, _, _, _) => throw new InvalidOperationException("not used"));
            var shown = new List<string>();
            var boxes = new List<string>();
            history.ShowFileOverride = shown.Add;
            history.ShowRetryFailedOverride = boxes.Add;
            history.ShowInFolderCommand.Execute(null);
            Assert(shown.SequenceEqual([row.AudioFilePath!]) && boxes.Count == 0, $"{shown.Count} shown, {boxes.Count} boxes");

            File.Delete(row.AudioFilePath!);
            history.ShowInFolderCommand.Execute(null);
            Assert(shown.Count == 1 && boxes.SequenceEqual([Loc.S("history.audio.notAvailable")]), $"{shown.Count} shown, {boxes.Count} boxes");
        }));

        run("trimmed: the player and Explorer use the trimmed file until the user unticks it", () => WithRow(row =>
        {
            var trimmed = Path.ChangeExtension(row.AudioFilePath!, null) + "_trimmed.wav";
            File.Copy(row.AudioFilePath!, trimmed);
            var shown = new List<string>();
            var history = Page(row, (_, _, _, _, _, _, _) => throw new InvalidOperationException("not used"));
            history.ShowFileOverride = shown.Add;
            SetField(history, "_playbackService", new AudioPlaybackService());
            SetField(history, "_playTrimmedAudio", true);
            Assert(!history.SelectedTranscript!.HasTrimmedAudio, "a row without a trimmed copy offers one");

            // What the row's event brings once the job has ended.
            row.TrimmedAudioFilePath = trimmed;
            history.SelectedTranscript.ApplyUpdate(row);
            Assert(history.SelectedTranscript.HasTrimmedAudio, "the trimmed copy is not offered");
            history.ShowInFolderCommand.Execute(null);
            history.PlayTrimmedAudio = false;
            history.ShowInFolderCommand.Execute(null);
            Assert(shown.SequenceEqual([trimmed, row.AudioFilePath!]), $"shown [{string.Join(" | ", shown)}]");
            ((AudioPlaybackService)history.GetType().GetField("_playbackService", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(history)!).Dispose();
            File.Delete(trimmed);
        }));

        run("player: a file that was loaded can be deleted after Unload", () => WithRow(row =>
        {
            using var player = new AudioPlaybackService();
            // A build machine without a sound card cannot load it, and must let go of it all the same.
            Assert(player.Load(row.AudioFilePath!) || NAudio.Wave.WaveInterop.waveOutGetNumDevs() == 0,
                "the test file did not load");
            player.Unload();
            Assert(!player.IsLoaded, "the file is still loaded");
            File.Delete(row.AudioFilePath!);
            Assert(!File.Exists(row.AudioFilePath), "the file is still there");
        }));
    }

    // =========================================================================
    // RIG
    // =========================================================================

    /// <summary>A History page on one row, without its timers and player.</summary>
    private static HistoryViewModel Page(Transcript row, TranscriptionRetryHandler.TranscribeAudio transcribe)
    {
        var history = (HistoryViewModel)RuntimeHelpers.GetUninitializedObject(typeof(HistoryViewModel));
        history.FileJobs = new FileJobGate();
        SetField(history, "_historyService", HistoryService.Instance);
        SetField(history, "_retryHandler", new TranscriptionRetryHandler(
            transcribe, saved => HistoryService.Instance.UpdateTranscript(saved)));
        // Straight to the field: selecting a row loads its audio into a player.
        SetField(history, "_selectedTranscript", new TranscriptViewModel(row));
        return history;
    }

    /// <summary>A completed row with a second of audio, deleted afterwards.</summary>
    private static void WithRow(Action<Transcript> check)
    {
        DatabaseInitializer.InitializeAsync().GetAwaiter().GetResult();
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        var audio = Path.Combine(StorageService.Instance.GetRecordingsFolder(), $"{Guid.NewGuid()}.wav");
        using (var writer = new NAudio.Wave.WaveFileWriter(audio, new NAudio.Wave.WaveFormat(16000, 16, 1)))
            writer.Write(new byte[32000], 0, 32000);
        var row = HistoryService.Instance.CreateProcessingTranscript(1.0, "First mode", audio);
        row.Text = row.TranscribedText = "first words";
        row.Status = TranscriptStatus.Completed;
        HistoryService.Instance.UpdateTranscript(row);
        try
        {
            check(row);
        }
        finally
        {
            HistoryService.Instance.DeleteTranscript(row.Id);
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    private static void SetField(object target, string name, object? value) =>
        (target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingFieldException(target.GetType().Name, name)).SetValue(target, value);

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
