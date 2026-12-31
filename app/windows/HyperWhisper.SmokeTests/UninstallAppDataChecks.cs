// UNINSTALL "REMOVE ALL APP DATA"
//
// The uninstaller used to name settings.json but not settings.json.bak or
// settings.v2.json, so a reinstall restored everything the user had just asked it
// to remove. The deletes live in dependencies/UninstallAppData.iss, which no C#
// compiler sees; these checks tie that list to the files the app writes.

using System.IO;
using System.IO.Enumeration;
using System.Text.RegularExpressions;
using HyperWhisper.Services;
using HyperWhisper.SharedCore;

namespace HyperWhisper.SmokeTests;

internal static class UninstallAppDataChecks
{
    /// <summary>Folders the setup scripts or the shared script clear on their own.</summary>
    private static readonly string[] HandledFolders = ["Logs", "Models", "Temp"];

    /// <summary>Named in the platform adapter; nothing on Windows writes there.</summary>
    private static readonly string[] NeverWritten = ["Cache"];

    public static void RunAll(Action<string, Action> run)
    {
        run("uninstall: 'remove all app data' covers every file the app keeps", () =>
        {
            var windows = WindowsFolder();
            var patterns = Patterns(windows);
            var canonical = Path.GetFileName(SettingsDocumentSession.CanonicalPathFor("settings.json"));
            var names = new List<string>
            {
                "settings.json", "settings.json.bak", "settings.json.tmp",
                SettingsDocumentSession.DamagedCopyPathFor("settings.json"),
                canonical, canonical + ".tmp",
                PendingHistoryStore.FileName, PendingHistoryStore.FileName + ".unreadable",
                "hyperwhisper.db", "hyperwhisper.db-wal", "hyperwhisper.db-shm",
                "local-api.json", "muffle-restore.json",
            };

            // A file added later through AppPaths.Combine fails here until it is listed.
            var combined = Directory
                .EnumerateFiles(Path.Combine(windows, "HyperWhisper", "Services"), "*.cs", SearchOption.AllDirectories)
                .SelectMany(file => Regex.Matches(File.ReadAllText(file), "AppPaths\\.Combine\\(\"([^\"]+)\"\\)"))
                .Select(match => match.Groups[1].Value)
                .Except(HandledFolders)
                .Except(NeverWritten)
                .ToList();
            Assert(combined.Contains("kvstore.json"), "the source scan found no kvstore.json, so it is not scanning");
            names.AddRange(combined);

            var missed = names.Where(name => !patterns.Any(p => FileSystemName.MatchesSimpleExpression(p, name))).ToList();
            Assert(missed.Count == 0, "UninstallAppData.iss leaves behind: " + string.Join(", ", missed));
        });

        run("uninstall: 'remove all app data' never matches a recording", () =>
        {
            var patterns = Patterns(WindowsFolder());
            foreach (var kept in new[] { "Audio", "recordings", "recording.wav", "2026-12-23.m4a", "notes.json" })
            {
                Assert(!patterns.Any(p => FileSystemName.MatchesSimpleExpression(p, kept)),
                    $"a pattern in UninstallAppData.iss deletes '{kept}'");
            }
        });

        run("uninstall: both installers use the shared list, behind the Yes answer", () =>
        {
            foreach (var arch in new[] { "x64", "arm64" })
            {
                var script = File.ReadAllText(Path.Combine(WindowsFolder(), $"setup-{arch}.iss"));
                Assert(script.Contains("#include \"dependencies\\UninstallAppData.iss\"", StringComparison.Ordinal),
                    $"setup-{arch}.iss does not include UninstallAppData.iss");
                var yes = script.IndexOf("= IDYES then begin", StringComparison.Ordinal);
                Assert(yes > 0 && script.IndexOf("RemoveAppDataFiles(AppDataPath);", StringComparison.Ordinal) > yes,
                    $"setup-{arch}.iss does not call RemoveAppDataFiles after Yes");
            }
        });
    }

    private static List<string> Patterns(string windows)
    {
        var script = File.ReadAllText(Path.Combine(windows, "dependencies", "UninstallAppData.iss"));
        var patterns = Regex.Matches(script, @"DeleteAppDataFiles\(AppDataPath \+ '\\([^']+)'\)")
            .Select(match => match.Groups[1].Value)
            .ToList();
        Assert(patterns.Count > 0, "no DeleteAppDataFiles line found in UninstallAppData.iss");
        return patterns;
    }

    private static string WindowsFolder()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            var windows = Path.Combine(folder.FullName, "app", "windows");
            if (File.Exists(Path.Combine(windows, "setup-x64.iss"))) return windows;
        }

        throw new InvalidOperationException("app/windows not found above " + AppContext.BaseDirectory);
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
