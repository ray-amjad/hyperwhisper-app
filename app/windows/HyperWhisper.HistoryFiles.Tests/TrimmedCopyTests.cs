using HyperWhisper.Data.Entities;
using static HyperWhisper.HistoryFiles.Tests.TestAssert;

namespace HyperWhisper.HistoryFiles.Tests;

/// <summary>The recording without its silence stays on the row, and never without one.</summary>
internal static class TrimmedCopyTests
{
    public static (string, Func<Task>)[] All =>
    [
        ("trimmed: the copy moves to the recordings and is named on the row", KeepsTheCopy),
        ("trimmed: a compressed copy is kept as M4A and the WAV goes", KeepsTheCompressedCopy),
        ("trimmed: a retry's copy replaces the earlier one", ReplacesTheEarlierCopy),
        ("trimmed: a row that is gone takes the copy with it, uncompressed", NoRow),
        ("trimmed: a caller that read the row earlier does not lose the copy", StaleSave),
        ("trimmed: deleting the row deletes both files", DeletesBoth),
        ("trimmed: a row that goes while the copy is compressed leaves no file", RowGoesMeanwhile),
    ];

    private static string Scratch()
    {
        var path = Path.Combine(Path.GetTempPath(), $"vad-{Guid.NewGuid():N}.wav");
        File.WriteAllBytes(path, [9, 9, 9]);
        return path;
    }

    private static string Folder => Services.StorageService.Instance.GetRecordingsFolder();

    private static int TrimmedFiles => Directory.GetFiles(Folder, "*_trimmed*").Length;

    private static string Keep(Transcript row, Func<string, string?>? compress = null)
    {
        var scratch = Scratch();
        Rows.History.SaveTrimmedCopy(row.Id, scratch, compress ?? (_ => null));
        Assert(!File.Exists(scratch), "the scratch file is still there");
        return Rows.Saved(row.Id).TrimmedAudioFilePath ?? throw new InvalidOperationException("no path on the row");
    }

    private static Task KeepsTheCopy()
    {
        var row = Rows.Add(TranscriptStatus.Completed);
        var kept = Keep(row);
        Equal(Folder, Path.GetDirectoryName(kept), "folder");
        Assert(File.ReadAllBytes(kept).SequenceEqual(new byte[] { 9, 9, 9 }), "another file was kept");
        Equal("final words", Rows.Saved(row.Id).Text, "text");
        Assert(File.Exists(Rows.Saved(row.Id).AudioFilePath), "the recording is gone");
        return Task.CompletedTask;
    }

    private static Task KeepsTheCompressedCopy()
    {
        var kept = Keep(Rows.Add(TranscriptStatus.Completed), wav =>
        {
            var m4a = Path.ChangeExtension(wav, ".m4a");
            File.Move(wav, m4a);
            return m4a;
        });
        Equal(".m4a", Path.GetExtension(kept), "extension");
        Assert(File.Exists(kept), "the kept file is gone");
        return Task.CompletedTask;
    }

    private static Task ReplacesTheEarlierCopy()
    {
        var row = Rows.Add(TranscriptStatus.Completed);
        var first = Keep(row);
        var second = Keep(row);
        Assert(!File.Exists(first) && File.Exists(second), "the earlier copy stayed or the new one went");
        return Task.CompletedTask;
    }

    private static Task NoRow()
    {
        var before = TrimmedFiles;
        var scratch = Scratch();
        var compressed = false;
        Rows.History.SaveTrimmedCopy(Guid.NewGuid(), scratch, _ => { compressed = true; return null; });
        Assert(!File.Exists(scratch) && !compressed, "the copy stayed or was compressed");
        Equal(before, TrimmedFiles, "files");
        return Task.CompletedTask;
    }

    private static Task StaleSave()
    {
        var row = Rows.Add(TranscriptStatus.Completed);
        var kept = Keep(row);
        Equal(null, row.TrimmedAudioFilePath, "the caller's row before its save");
        row.Text = "later";
        Rows.History.UpdateTranscript(row);
        Equal(kept, Rows.Saved(row.Id).TrimmedAudioFilePath, "the path after the save");
        return Task.CompletedTask;
    }

    private static Task DeletesBoth()
    {
        var row = Rows.Add(TranscriptStatus.Completed);
        var kept = Keep(row);
        Rows.History.DeleteTranscript(row.Id);
        Assert(!File.Exists(kept) && !File.Exists(row.AudioFilePath), "a file stayed");
        return Task.CompletedTask;
    }

    private static Task RowGoesMeanwhile()
    {
        var row = Rows.Add(TranscriptStatus.Completed);
        var before = TrimmedFiles;
        var scratch = Scratch();
        Rows.History.SaveTrimmedCopy(row.Id, scratch, _ => { Rows.History.DeleteTranscript(row.Id); return null; });
        Assert(!File.Exists(scratch), "the scratch file is still there");
        Equal(before, TrimmedFiles, "files");
        return Task.CompletedTask;
    }
}
