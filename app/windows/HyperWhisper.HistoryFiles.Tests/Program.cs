using HyperWhisper.Data;
using HyperWhisper.HistoryFiles.Tests;
using HyperWhisper.Services;

// Prints PASS/FAIL per check and "x/y tests passed"; exits 1 on any failure.

var root = Path.Combine(Path.GetTempPath(), $"hw-history-files-{Guid.NewGuid():N}");
Environment.SetEnvironmentVariable(AppPaths.AppDataRootOverrideEnvironmentVariable, root);
using (var db = new HyperWhisperDbContext()) db.Database.EnsureCreated();

(string Name, Func<Task> Check)[] tests =
[
    .. TranscribeAgainTests.All,
    .. EditTextTests.All,
    .. StoppedFileJobTests.All,
    .. TrimmedCopyTests.All,
    .. OggTests.All,
    .. DictationBesideFileTests.All,
    .. ExplorerFolderTests.All,
];

var failures = 0;
foreach (var (name, check) in tests)
{
    try
    {
        await check();
        Console.WriteLine($"PASS {name}");
    }
    catch (Exception ex)
    {
        failures++;
        Console.WriteLine($"FAIL {name}: {ex.GetType().Name}: {ex.Message}");
    }
}

Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
try { Directory.Delete(root, recursive: true); } catch (IOException) { }
Console.WriteLine($"{tests.Length - failures}/{tests.Length} tests passed");
return failures == 0 ? 0 : 1;
