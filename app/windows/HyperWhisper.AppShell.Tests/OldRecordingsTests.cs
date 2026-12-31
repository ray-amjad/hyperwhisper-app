using HyperWhisper.Data;
using HyperWhisper.Data.Entities;
using HyperWhisper.Services;
using static HyperWhisper.AppShell.Tests.TestAssert;

namespace HyperWhisper.AppShell.Tests;

/// <summary>Which rows the automatic cleaning takes, on a real database.</summary>
internal static class OldRecordingsTests
{
    public static void RunAll(Action<string, Action> run)
    {
        var root = Path.Combine(Path.GetTempPath(), $"hw-app-shell-{Guid.NewGuid():N}");
        Environment.SetEnvironmentVariable(AppPaths.AppDataRootOverrideEnvironmentVariable, root);
        using (var db = new HyperWhisperDbContext()) db.Database.EnsureCreated();

        run("a recording that is still being transcribed is never old", () =>
        {
            var now = DateTime.UtcNow;
            var running = Add(now.AddMinutes(-20), TranscriptStatus.Processing);
            var done = Add(now.AddMinutes(-20), TranscriptStatus.Completed);
            var failed = Add(now.AddMinutes(-20), TranscriptStatus.Failed);
            var fresh = Add(now.AddMinutes(-2), TranscriptStatus.Completed);

            var old = HistoryService.Instance.GetTranscriptsOlderThan(now.AddMinutes(-5)).Select(t => t.Id).ToHashSet();
            True(old.Contains(done) && old.Contains(failed), "a finished old recording was kept");
            True(!old.Contains(fresh), "a new recording was taken");
            True(!old.Contains(running), "a recording was taken while it was being transcribed");
        });

        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(root, recursive: true); } catch (IOException) { }
    }

    private static Guid Add(DateTime date, TranscriptStatus status)
    {
        using var db = new HyperWhisperDbContext();
        var row = new Transcript { Id = Guid.NewGuid(), Date = date, Status = status, Text = "words", Mode = "Default" };
        db.Transcripts.Add(row);
        db.SaveChanges();
        return row.Id;
    }
}
