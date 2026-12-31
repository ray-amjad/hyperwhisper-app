using System.Text;
using System.Text.Json.Nodes;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.PortableApplication.Persistence;
using HyperWhisper.PortableApplication.ViewModels;
using HyperWhisper.SharedCore;
using Microsoft.Data.Sqlite;

// #2480: a custom endpoint's stored API key belongs to the address the user saved it for.
// An import keeps the key only for an endpoint that is already here with the same address.
internal static class CustomEndpointKeyImportTests
{
    private const string Url = "https://llm.example.com/v1/chat/completions";
    private const string OtherUrl = "https://other.example.com/v1/chat/completions";
    private const string Key = "placeholder-endpoint-key";
    private static readonly Guid Id = Guid.Parse("11111111-2222-4333-8444-555555555555");
    private static readonly Guid SecondId = Guid.Parse("66666666-7777-4888-8999-aaaaaaaaaaaa");

    public static async Task RunAsync()
    {
        AddressRule();
        foreach (var slice in new[] { "linux", "windows" })
        {
            await WithHostAsync(async host =>
            {
                var result = await host.ImportAsync(slice, (Id, OtherUrl));
                Check(host.Store.Text(Id) is null, $"[{slice}] a stored key stayed with an address it was not saved for");
                Check(result.Value is { CustomEndpointKeysRemoved: 1, CustomEndpointsNotApplied: 0 },
                    $"[{slice}] the summary did not report the removed key: {result.Value}");
                Check(host.UrlOf(Id) == OtherUrl, $"[{slice}] the imported address was not applied");
                Check(host.Store.UrlsAtDelete is [Url], $"[{slice}] the new address was written before the key was removed");
            });
            await WithHostAsync(async host =>
            {
                var result = await host.ImportAsync(slice, (Id, " HTTPS://LLM.example.com:443/v1/chat/completions "));
                Check(result.Value is { CustomEndpointKeysRemoved: 0, CustomEndpointsNotApplied: 0 } && host.Store.Text(Id) == Key,
                    $"[{slice}] an unchanged address lost its key");
            });
        }

        // A test result is about one computer: it is neither exported nor taken from a file.
        await WithHostAsync(async host =>
        {
            PortableCustomPostProcessingEndpoint Saved() => host.Settings.Get<PortableCustomPostProcessingEndpoint[]>("customEndpoints", [])!.Single();
            host.Settings.Set("customEndpoints", new[] { Saved().WithTest(true) });
            var exported = await host.Service.ExportAsync();
            Check(exported.Contains(Url, StringComparison.Ordinal) && !exported.Contains("lastTest", StringComparison.Ordinal), "the backup carries a test result");
            var file = Backup("linux", (Id, Url)).Replace("\"modelName\":\"m-1\"",
                "\"modelName\":\"m-1\",\"lastTestSuccess\":true,\"lastTestedAt\":\"2026-01-01T00:00:00Z\"", StringComparison.Ordinal);
            Check(file.Contains("lastTestSuccess", StringComparison.Ordinal), "the test file has no test result");
            await host.Service.ImportAsync(file, BackupImportSelection.All);
            Check(Saved() is { Name: "Imported", LastTestSuccess: null, LastTestedAt: null }, "another computer's test result was taken over");
        });

        // One id twice in the file: a single differing address is enough.
        await WithHostAsync(async host =>
        {
            await host.ImportAsync("linux", (Id, Url), (Id, OtherUrl));
            Check(host.Store.Text(Id) is null, "a repeated id kept a key next to a different address");
        });

        // Dropped by one import, back in a later one: the key left behind is not picked up again.
        await WithHostAsync(async host =>
        {
            await host.ImportAsync("linux");
            Check(host.UrlOf(Id) is null, "the import did not replace the endpoint list");
            await host.ImportAsync("linux", (Id, OtherUrl));
            Check(host.UrlOf(Id) == OtherUrl && host.Store.Text(Id) is null, "a re-added endpoint picked up an old key");
        });

        // The key cannot be removed, or cannot be looked up: that endpoint stays as it was,
        // one that is not here is left out, and the rest of the file is applied.
        foreach (var failRead in new[] { false, true })
        {
            await WithHostAsync(async host =>
            {
                host.Store.Fail(Id, failRead);
                var result = await host.ImportAsync("linux", (Id, OtherUrl), (SecondId, OtherUrl));
                Check(result.Value is { CustomEndpointKeysRemoved: 0, CustomEndpointsNotApplied: 1 },
                    $"a refused endpoint was not reported: {result.Value}");
                Check(host.UrlOf(Id) == Url && host.Store.Text(Id) == Key, "a refused endpoint did not keep its address and key");
                Check(host.UrlOf(SecondId) == OtherUrl, "a refused endpoint held back another one");

                await host.ImportAsync("linux", (SecondId, OtherUrl));
                host.Store.Fail(Id, failRead);
                await host.ImportAsync("linux", (Id, OtherUrl));
                Check(host.UrlOf(Id) is null, "an endpoint was added next to a key that could not be removed");
            });
        }

        // A failed import changes neither the endpoints nor the keys.
        await WithHostAsync(async host =>
        {
            host.Files.FailWrites = true;
            Check((await host.ImportAsync("linux", (Id, OtherUrl))).IsFailure, "the settings write did not fail the import");
            Check(host.UrlOf(Id) == Url && host.Store.Text(Id) == Key, "a failed import changed an endpoint or its key");
        });

        // The endpoint write itself fails: the old address stays, and its key is put back
        // once the old address is seen on disk.
        await WithHostAsync(async host =>
        {
            host.Store.OnDelete = () => host.Files.FailWrites = true;
            host.Store.OnWrite = () => Check(host.UrlOf(Id) == Url, "the key was put back while another address was in place");
            var result = await host.ImportAsync("linux", (Id, OtherUrl), (SecondId, OtherUrl));
            Check(result.Value is { CustomEndpointKeysRemoved: 0, CustomEndpointsNotApplied: 2 } && host.UrlOf(Id) == Url,
                $"an endpoint that was not saved was reported as applied: {result.Value}");
            Check(host.Store.Text(Id) == Key, "a failed endpoint save lost the key of the address that stayed");
        });

        // The write fails and the key cannot be put back: the user is told.
        await WithHostAsync(async host =>
        {
            host.Store.OnDelete = () => { host.Files.FailWrites = true; host.Store.FailWrites = true; };
            var result = await host.ImportThroughViewModelAsync((Id, OtherUrl));
            Check(host.UrlOf(Id) == Url && host.Store.Text(Id) is null, "the failed put-back was not simulated");
            Check(result.Status.ErrorCode == "backup.custom_endpoints_not_applied"
                && result.Status.Message.Contains("Enter them again", StringComparison.Ordinal),
                $"a key that was not put back was not reported: {result.Status.Message}");
        });

        // The write reports a failure although the file was replaced: the file decides, and
        // the old key does not come back next to the new address.
        await WithHostAsync(async host =>
        {
            host.Store.OnDelete = () => host.Files.FailAfterWrite = true;
            var result = await host.ImportAsync("linux", (Id, OtherUrl));
            Check(host.UrlOf(Id) == OtherUrl && host.Store.Text(Id) is null, "a key was put back next to a different address");
            Check(result.Value is { CustomEndpointKeysRemoved: 1, CustomEndpointsNotApplied: 0 },
                $"an endpoint that is on disk was reported as left out: {result.Value}");
        });

        // The write fails and the file cannot be read back: the key stays removed.
        await WithHostAsync(async host =>
        {
            host.Store.OnDelete = () => { host.Files.FailWrites = true; host.Files.FailReads = true; };
            var result = await host.ImportAsync("linux", (Id, OtherUrl));
            Check(host.Store.Text(Id) is null && result.Value is { CustomEndpointKeysRemoved: 1, CustomEndpointsNotApplied: 1 },
                $"a key was put back without knowing the address on disk: {result.Value}");
        });

        await WithHostAsync(async host =>
        {
            var result = await host.Service.ImportAsync(Backup("linux", (Id, OtherUrl)), new BackupImportSelection(ImportSettings: false));
            Check(result.IsSuccess && host.UrlOf(Id) == Url && host.Store.Text(Id) == Key,
                "an import without settings touched the custom endpoints");
        });

        await WithHostAsync(async host =>
        {
            var removed = await host.ImportThroughViewModelAsync((Id, OtherUrl));
            Check(!removed.Status.HasError && removed.OperationSummary.Contains("API keys were removed for custom endpoints", StringComparison.Ordinal),
                "the import result did not say that a key was removed");
            host.Store.Write("HyperWhisper", KeyImportCredentialStore.Account(Id), Encoding.UTF8.GetBytes(Key));
            host.Store.Fail(Id, read: false);
            var refused = await host.ImportThroughViewModelAsync((Id, Url));
            Check(refused.Status.ErrorCode == "backup.custom_endpoints_not_applied", "a refused endpoint was reported as a plain success");
        });
    }

    private static void AddressRule()
    {
        foreach (var (first, second, same) in new[]
        {
            (Url, Url, true),
            (Url, $"  {Url} ", true),
            (Url, "HTTPS://LLM.EXAMPLE.COM:443/v1/chat/completions", true),
            ("not callable", "not callable", true),
            (Url, OtherUrl, false),
            (Url, Url.Replace("https:", "http:"), false),
            (Url, Url.Replace(".com/", ".com:8443/"), false),
            (Url, Url.Replace("/v1/", "/V1/"), false),
            (Url, Url.Replace("https://", "https://user@"), false),
            (Url, Url + "?to=1", false),
            (Url, "", false),
            ("not callable", "not callable either", false),
        })
        {
            Check(LlmPostProcessing.IsSameCustomEndpointAddress(first, second) == same
                && LlmPostProcessing.IsSameCustomEndpointAddress(second, first) == same,
                $"'{first}' and '{second}' should be {(same ? "the same address" : "different addresses")}");
        }
        Check(!LlmPostProcessing.IsSameCustomEndpointAddress(Url, null), "a missing address matched a stored one");
    }

    private static string Backup(string slice, params (Guid Id, string Url)[] endpoints) => new JsonObject
    {
        ["schemaVersion"] = 2,
        ["exportDate"] = "2026-01-01T00:00:00Z",
        ["appVersion"] = "test",
        ["platform"] = slice,
        ["settings"] = new JsonObject(),
        ["platformExtensions"] = new JsonObject
        {
            [slice] = new JsonObject
            {
                ["settings"] = new JsonObject
                {
                    ["customEndpoints"] = new JsonArray(endpoints.Select(item => (JsonNode)new JsonObject
                    {
                        ["id"] = item.Id.ToString(),
                        ["name"] = "Imported",
                        ["endpointURL"] = item.Url,
                        ["modelName"] = "m-1",
                    }).ToArray()),
                },
            },
        },
    }.ToJsonString();

    private static async Task WithHostAsync(Func<Host, Task> test)
    {
        var root = Path.Combine(Path.GetTempPath(), "HyperWhisper.Backup.Application.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var paths = new KeyImportPaths(root);
            var files = new KeyImportPrivateFileService();
            var settings = new PortableSettingsService(files, paths);
            Check(settings.Load().IsSuccess, "settings did not initialize");
            settings.Set("customEndpoints", new[] { new PortableCustomPostProcessingEndpoint(Id, "Local", Url, "m-1") });
            Check(settings.Save().IsSuccess, "the endpoint seed did not save");
            var database = new ApplicationDb(paths);
            await database.MigrateAsync();
            var store = new KeyImportCredentialStore(settings, Id);
            store.Write("HyperWhisper", KeyImportCredentialStore.Account(Id), Encoding.UTF8.GetBytes(Key));
            await test(new Host(root, files, settings, store, new ApplicationBackupService(database, settings, store)));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, recursive: true); }
            catch (IOException error) { Console.Error.WriteLine($"warning: could not remove {root}: {error.Message}"); }
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed record Host(
        string Root,
        KeyImportPrivateFileService Files,
        PortableSettingsService Settings,
        KeyImportCredentialStore Store,
        ApplicationBackupService Service)
    {
        public async Task<PlatformResult<BackupImportSummary>> ImportAsync(string slice, params (Guid Id, string Url)[] endpoints)
            => await Service.ImportAsync(Backup(slice, endpoints), BackupImportSelection.All);

        public async Task<BackupViewModel> ImportThroughViewModelAsync(params (Guid Id, string Url)[] endpoints)
        {
            var path = Path.Combine(Root, "endpoints.hwbackup.json");
            await File.WriteAllTextAsync(path, Backup("linux", endpoints));
            var viewModel = new BackupViewModel(Service) { Path = path };
            await viewModel.InspectAsync();
            await viewModel.PreviewAsync();
            viewModel.ImportConfirmed = true;
            await viewModel.ImportAsync();
            return viewModel;
        }

        // What is on disk, which is what the next start reads.
        public string? UrlOf(Guid id)
        {
            var inMemory = Find(Settings, id);
            var saved = new PortableSettingsService(Files, new KeyImportPaths(Root));
            Check(saved.Load().IsSuccess && Find(saved, id) == inMemory, "the endpoints on disk differ from the ones in use");
            return inMemory;
        }

        private static string? Find(PortableSettingsService settings, Guid id)
            => (settings.Get<PortableCustomPostProcessingEndpoint[]>("customEndpoints", []) ?? [])
                .FirstOrDefault(item => item.Id == id)?.EndpointUrl;
    }
}

internal sealed class KeyImportCredentialStore(PortableSettingsService settings, Guid watched) : ICredentialStore
{
    private readonly Dictionary<string, byte[]> _values = new(StringComparer.Ordinal);
    private string? _failDelete;
    private string? _failRead;

    public Action? OnDelete { get; set; }
    public Action? OnWrite { get; set; }
    public bool FailWrites { get; set; }
    /// <summary>The address in use each time the watched endpoint's key was deleted.</summary>
    public List<string?> UrlsAtDelete { get; } = [];

    public static string Account(Guid id) => $"CustomEndpoint_{id:D}";
    public string? Text(Guid id) => _values.TryGetValue(Account(id), out var value) ? Encoding.UTF8.GetString(value) : null;
    public void Fail(Guid id, bool read) { if (read) _failRead = Account(id); else _failDelete = Account(id); }

    public PlatformResult<byte[]?> Read(string resource, string account) => account == _failRead
        ? PlatformResult<byte[]?>.Failure("test.read_failed", "Simulated secure-store failure.")
        : PlatformResult<byte[]?>.Success(_values.TryGetValue(account, out var value) ? value.ToArray() : null);

    public PlatformResult Write(string resource, string account, ReadOnlySpan<byte> value)
    {
        if (FailWrites) return PlatformResult.Failure("test.write_failed", "Simulated secure-store failure.");
        OnWrite?.Invoke();
        _values[account] = value.ToArray();
        return PlatformResult.Success();
    }

    public PlatformResult Delete(string resource, string account)
    {
        if (account == _failDelete) return PlatformResult.Failure("test.delete_failed", "Simulated secure-store failure.");
        if (account == Account(watched))
            UrlsAtDelete.Add(settings.Get<PortableCustomPostProcessingEndpoint[]>("customEndpoints", [])!
                .FirstOrDefault(item => item.Id == watched)?.EndpointUrl);
        _values.Remove(account);
        OnDelete?.Invoke();
        return PlatformResult.Success();
    }
}

internal sealed class KeyImportPaths(string root) : IAppPaths
{
    public string DataDirectory => root;
    public string ConfigDirectory => root;
    public string CacheDirectory => root;
    public string StateDirectory => root;
    public string LogsDirectory => root;
    public string ModelsDirectory => root;
    public string RecordingsDirectory => root;
    public string RuntimeDirectory => root;
    public string TemporaryDirectory => root;
}

internal sealed class KeyImportPrivateFileService : IPrivateFileService
{
    private readonly Dictionary<string, byte[]> _files = new(StringComparer.Ordinal);
    public bool FailWrites { get; set; }
    /// <summary>The file is replaced, and the write still answers with a failure.</summary>
    public bool FailAfterWrite { get; set; }
    public bool FailReads { get; set; }
    public PlatformResult WriteAllBytesAtomically(string path, ReadOnlySpan<byte> contents)
    {
        if (FailWrites) return PlatformResult.Failure("test.write_failed", "Simulated write failure.");
        _files[path] = contents.ToArray();
        return FailAfterWrite
            ? PlatformResult.Failure("test.write_failed", "Simulated failure after the file was replaced.")
            : PlatformResult.Success();
    }
    public PlatformResult WriteAllTextAtomically(string path, string contents)
        => WriteAllBytesAtomically(path, Encoding.UTF8.GetBytes(contents));
    public PlatformResult<byte[]?> ReadAllBytes(string path)
        => PlatformResult<byte[]?>.Success(_files.TryGetValue(path, out var bytes) ? bytes.ToArray() : null);
    public PlatformResult<string?> ReadAllText(string path)
        => FailReads
            ? PlatformResult<string?>.Failure("test.read_failed", "Simulated read failure.")
            : PlatformResult<string?>.Success(_files.TryGetValue(path, out var bytes) ? Encoding.UTF8.GetString(bytes) : null);
    public PlatformResult Delete(string path) { _files.Remove(path); return PlatformResult.Success(); }
    public PlatformResult<bool> IsRestrictedToCurrentUser(string path) => PlatformResult<bool>.Success(true);
}
