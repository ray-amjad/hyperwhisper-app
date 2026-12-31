using HyperWhisper.Data.Entities;
using static HyperWhisper.HistoryFiles.Tests.TestAssert;

namespace HyperWhisper.HistoryFiles.Tests;

/// <summary>The text the user edited in History is stored, and nothing else changes.</summary>
internal static class EditTextTests
{
    public static (string, Func<Task>)[] All =>
    [
        ("edit: the shown text is stored and the raw transcription stays", ShownText),
        ("edit: a row without processed text does not get one", NoProcessedText),
        ("edit: values written meanwhile stay, and the page gets the saved row", KeepsOtherValues),
        ("edit: a deleted row is not brought back", DeletedRow),
    ];

    private static Task ShownText()
    {
        var row = Rows.Add(TranscriptStatus.Completed);
        Assert(Rows.History.SaveEditedText(row.Id, "my words\nline two"), "not saved");
        var saved = Rows.Saved(row.Id);
        Equal("my words\nline two", saved.Text, "text");
        Equal("my words\nline two", saved.PostProcessedText, "processed text");
        Equal("raw words", saved.TranscribedText, "raw text");
        return Task.CompletedTask;
    }

    private static Task NoProcessedText()
    {
        var row = Rows.Add(TranscriptStatus.Completed, r => r.PostProcessedText = null);
        Rows.History.SaveEditedText(row.Id, "");
        var saved = Rows.Saved(row.Id);
        Equal("", saved.Text, "text");
        Equal(null, saved.PostProcessedText, "processed text");
        return Task.CompletedTask;
    }

    private static Task KeepsOtherValues()
    {
        var row = Rows.Add(TranscriptStatus.Completed);
        var compressed = Rows.WriteAudio(".m4a");
        Rows.History.UpdateAudioFilePath(row.Id, compressed);

        Transcript? told = null;
        void Told(object? _, Transcript t) => told = t;
        Rows.History.TranscriptUpdated += Told;
        try { Rows.History.SaveEditedText(row.Id, "edited"); }
        finally { Rows.History.TranscriptUpdated -= Told; }

        Equal(compressed, Rows.Saved(row.Id).AudioFilePath, "the audio path");
        Equal("edited", told?.Text, "the row the page gets");
        Equal(compressed, told?.AudioFilePath, "the audio path the page gets");
        return Task.CompletedTask;
    }

    private static Task DeletedRow()
    {
        var row = Rows.Add(TranscriptStatus.Completed);
        Rows.History.DeleteTranscript(row.Id);
        Assert(!Rows.History.SaveEditedText(row.Id, "edited"), "a deleted row was saved");
        Assert(Rows.History.GetTranscript(row.Id) == null, "the row is back");
        return Task.CompletedTask;
    }
}
