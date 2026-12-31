using System.Text;
using HyperWhisper.ModelManagement;
using HyperWhisper.ModelReadiness;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.PortableApplication.ViewModels;

/// <summary>The key list says what is known about each key, and a key can be tested before it is saved.</summary>
static class KeyListTests
{
    public static async Task RunAsync(PortableModelManager manager)
    {
        var store = new KeyStore();
        store.Keys["GroqApiKey"] = "good";
        store.Keys["OpenAIApiKey"] = "bad";
        store.Keys["MetaApiKey"] = "good";
        store.Keys["SonioxApiKey"] = "far";
        var probe = new Probe();
        var readiness = new ModelReadinessService(store, probe, new CountingLocalSource());
        using var library = new ModelLibraryViewModel(manager, readiness);
        var keys = new CredentialManagementViewModel(store);
        library.KeyStateChanged += keys.ApplyKeyState;
        CredentialBadge Badge(string account) => keys.Items.Single(item => item.Account == account).Badge;
        void Is(string account, CredentialBadge badge, string when) =>
            Check(Badge(account) == badge, $"{account} says {Badge(account)} {when}, not {badge}");

        Is("GroqApiKey", CredentialBadge.Untested, "before the check");
        Is("DeepgramApiKey", CredentialBadge.NotSet, "without a key");
        await library.CheckKeysAsync();
        Is("GroqApiKey", CredentialBadge.Valid, "after the check");
        Is("OpenAIApiKey", CredentialBadge.Invalid, "after the check");
        Is("SonioxApiKey", CredentialBadge.Unreachable, "after the check");
        Is("MetaApiKey", CredentialBadge.Saved, "after the check");
        Is("DeepgramApiKey", CredentialBadge.NotSet, "after the check");
        Check(keys.Items.All(item => item.Badge is not CredentialBadge.Untested), "a saved key was not checked");

        // Another key's save rebuilds the list. What is known about the rest stays.
        keys.SelectAccount("OpenAIApiKey");
        keys.Secret = "good";
        await keys.SaveAsync();
        Is("OpenAIApiKey", CredentialBadge.Untested, "with a new key");
        Is("GroqApiKey", CredentialBadge.Valid, "after another key was saved");
        await keys.DeleteAsync();
        Is("OpenAIApiKey", CredentialBadge.NotSet, "after the delete");

        // A typed key is asked about as typed, and neither the list, the rows nor the store changes.
        probe.Asked.Clear();
        Check(await library.TestKeyAsync("GroqApiKey", " bad ", default) == ReadinessState.Unauthorized, "a wrong typed key passed");
        Check(await library.TestKeyAsync("DeepgramApiKey", "good", default) == ReadinessState.Healthy, "a right typed key failed");
        Check(probe.Asked.SequenceEqual(["bad*", "good*"]), "asked about " + string.Join(", ", probe.Asked));
        Is("GroqApiKey", CredentialBadge.Valid, "after a typed key was tested");
        Is("DeepgramApiKey", CredentialBadge.NotSet, "after a typed key was tested");
        Check(store.Keys["GroqApiKey"] == "good" && !store.Keys.ContainsKey("DeepgramApiKey"), "a test saved the key");
        Check(library.Items.First(row => row.CredentialAccount == "GroqApiKey").Readiness == ReadinessState.Healthy,
            "a test of a typed key changed the library");

        // Nothing typed: the saved key, and its answer counts.
        store.Keys["GroqApiKey"] = "bad";
        Check(await library.TestKeyAsync("GroqApiKey", "", default) == ReadinessState.Unauthorized, "the saved key was not tested");
        Is("GroqApiKey", CredentialBadge.Invalid, "after the saved key was tested");
        // Meta can only judge a key by transcribing with it, so nothing is sent.
        probe.Asked.Clear();
        Check(await library.TestKeyAsync("MetaApiKey", "x", default) == ReadinessState.Unknown && probe.Asked.Count == 0,
            "a Meta key was sent somewhere");
        Check(keys.Items.Count(item => !item.CanTest) == 1, "more than Meta cannot be tested");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class KeyStore : ICredentialStore, IProviderCredentialSource
    {
        public Dictionary<string, string> Keys { get; } = [];
        public PlatformResult<byte[]?> Read(string resource, string account) =>
            PlatformResult<byte[]?>.Success(Keys.TryGetValue(account, out var key) ? Encoding.UTF8.GetBytes(key) : null);
        public PlatformResult Write(string resource, string account, ReadOnlySpan<byte> value)
        { Keys[account] = Encoding.UTF8.GetString(value); return PlatformResult.Success(); }
        public PlatformResult Delete(string resource, string account) { Keys.Remove(account); return PlatformResult.Success(); }
        public ValueTask<ProviderCredential?> GetCredentialAsync(string account, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Keys.TryGetValue(account, out var key) ? new ProviderCredential(key) : null);
    }

    private sealed class Probe : IProviderHealthProbe
    {
        public List<string> Asked { get; } = [];
        public ValueTask<ProviderHealthResponse> CheckAsync(ProviderHealthRequest request, CancellationToken cancellationToken = default)
        {
            lock (Asked) Asked.Add(request.Credential.Value + (request.KeyIsSaved ? "" : "*"));
            return ValueTask.FromResult(new ProviderHealthResponse(request.Credential.Value switch
            {
                "bad" => ProviderHealthOutcome.Unauthorized,
                "far" => ProviderHealthOutcome.Unreachable,
                _ => ProviderHealthOutcome.Healthy,
            }));
        }
    }
}
