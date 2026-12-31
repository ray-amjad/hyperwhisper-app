using HyperWhisper.Data.Entities;
using HyperWhisper.Localization;
using static HyperWhisper.HistoryFiles.Tests.TestAssert;

namespace HyperWhisper.HistoryFiles.Tests;

/// <summary>A file job that was cancelled or replaced leaves a row the user can retry.</summary>
internal static class StoppedFileJobTests
{
    public static (string, Func<Task>)[] All =>
    [
        ("stopped: a cancelled file keeps its row and audio, failed as cancelled", () =>
        {
            var row = Rows.History.CreateProcessingTranscript(3, "First mode", Rows.WriteAudio());
            Rows.History.KeepCancelledFileJob(row);
            var saved = Rows.Saved(row.Id);
            Equal(TranscriptStatus.Failed, saved.Status, "status");
            Equal(Loc.S("status.fileTranscriptionCancelled"), saved.FailedReason, "reason");
            Assert(File.Exists(saved.AudioFilePath), "the audio is gone");
            return Task.CompletedTask;
        }),
        ("stopped: text that had already arrived stays", () =>
        {
            var row = Rows.History.CreateProcessingTranscript(3, "First mode", Rows.WriteAudio());
            row.Text = "finished words";
            row.Status = TranscriptStatus.Completed;
            Rows.History.KeepCancelledFileJob(row);
            var saved = Rows.Saved(row.Id);
            Equal(TranscriptStatus.Completed, saved.Status, "status");
            Equal("finished words", saved.Text, "text");
            Equal(null, saved.FailedReason, "reason");
            return Task.CompletedTask;
        }),
        ("stopped: a row the user deleted meanwhile does not come back", () =>
        {
            var row = Rows.History.CreateProcessingTranscript(3, "First mode", Rows.WriteAudio());
            Rows.History.DeleteTranscript(row.Id);
            Rows.History.KeepCancelledFileJob(row);
            Assert(Rows.History.GetTranscript(row.Id) == null, "the row is back");
            return Task.CompletedTask;
        }),
    ];
}
