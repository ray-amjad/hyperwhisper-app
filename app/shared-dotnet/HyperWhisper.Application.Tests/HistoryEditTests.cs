using HyperWhisper.Data.Entities;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.PortableApplication.Persistence;
using HyperWhisper.PortableApplication.Transcription;
using HyperWhisper.PortableApplication.ViewModels;

/// <summary>Correcting a transcript in History, as the Mac's Edit and Done do.</summary>
internal static class HistoryEditTests
{
    private static readonly DateTime Day = new(2026, 12, 30, 9, 0, 0, DateTimeKind.Utc);

    public static async Task RunAsync(Func<string, IAppPaths> paths, string root)
    {
        var database = new ApplicationDb(paths(root));
        await database.MigrateAsync();
        var repository = new HistoryRepository(database);
        var processed = Row("said", TranscriptStatus.Completed, 3, raw: "sayd", postProcessed: "said");
        var plain = Row("plain", TranscriptStatus.Completed, 2, raw: "plain");
        var running = Row("running", TranscriptStatus.Processing, 1);
        foreach (var row in new[] { processed, plain, running }) await repository.AddAsync(row);

        // The corrected text is saved. The original transcription stays.
        using var history = new HistoryViewModel(repository);
        await history.RefreshAsync();
        Assert(history.CanEdit && !history.IsEditing, "a finished row could not be edited");
        history.BeginEdit();
        Assert(history.IsEditing && history.EditText == "said" && !history.CanShowRawTranscript, "Edit did not open the shown text");
        history.EditText = "said, corrected";
        await history.SaveEditAsync();
        var saved = (await repository.GetAsync(processed.Id))!;
        Assert(saved.Text == "said, corrected" && saved.PostProcessedText == "said, corrected" && saved.TranscribedText == "sayd",
            "the corrected text was not saved, or the original transcription was changed");
        Assert(!history.IsEditing && history.DetailText == "said, corrected" && history.Selected?.Id == processed.Id
            && history.Items[0].Text == "said, corrected" && history.GroupedItems.OfType<Transcript>().First().Text == "said, corrected",
            "the row did not show the corrected text in its place");

        // A row without processed text does not gain one: it would change what the row says it is.
        history.UpdateSelection([history.Items.Single(item => item.Id == plain.Id)]);
        history.BeginEdit();
        history.EditText = "plain, corrected";
        await history.SaveEditAsync();
        saved = (await repository.GetAsync(plain.Id))!;
        Assert(saved is { Text: "plain, corrected", PostProcessedText: null, TranscribedText: "plain" }, "a plain row was saved wrongly");

        // The original transcription is not editable, nor is a row that is being transcribed.
        history.ShowRawTranscript = true;
        Assert(!history.CanEdit, "the original transcription could be edited");
        history.UpdateSelection([history.Items.Single(item => item.Id == running.Id)]);
        history.BeginEdit();
        Assert(!history.CanEdit && !history.IsEditing, "a running row could be edited");
        Assert(!await repository.UpdateTextAsync(running.Id, "x") && (await repository.GetAsync(running.Id))!.Text == "running",
            "a running row was written");

        // Another row drops the draft, and nothing is saved.
        history.UpdateSelection([history.Items.Single(item => item.Id == plain.Id)]);
        history.BeginEdit();
        history.EditText = "a draft";
        history.UpdateSelection([history.Items.Single(item => item.Id == processed.Id)]);
        Assert(!history.IsEditing && (await repository.GetAsync(plain.Id))!.Text == "plain, corrected", "leaving the row kept or saved the draft");

        // A dictation that finishes meanwhile reloads the list. The draft and its row stay, even when the list
        // on screen lets go of its selection while the rows are replaced.
        history.UpdateSelection([history.Items.Single(item => item.Id == plain.Id)]);
        history.BeginEdit();
        history.EditText = "a draft";
        history.Items.CollectionChanged += ListLetsGo;
        await repository.AddAsync(Row("newer", TranscriptStatus.Completed, 5));
        await history.RefreshAsync();
        history.Items.CollectionChanged -= ListLetsGo;
        Assert(history.IsEditing && history.EditText == "a draft" && history.Selected?.Id == plain.Id && history.Items[0].Text == "newer",
            "a reload took the draft away");

        // The row was deleted elsewhere: the text stays in the box and the page says why.
        await repository.DeleteAsync(plain.Id);
        await history.SaveEditAsync();
        Assert(history.IsEditing && history.EditText == "a draft" && history.Status.ErrorCode == "history.edit_failed",
            "a failed save lost the text");

        // The list shows a retried row as failed until the retry ends. Its text must not be opened meanwhile:
        // Done would then write the old failure over the new transcription.
        var audio = Path.Combine(root, "failed.wav");
        await File.WriteAllBytesAsync(audio, [1]);
        var failed = Row("Transcription failed", TranscriptStatus.Failed, 9);
        failed.AudioFilePath = audio;
        await repository.AddAsync(failed);
        var answer = new TaskCompletionSource<PortableTranscriptionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var retrying = new HistoryViewModel(repository, retry: (_, _) => answer.Task);
        await retrying.RefreshAsync();
        Assert(retrying.CanEdit, "a failed row could not be edited");
        var retry = retrying.RetryAsync();
        retrying.BeginEdit();
        Assert(!retrying.CanEdit && !retrying.IsEditing, "a row that is retried could be edited");
        answer.SetResult(PortableTranscriptionResult.Success("said", "test"));
        await retry;
        Assert(retrying.CanEdit, "the row could not be edited after its retry");

        void ListLetsGo(object? sender, EventArgs args) => history.UpdateSelection([]);
    }

    private static Transcript Row(string text, TranscriptStatus status, int minutes, string? raw = null, string? postProcessed = null) => new()
    {
        Text = text, TranscribedText = raw, PostProcessedText = postProcessed, Status = status, Date = Day.AddMinutes(minutes),
    };

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
