using HyperWhisper.Services;
using static HyperWhisper.HistoryFiles.Tests.TestAssert;

namespace HyperWhisper.HistoryFiles.Tests;

/// <summary>"Show in Explorer" names exactly one file.</summary>
internal static class ExplorerFolderTests
{
    public static (string, Func<Task>)[] All =>
    [
        ("folder: a path with spaces and commas stays one file", () =>
        {
            var path = Path.Combine(Path.GetTempPath(), "My recordings, 2026", "a b,c.m4a");
            Equal($"/select,\"{path}\"", ExplorerFolder.SelectArguments(path), "arguments");
            return Task.CompletedTask;
        }),
        ("folder: Explorer gets a full path", () =>
        {
            Equal($"/select,\"{Path.GetFullPath("a.wav")}\"", ExplorerFolder.SelectArguments("a.wav"), "arguments");
            return Task.CompletedTask;
        }),
    ];
}
