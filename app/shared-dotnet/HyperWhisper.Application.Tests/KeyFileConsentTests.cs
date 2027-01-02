using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using HyperWhisper.CloudAccount;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.PortableApplication;
using HyperWhisper.PortableApplication.Persistence;
using HyperWhisper.PortableApplication.ViewModels;

/// <summary>
/// Every path that saves a key, over a store that keeps keys in a file: a "no" stores nothing and keeps
/// what the user typed, a "yes" stores the key and is asked once.
/// </summary>
static class KeyFileConsentTests
{
    private const string Url = "http://localhost:11434/v1/chat/completions";
    private const string Typed = "typed-test-key";

    public static async Task RunAsync(Func<string, ApplicationDb> databaseFor, string root)
    {
        var database = databaseFor(root);
        await database.InitializeAsync();
        await ProviderKeyAsync();
        await CustomEndpointAsync(Path.Combine(root, "endpoints"));
        await ModeEditorEndpointAsync(database, Path.Combine(root, "mode"));
        await AccountKeyAsync();
        await BackupAsync(database, Path.Combine(root, "backup"));
        Console.WriteLine("Key file consent tests passed.");
    }

    private static async Task ProviderKeyAsync()
    {
        var store = new Store();
        var credentials = new CredentialManagementViewModel(store);
        Check(credentials.KeepsKeysInFile, "the page does not know that keys are kept in a file");
        credentials.SelectAccount("GroqApiKey");
        credentials.Secret = Typed;
        await credentials.SaveAsync();
        Check(store.Values.Count == 0 && credentials.Secret == Typed
            && credentials.Status.ErrorCode == KeyFileConsent.RequiredCode, "a refused provider key was stored, lost or not reported");

        store.Answer = true;
        await credentials.SaveAsync();
        Check(store.Text("GroqApiKey") == Typed && credentials.Secret.Length == 0 && !credentials.Status.HasError,
            "an accepted provider key was not stored");
        Check(credentials.Status.Message.Contains("file", StringComparison.Ordinal),
            $"the page does not say where the key went: {credentials.Status.Message}");
        credentials.Secret = "second-test-key";
        await credentials.SaveAsync();
        Check(store.Asked == 2, $"the user was asked {store.Asked} times, expected 2");

        // A keyring (any store without the seam) asks nothing and keeps its message.
        var keyring = new CredentialManagementViewModel(new Keyring());
        keyring.SelectAccount("GroqApiKey");
        keyring.Secret = Typed;
        await keyring.SaveAsync();
        Check(!keyring.KeepsKeysInFile && keyring.Status.Message == "Credential saved securely", "the keyring message changed");
    }

    private static async Task CustomEndpointAsync(string root)
    {
        var store = new Store();
        var settings = Settings(root);
        var endpoints = new CustomEndpointStore(settings, store);
        var refused = await endpoints.SaveAsync(target => target.Add("Mine", Url, "m", Typed));
        Check(refused.Error?.Code == KeyFileConsent.RequiredCode && store.Values.Count == 0 && endpoints.List().Count == 0,
            $"a refused endpoint key left something behind or lost its reason: {refused.Error?.Code}");
        var keyless = (await endpoints.SaveAsync(target => target.Add("Keyless", Url, "m", null))).Value!;
        Check(store.Asked == 1, "an endpoint without a key asked");

        // A key from before the choice existed: a rename does not ask, a new key does, and a "no" keeps the old one.
        store.Values[$"CustomEndpoint_{keyless.Id:D}"] = Encoding.UTF8.GetBytes("old");
        Check((await endpoints.SaveAsync(target => target.Update(keyless.Id, "Renamed", Url, "m", "old"))).IsSuccess && store.Asked == 1,
            "a rename asked about the key");
        refused = await endpoints.SaveAsync(target => target.Update(keyless.Id, "Other", Url, "m", "new"));
        Check(refused.Error?.Code == KeyFileConsent.RequiredCode && store.Text($"CustomEndpoint_{keyless.Id:D}") == "old"
            && endpoints.List().Single().Name == "Renamed", "a refused edit changed the endpoint or its key");
        refused = await endpoints.SaveAsync(target => target.Duplicate(keyless.Id));
        Check(refused.Error?.Code == KeyFileConsent.RequiredCode && endpoints.List().Count == 1, "a refused copy was kept");

        store.Answer = true;
        var added = await endpoints.SaveAsync(target => target.Add("Mine", Url, "m", Typed));
        Check(added.IsSuccess && store.Text($"CustomEndpoint_{added.Value!.Id:D}") == Typed && endpoints.List().Count == 2,
            "an accepted endpoint key was not stored");
        Check(!File.ReadAllText(Path.Combine(root, "settings.json")).Contains("consent", StringComparison.OrdinalIgnoreCase),
            "the choice went into the settings");
    }

    private static async Task ModeEditorEndpointAsync(ApplicationDb database, string root)
    {
        var store = new Store();
        var settings = Settings(root);
        var repository = new ModeRepository(database);
        var modes = new ModesViewModel(repository, settings, store)
        {
            Name = "Key file mode", ProviderType = "local", LocalEngine = "whisper", TranscriptionModel = "base",
            PostProcessingMode = "cloud", PostProcessingProvider = "custom", CustomEndpointName = "Mine",
            CustomEndpointUrl = Url, CustomEndpointModel = "m", CustomEndpointApiKey = Typed,
        };
        await modes.SaveAsync();
        Check(modes.Status.ErrorCode == KeyFileConsent.RequiredCode && modes.CustomEndpointApiKey == Typed
            && modes.Name == "Key file mode" && store.Values.Count == 0
            && !(await repository.ListAsync()).Any(mode => mode.Name == "Key file mode"),
            $"a refused mode key was stored, lost or not reported: {modes.Status.ErrorCode}");
        store.Answer = true;
        await modes.SaveAsync();
        Check(!modes.Status.HasError && store.Values.Count == 1
            && (await repository.ListAsync()).Any(mode => mode.Name == "Key file mode"), "an accepted mode key was not stored");
    }

    private static async Task AccountKeyAsync()
    {
        var store = new Store();
        var http = new Active();
        using var service = new PortableCloudAccountService(store,
            new PortableLicenseStateStore(store, new MicrophonePickerTests.DiskPrivateFiles(),
                Path.Combine(Path.GetTempPath(), $"hw-key-file-{Guid.NewGuid():N}.json")),
            new HttpClient(http));
        var account = new CloudAccountViewModel(service, new Identity(), "host", _ => PlatformResult.Success()) { AccountKey = Typed };
        await account.ActivateAsync();
        Check(store.Values.Count == 0 && account.AccountKey == Typed && !account.HasAccount
            && account.Status.ErrorCode == KeyFileConsent.RequiredCode && account.ActivationError == KeyFileConsent.RequiredMessage,
            $"a refused account key was stored, lost or misreported: {account.ActivationError}");
        store.Answer = true;
        await account.ActivateAsync();
        Check(store.Text("LicenseKey") == Typed && account.HasAccount && account.AccountKey.Length == 0,
            "an accepted account key was not stored");
        Check(store.Asked == 2, "the account key asked more than once per attempt");
    }

    private static async Task BackupAsync(ApplicationDb database, string root)
    {
        var store = new Store();
        store.Values["GroqApiKey"] = Encoding.UTF8.GetBytes("old");
        var settings = Settings(root);
        var service = new ApplicationBackupService(database, settings, store);
        var json = JsonNode.Parse(await service.ExportAsync(new BackupExportSelection(true, true, true, true)))!;
        json["apiKeys"]!["groq"] = Typed;
        var path = Path.Combine(root, "keys.hwbackup");
        File.WriteAllText(path, json.ToJsonString());

        var backup = new BackupViewModel(service) { Path = path };
        await backup.InspectAsync();
        backup.ImportCredentials = true;
        await backup.PreviewAsync();
        backup.ImportConfirmed = true;
        await backup.ImportAsync();
        Check(backup.Status.ErrorCode == "backup.key_file_choice_required" && store.Text("GroqApiKey") == "old"
            && backup.CanConfirmImport, $"a refused backup key was stored or misreported: {backup.Status.ErrorCode}");
        store.Answer = true;
        await backup.ImportAsync();
        Check(!backup.Status.HasError && store.Text("GroqApiKey") == Typed, $"an accepted backup key was not stored: {backup.Status.ErrorCode}");

        // Without the keys nothing is asked.
        store.Allowed = store.Answer = false;
        var asked = store.Asked;
        backup.ImportCredentials = false;
        await backup.PreviewAsync();
        backup.ImportConfirmed = true;
        await backup.ImportAsync();
        Check(!backup.Status.HasError && store.Asked == asked, "an import without keys asked about the key file");
    }

    private static PortableSettingsService Settings(string root)
    {
        Directory.CreateDirectory(root);
        return new PortableSettingsService(new MicrophonePickerTests.DiskPrivateFiles(), new MicrophonePickerTests.Paths(root));
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    /// <summary>Keeps keys in a file, as LinuxCredentialStore does without a keyring.</summary>
    private sealed class Store : ICredentialStore, IKeyFileConsent
    {
        public Store() => AskUser = () => { Asked++; return Task.FromResult(Answer); };
        public Dictionary<string, byte[]> Values { get; } = [];
        public bool Answer { get; set; }
        public bool Allowed { get; set; }
        public int Asked { get; private set; }
        public string? Text(string account) => Values.TryGetValue(account, out var value) ? Encoding.UTF8.GetString(value) : null;
        public bool KeepsKeysInFile => true;
        public bool IsConsentRequired => !Allowed;
        public Func<Task<bool>>? AskUser { get; set; }
        public PlatformResult AllowKeyFile() { Allowed = true; return PlatformResult.Success(); }
        public PlatformResult<byte[]?> Read(string resource, string account) =>
            PlatformResult<byte[]?>.Success(Values.TryGetValue(account, out var value) ? value.ToArray() : null);
        public PlatformResult Write(string resource, string account, ReadOnlySpan<byte> value)
        {
            if (IsConsentRequired) return KeyFileConsent.Required();
            Values[account] = value.ToArray();
            return PlatformResult.Success();
        }
        public PlatformResult Delete(string resource, string account) { Values.Remove(account); return PlatformResult.Success(); }
    }

    private sealed class Keyring : ICredentialStore
    {
        public PlatformResult<byte[]?> Read(string resource, string account) => PlatformResult<byte[]?>.Success(null);
        public PlatformResult Write(string resource, string account, ReadOnlySpan<byte> value) => PlatformResult.Success();
        public PlatformResult Delete(string resource, string account) => PlatformResult.Success();
    }

    private sealed class Identity : IDeviceIdentityProvider
    {
        public PlatformResult<DeviceIdentity> GetDeviceIdentity() =>
            PlatformResult<DeviceIdentity>.Success(new DeviceIdentity("device", DeviceIdentitySource.StoredFallback));
    }

    private sealed class Active : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"status\":\"active\"}") });
    }
}
