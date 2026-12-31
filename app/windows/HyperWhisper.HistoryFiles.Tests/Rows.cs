using HyperWhisper.Data.Entities;
using HyperWhisper.Services;

namespace HyperWhisper.HistoryFiles.Tests;

/// <summary>Rows in the test database, each with its own audio file.</summary>
internal static class Rows
{
    public static readonly byte[] Audio = [1, 2, 3, 4, 5];

    public static HistoryService History => HistoryService.Instance;

    public static string WriteAudio(string extension = ".wav")
    {
        var path = Path.Combine(StorageService.Instance.GetRecordingsFolder(), $"{Guid.NewGuid()}{extension}");
        File.WriteAllBytes(path, Audio);
        return path;
    }

    public static Transcript Add(TranscriptStatus status, Action<Transcript>? change = null)
    {
        var row = History.CreateProcessingTranscript(12.5, "First mode", WriteAudio());
        row.Status = status;
        row.Text = "final words";
        row.TranscribedText = "raw words";
        row.PostProcessedText = "final words";
        change?.Invoke(row);
        History.UpdateTranscript(row);
        return row;
    }

    /// <summary>The row as the database holds it.</summary>
    public static Transcript Saved(Guid id) =>
        History.GetTranscript(id) ?? throw new InvalidOperationException($"row {id} is gone");
}
