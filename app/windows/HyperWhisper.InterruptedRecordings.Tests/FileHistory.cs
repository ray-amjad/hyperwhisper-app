using System.Text.Json;
using HyperWhisper.Services;

namespace HyperWhisper.InterruptedRecordings.Tests;

public sealed record Row(Guid Id, DateTime StartedUtc, double DurationSeconds, string AudioPath);

/// <summary>
/// History in a JSON file, so rows outlive a killed process. <see cref="AtStep"/> runs when
/// the recovery reaches the named point.
/// </summary>
internal sealed class FileHistory(string file, string recordings) : IInterruptedRecordingHistory
{
    public Action<string>? AtStep { get; init; }
    public bool RefusesRows { get; init; }
    public bool RefusesMoves { get; init; }

    public List<Row> Rows =>
        File.Exists(file) ? JsonSerializer.Deserialize<List<Row>>(File.ReadAllText(file))! : [];

    public void Save(List<Row> rows) => File.WriteAllText(file, JsonSerializer.Serialize(rows));

    public string RecordingsFolder
    {
        get { AtStep?.Invoke("before-copy"); return recordings; }
    }

    public bool TryFind(Guid id, out string? audioPath)
    {
        AtStep?.Invoke("find");
        audioPath = Rows.Find(r => r.Id == id)?.AudioPath;
        return audioPath != null;
    }

    public bool NamesFile(string fileName) => Rows.Any(r => Path.GetFileName(r.AudioPath) == fileName);

    public bool Add(Guid id, DateTime startedUtc, double durationSeconds, string audioPath)
    {
        AtStep?.Invoke("before-row");
        if (RefusesRows) return false;
        // Like the database: a second row with one id is refused, loudly.
        if (Rows.Any(r => r.Id == id)) throw new InvalidOperationException("duplicate row");
        Save([.. Rows, new Row(id, startedUtc, durationSeconds, audioPath)]);
        AtStep?.Invoke("after-row");
        return true;
    }

    public void MoveTo(Guid id, string audioPath)
    {
        AtStep?.Invoke("before-move");
        if (RefusesMoves) return;
        Save([.. Rows.Select(r => r.Id == id ? r with { AudioPath = audioPath } : r)]);
        AtStep?.Invoke("after-move");
    }
}
