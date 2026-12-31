using HyperWhisper.Data.Entities;
using HyperWhisper.Services.Transcription;
using static HyperWhisper.HistoryFiles.Tests.TestAssert;

namespace HyperWhisper.HistoryFiles.Tests;

/// <summary>"Retry With..." on any row: a new row, and the first one stays as it was.</summary>
internal static class TranscribeAgainTests
{
    public static (string, Func<Task>)[] All =>
    [
        ("again: a completed row stays, and a new row with its own audio gets the new text", KeepsTheFirstRow),
        ("again: a failed attempt is on the new row only", FailureIsOnTheNewRow),
        ("again: a row that never got its text passes its recording ID on; when the text is final both drop it", SharesTheRecordingId),
        ("again: another file job keeps the new row for Retry", ReplacedKeepsTheRow),
        ("again: replaced before there is a row leaves nothing behind", ReplacedBeforeTheRow),
        ("again: deleting the new row stops its transcription and leaves no audio", DeletingStops),
        ("again: deleting the first row keeps the new row's audio", OwnAudio),
        ("again: audio that cannot be copied makes no row", MissingAudio),
        ("again: a refused save is tried again", RefusedSave),
    ];

    private static Task<Transcript?> Run(
        Transcript source, Func<Transcript, CancellationToken, Task> transcribe, CancellationToken replaced = default) =>
        TranscribeAgainJob.RunAsync(Rows.History, source, source.AudioFilePath!, "Second mode", transcribe, replaced);

    private static Task Finish(Transcript row, string text)
    {
        row.Text = row.TranscribedText = text;
        row.Status = TranscriptStatus.Completed;
        Rows.History.UpdateTranscript(row);
        return Task.CompletedTask;
    }

    private static int RecordingFiles => Directory.GetFiles(Services.StorageService.Instance.GetRecordingsFolder()).Length;

    private static async Task KeepsTheFirstRow()
    {
        var source = Rows.Add(TranscriptStatus.Completed);
        string? sent = null;
        var made = await Run(source, (row, _) =>
        {
            sent = row.AudioFilePath;
            Equal(TranscriptStatus.Processing, Rows.Saved(row.Id).Status, "the new row while it runs");
            return Finish(row, "second words");
        });

        var first = Rows.Saved(source.Id);
        Equal("final words", first.Text, "the first row's text");
        Equal("First mode", first.Mode, "the first row's mode");
        Equal(0, first.RetryCount, "the first row's retry count");
        var second = Rows.Saved(made!.Id);
        Equal("second words", second.Text, "the new row's text");
        Equal("Second mode", second.Mode, "the new row's mode");
        Equal(12.5, second.Duration, "the new row's length");
        Assert(second.Id != first.Id && second.AudioFilePath != first.AudioFilePath, "the two rows share a file");
        Equal(second.AudioFilePath, sent, "the audio that was sent");
        Assert(File.ReadAllBytes(second.AudioFilePath!).SequenceEqual(Rows.Audio), "the copy is not the recording");
    }

    private static async Task FailureIsOnTheNewRow()
    {
        var source = Rows.Add(TranscriptStatus.Failed, row => row.FailedReason = "old reason");
        var made = await Run(source, (row, _) =>
        {
            row.Status = TranscriptStatus.Failed;
            row.FailedReason = "new reason";
            Rows.History.UpdateTranscript(row);
            return Task.CompletedTask;
        });
        Equal("old reason", Rows.Saved(source.Id).FailedReason, "the first row's reason");
        Equal("new reason", Rows.Saved(made!.Id).FailedReason, "the new row's reason");
    }

    private static async Task SharesTheRecordingId()
    {
        var failed = Rows.Add(TranscriptStatus.Failed);
        var id = failed.RecordingId ?? throw new InvalidOperationException("a new row has no recording ID");
        await Run(failed, (row, _) =>
        {
            Equal(id, row.RecordingId, "the copy of a failed row");
            return Finish(row, "words");
        });
        Equal(null, Rows.Saved(failed.Id).RecordingId, "the failed row after the text is final");

        var completed = Rows.Add(TranscriptStatus.Completed);
        completed.RecordingId = id; // a view model can still hold one
        await Run(completed, (row, _) =>
        {
            Assert(row.RecordingId is { } own && own != id, "a finished recording's ID was used again");
            return Finish(row, "words");
        });
    }

    private static async Task ReplacedKeepsTheRow()
    {
        using var replaced = new CancellationTokenSource();
        var made = await Run(Rows.Add(TranscriptStatus.Completed), async (_, token) =>
        {
            replaced.Cancel();
            await Task.Delay(Timeout.Infinite, token);
        }, replaced.Token);
        var row = Rows.Saved(made!.Id);
        Equal(TranscriptStatus.Failed, row.Status, "status");
        Equal("status.fileTranscriptionCancelled", row.FailedReason, "reason");
        Assert(File.Exists(row.AudioFilePath), "the audio is gone, so Retry cannot run");
    }

    private static async Task ReplacedBeforeTheRow()
    {
        var source = Rows.Add(TranscriptStatus.Completed);
        var (rows, files) = (Rows.History.GetAllTranscripts().Count, RecordingFiles);
        var made = await Run(source, (_, _) => throw new InvalidOperationException("it ran"), new CancellationToken(true));
        Assert(made == null, "it made a row");
        Equal(rows, Rows.History.GetAllTranscripts().Count, "rows");
        Equal(files, RecordingFiles, "audio files");
    }

    private static async Task DeletingStops()
    {
        string? audio = null;
        var made = await Run(Rows.Add(TranscriptStatus.Completed), async (row, token) =>
        {
            audio = row.AudioFilePath;
            Assert(Rows.History.DeleteTranscript(row.Id).Value, "the delete was refused");
            Assert(token.IsCancellationRequested, "the transcription runs on without its row");
            await Task.Delay(Timeout.Infinite, token);
        });
        Assert(Rows.History.GetTranscript(made!.Id) == null, "the deleted row came back");
        Assert(!File.Exists(audio), "the deleted row left its audio");
    }

    private static async Task OwnAudio()
    {
        var source = Rows.Add(TranscriptStatus.Completed);
        var made = await Run(source, (row, _) => Finish(row, "words"));
        Rows.History.DeleteTranscript(source.Id);
        Assert(File.Exists(Rows.Saved(made!.Id).AudioFilePath), "the new row lost its audio with the first one");
    }

    private static async Task MissingAudio()
    {
        var source = Rows.Add(TranscriptStatus.Completed);
        File.Delete(source.AudioFilePath!);
        var rows = Rows.History.GetAllTranscripts().Count;
        try
        {
            await Run(source, (_, _) => Task.CompletedTask);
        }
        catch (FileNotFoundException)
        {
            Equal(rows, Rows.History.GetAllTranscripts().Count, "rows");
            return;
        }

        throw new InvalidOperationException("missing audio was not reported");
    }

    private static async Task RefusedSave()
    {
        var made = await Run(Rows.Add(TranscriptStatus.Completed), (row, _) =>
        {
            row.Text = "late words";
            row.Status = TranscriptStatus.Completed;
            throw new InvalidOperationException("database is locked");
        });
        Equal("late words", Rows.Saved(made!.Id).Text, "the text after the second try");
    }
}
