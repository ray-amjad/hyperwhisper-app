// CUSTOM ENDPOINT KEYS ACROSS A BACKUP IMPORT (#2480)
//
// A custom endpoint's stored API key belongs to the address the user saved it for. An
// import keeps the key only for an endpoint that is already here with the same address.
// The Linux twin is HyperWhisper.Backup.Application.Tests/CustomEndpointKeyImportTests.cs.

using System.IO;
using System.Text.Json;
using HyperWhisper.Data;
using HyperWhisper.Data.Entities;
using HyperWhisper.Localization;
using HyperWhisper.Models;
using HyperWhisper.Services;
using HyperWhisper.Services.Platform;
using HyperWhisper.Views.Pages.Settings;
using Microsoft.EntityFrameworkCore;

namespace HyperWhisper.SmokeTests;

internal static class CustomEndpointKeyImportChecks
{
    private const string Url = "https://llm.example.com/v1/chat/completions";
    private const string OtherUrl = "https://other.example.com/v1/chat/completions";
    private const string Key = "placeholder-endpoint-key";
    private static readonly Guid Id = Guid.Parse("11111111-2222-4333-8444-555555555555");
    private static readonly Guid SecondId = Guid.Parse("66666666-7777-4888-8999-aaaaaaaaaaaa");

    private static readonly JsonSerializerOptions CamelCase = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static void RunAll(Action<string, Action> run)
    {
        foreach (var replace in new[] { false, true })
        {
            var kind = replace ? "replace" : "merge";

            run($"backup: a {kind} import never keeps an endpoint key for a different address — issue #2480", () => WithEndpoint((settings, vault) =>
            {
                var outcome = Apply(settings, vault, replace, Endpoint(Id, OtherUrl));
                Assert(outcome == (1, 0), $"the outcome is {outcome}, expected one key removed");
                Assert(UrlOf(settings, Id) == OtherUrl, "the imported address was not applied");
                Assert(vault.KeyOf(Id) is null, "the stored key stayed with an address it was not saved for");
                Assert(vault.UrlAtDelete == Url, $"the key was removed while the address was already '{vault.UrlAtDelete}'");
            }));

            run($"backup: a {kind} import keeps the endpoint key of an unchanged address — issue #2480", () => WithEndpoint((settings, vault) =>
            {
                var outcome = Apply(settings, vault, replace, Endpoint(Id, " HTTPS://LLM.example.com:443/v1/chat/completions "));
                Assert(outcome == (0, 0) && vault.KeyOf(Id) == Key, $"an unchanged address lost its key ({outcome})");
            }));

            run($"backup: a {kind} import leaves out an endpoint whose key cannot be removed — issue #2480", () =>
            {
                foreach (var failRead in new[] { false, true })
                {
                    WithEndpoint((settings, vault) =>
                    {
                        vault.FailDelete = !failRead;
                        vault.FailRead = failRead;
                        var outcome = Apply(settings, vault, replace, Endpoint(Id, OtherUrl));
                        Assert(outcome == (0, 1), $"the outcome is {outcome}, expected one endpoint refused");
                        Assert(UrlOf(settings, Id) == Url && vault.KeyOf(Id) == Key, "the refused endpoint did not keep its address and key");

                        // Not here at all: it is not added next to a key that may still be stored.
                        settings.CustomEndpoints = new List<CustomPostProcessingEndpoint>();
                        outcome = Apply(settings, vault, replace, Endpoint(Id, OtherUrl));
                        Assert(outcome == (0, 1) && UrlOf(settings, Id) is null, $"an endpoint was added next to its old key ({outcome})");
                    });
                }
            });

            run($"backup: a {kind} import whose endpoint list cannot be saved keeps the old address and its key — issue #2480", () =>
            {
                foreach (var failWrite in new[] { false, true })
                {
                    WithEndpoint((settings, vault) =>
                    {
                        vault.FailWrite = failWrite;
                        // A folder in the place of the temporary file makes every save fail.
                        var blocker = Path.Combine(AppPaths.AppDataRoot, "settings.json.tmp");
                        Directory.CreateDirectory(blocker);
                        try
                        {
                            var outcome = Apply(settings, vault, replace, Endpoint(Id, OtherUrl), Endpoint(SecondId, OtherUrl));
                            Assert(outcome == (failWrite ? 1 : 0, 2), $"the outcome is {outcome}, expected both endpoints left out");
                        }
                        finally
                        {
                            Directory.Delete(blocker);
                        }

                        Assert(UrlOf(settings, Id) == Url && UrlOf(settings, SecondId) is null, "the old list is not back in use");
                        var onDisk = File.ReadAllText(Path.Combine(AppPaths.AppDataRoot, "settings.json"));
                        Assert(onDisk.Contains(Url, StringComparison.Ordinal) && !onDisk.Contains(OtherUrl, StringComparison.Ordinal),
                            "settings.json does not hold the old address");
                        Assert(vault.UrlAtDelete == Url, "the key was not removed before the save");
                        Assert(vault.KeyOf(Id) == (failWrite ? null : Key), "the key of the address that stayed was not put back");
                        Assert(failWrite || vault.UrlAtWrite == Url, $"the key was put back while the address was '{vault.UrlAtWrite}'");
                    });
                }
            });
        }

        run("backup: an endpoint dropped by a replace import does not get its old key back — issue #2480", () => WithEndpoint((settings, vault) =>
        {
            Apply(settings, vault, replace: true, Endpoint(SecondId, OtherUrl));
            Assert(UrlOf(settings, Id) is null, "the replace import did not drop the endpoint");
            Apply(settings, vault, replace: false, Endpoint(Id, OtherUrl));
            Assert(UrlOf(settings, Id) == OtherUrl && vault.KeyOf(Id) is null, "a re-added endpoint picked up an old key");
        }));

        run("backup: Import Selected and Import remove the key of a changed endpoint address — issue #2480", () =>
        {
            DatabaseInitializer.InitializeAsync().GetAwaiter().GetResult();
            WithEndpoint((settings, vault) => WithBackupFile(null, path =>
            {
                var result = new BackupService(new ApiKeyService(vault)).ImportSelective(path, new ImportSelection { IncludeSettings = true });
                Assert(result.IsSuccess && result.Value!.CustomEndpointKeysRemoved == 1, $"the import did not report the key: {result.Error}");
                Assert(UrlOf(settings, Id) == OtherUrl && vault.KeyOf(Id) is null, "Import Selected kept a key for a different address");
            }));
            WithEndpoint((settings, vault) => WithBackupFile(null, path =>
            {
                var result = new BackupService(new ApiKeyService(vault)).Import(path, replaceExisting: false);
                Assert(result.IsSuccess, $"the import failed: {result.Error}");
                Assert(UrlOf(settings, Id) == OtherUrl && vault.KeyOf(Id) is null, "Import kept a key for a different address");
            }));
        });

        run("backup: a failed import keeps the endpoint address and its key — issue #2480", () =>
        {
            DatabaseInitializer.InitializeAsync().GetAwaiter().GetResult();
            var modeName = $"percy2480-{Guid.NewGuid():N}";
            var trigger = $"percy2480_{Guid.NewGuid():N}";
            // Only ever in the suite's own scratch profile.
            using (var probe = new HyperWhisperDbContext())
            {
                var database = Path.GetFullPath(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder(
                    probe.Database.GetConnectionString()).DataSource);
                Assert(database.StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase),
                    $"the database {database} is not under the suite's temp profile");
            }

            Execute($"CREATE TRIGGER {trigger} BEFORE INSERT ON Modes WHEN NEW.Name = '{modeName}' BEGIN SELECT RAISE(ABORT, 'refused'); END;");
            try
            {
                WithEndpoint((settings, vault) => WithBackupFile(modeName, path =>
                {
                    var result = new BackupService(new ApiKeyService(vault)).ImportSelective(
                        path, new ImportSelection { IncludeSettings = true, IncludeModes = true });
                    Assert(result.IsFailure, "the database step did not fail");
                    Assert(UrlOf(settings, Id) == Url && vault.KeyOf(Id) == Key, "a failed import changed an endpoint or its key");
                }));
            }
            finally
            {
                Execute($"DROP TRIGGER IF EXISTS {trigger};");
            }
        });

        run("backup: the import line names removed and refused endpoint keys — issue #2480", () =>
        {
            var settingsOnly = new ImportSelection { IncludeSettings = true };
            var removed = new ImportSummary { SettingsImported = true, CustomEndpointKeysRemoved = 1 };
            Assert(BackupExportSettingsPage.BuildImportSummary(removed, settingsOnly)
                    .Contains(Loc.S("settings.backup.import.summary.endpointKeysRemoved")),
                "the line does not say that a key was removed");
            Assert(!BackupExportSettingsPage.ImportHadFailure(removed, settingsOnly), "a removed key is reported as a problem");

            var refused = new ImportSummary { SettingsImported = true, CustomEndpointsNotApplied = 1 };
            Assert(BackupExportSettingsPage.BuildImportSummary(refused, settingsOnly)
                    .Contains(Loc.S("settings.backup.import.summary.endpointsNotApplied")),
                "the line does not say that an endpoint was left out");
            Assert(BackupExportSettingsPage.ImportHadFailure(refused, settingsOnly), "a refused endpoint is reported as a plain success");
        });
    }

    private static (int KeysRemoved, int NotApplied) Apply(
        SettingsService settings, Vault vault, bool replace, params CustomPostProcessingEndpoint[] imported)
        => UniversalBackupMapper.ApplyCustomEndpoints(imported.ToList(), settings, replace, new ApiKeyService(vault));

    private static CustomPostProcessingEndpoint Endpoint(Guid id, string url)
        => new() { Id = id, Name = "endpoint", EndpointURL = url, ModelName = "m-1" };

    private static string? UrlOf(SettingsService settings, Guid id)
        => settings.CustomEndpoints.FirstOrDefault(e => e.Id == id)?.EndpointURL;

    private static void WithEndpoint(Action<SettingsService, Vault> test)
    {
        var settings = SettingsService.Instance;
        var endpoints = settings.CustomEndpoints;
        var foreign = settings.BackupForeignPlatformExtensions;
        var unknownSettings = settings.BackupUnknownSettings;
        var unknownRoot = settings.BackupUnknownRootKeys;
        settings.CustomEndpoints = new List<CustomPostProcessingEndpoint> { Endpoint(Id, Url) };
        try
        {
            test(settings, new Vault(settings));
        }
        finally
        {
            settings.CustomEndpoints = endpoints;
            settings.BackupForeignPlatformExtensions = foreign;
            settings.BackupUnknownSettings = unknownSettings;
            settings.BackupUnknownRootKeys = unknownRoot;
        }
    }

    private static void WithBackupFile(string? modeName, Action<string> test)
    {
        var path = Path.Combine(Path.GetTempPath(), "HyperWhisper.SmokeTests", $"issue2480-{Guid.NewGuid():N}.hwbackup.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(new UniversalBackup
        {
            SchemaVersion = 2,
            ExportDate = DateTime.UtcNow,
            AppVersion = "smoke-2480",
            Platform = "windows",
            Settings = new UniversalSettings(),
            Modes = modeName is null
                ? null
                : [UniversalBackupMapper.MapMode(new Mode { Id = Guid.NewGuid(), Name = modeName, SortOrder = 20_100 })],
            PlatformExtensions = new Dictionary<string, JsonElement>
            {
                ["windows"] = JsonSerializer.SerializeToElement(
                    new { settings = new { customEndpoints = new[] { Endpoint(Id, OtherUrl) } } }, CamelCase)
            }
        }, new JsonSerializerOptions(CamelCase)
        {
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        }));
        try { test(path); }
        finally { try { File.Delete(path); } catch { } }
    }

    private static void Execute(string sql)
    {
        using var context = new HyperWhisperDbContext();
        context.Database.OpenConnection();
        using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class Vault(SettingsService settings) : IWindowsCredentialBackend
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal)
        {
            [$"CustomEndpoint_{Id}"] = Key
        };

        public bool FailRead { get; set; }
        public bool FailDelete { get; set; }
        public bool FailWrite { get; set; }
        public string? UrlAtDelete { get; private set; }
        public string? UrlAtWrite { get; private set; }

        public string? KeyOf(Guid id) => _values.GetValueOrDefault($"CustomEndpoint_{id}");

        public bool TryRead(string resource, string account, out string? value)
        {
            if (FailRead) throw new InvalidOperationException("expected backend failure");
            return _values.TryGetValue(account, out value);
        }

        public void Write(string resource, string account, string value)
        {
            if (FailWrite) throw new InvalidOperationException("expected backend failure");
            UrlAtWrite = UrlOf(settings, Id);
            _values[account] = value;
        }

        public void Delete(string resource, string account)
        {
            if (FailDelete) throw new InvalidOperationException("expected backend failure");
            UrlAtDelete = UrlOf(settings, Id);
            _values.Remove(account);
        }
    }
}
