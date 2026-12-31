using System.Text;
using HyperWhisper.CloudPostProcessing;
using HyperWhisper.ModelReadiness;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.PortableApplication.ModelLibrary;
using HyperWhisper.PortableApplication.Persistence;
using HyperWhisper.PortableApplication.ViewModels;
using HyperWhisper.SharedCore;
using HyperWhisper.TranscriptionRouting;

// The mode editor's "<provider> needs a working key." (macOS yourProviderNeedsKeyNotice), for both
// "Your provider" pickers: which provider it names, when it stays away, and what it costs.
static class ModeKeyNoticeTests
{
    private const string Transcription = nameof(ModesViewModel.TranscriptionProviderNeedingKey);
    private const string PostProcessing = nameof(ModesViewModel.PostProcessingProviderNeedingKey);

    public static async Task RunAsync(ModeRepository repository)
    {
        await EveryProviderFollowsItsOwnKeyAsync(repository);
        await SourcesWithoutAKeyShowNothingAsync(repository);
        await FailedReadsShowNothingAsync(repository);
        await RejectedKeyIsNamedUntilReplacedAsync(repository);
        await SlowReadsNeitherBlockNorFlashAsync(repository);
        await OnlyAnOpenEditorReadsTheStoreAsync(repository);
        Console.WriteLine("Mode editor key notice tests passed.");
    }

    // ---- every provider in both pickers -------------------------------------------------

    private static async Task EveryProviderFollowsItsOwnKeyAsync(ModeRepository repository)
    {
        var store = new Store();
        var modes = Create(repository, store);
        string Account(string id) => CredentialStoreCloudCredentialSource.AccountFor(
            Enum.Parse<CloudTranscriptionProvider>(id, ignoreCase: true))!;
        string PpAccount(string id) => CredentialStorePostProcessingCredentialSource.AccountFor(
            Enum.Parse<CloudPostProcessingProvider>(id, ignoreCase: true))!;

        modes.BeginEditorSession();
        modes.IsYourProviderSource = true;
        await CheckPickerAsync(modes, store, modes.CloudProviders.Where(id => id != "hyperwhisper"),
            id => modes.CloudProvider = id, () => modes.TranscriptionProviderNeedingKey, Account, "transcription");
        Check(modes.PostProcessingProviderNeedingKey is null, "a transcription provider raised the post-processing notice");

        modes.IsOnDeviceSource = true;
        modes.PostProcessingMode = "cloud";
        await CheckPickerAsync(modes, store,
            modes.PostProcessingProviders.Where(id => id is not ("hyperwhispercloud" or "custom")),
            id => modes.PostProcessingProvider = id, () => modes.PostProcessingProviderNeedingKey, PpAccount, "post-processing");
        Check(modes.TranscriptionProviderNeedingKey is null, "an on-device source kept the transcription notice");
        modes.StopKeyNotices();
    }

    /// <param name="account">The account the RUNTIME reads for the provider, so the notice cannot follow another key.</param>
    private static async Task CheckPickerAsync(ModesViewModel modes, Store store, IEnumerable<string> providers,
        Action<string> choose, Func<string?> shown, Func<string, string> account, string picker)
    {
        var ids = providers.ToArray();
        Check(ids.Length >= 7, $"the {picker} picker lists only {ids.Length} BYOK providers");
        foreach (var id in ids)
        {
            // No key anywhere: named.
            store.Values.Clear();
            await ChooseAsync(id);
            Check(shown() == id, $"{picker} {id}: no notice with no key stored (got {shown() ?? "none"})");

            // Every OTHER account holds a key (Gemini and Gemini Transcribe are two): still named.
            foreach (var other in Accounts.Where(other => other != account(id))) store.Set(other, "other-key");
            await ChooseAsync(id);
            Check(shown() == id, $"{picker} {id}: another provider's key silenced the notice");

            // Only its own account holds a key: silent.
            store.Values.Clear();
            store.Set(account(id), "own-key");
            await ChooseAsync(id);
            Check(shown() is null, $"{picker} {id}: the notice is shown over its own stored key");

            // A blank value is not a key.
            store.Set(account(id), "  ");
            await ChooseAsync(id);
            Check(shown() == id, $"{picker} {id}: a blank stored value counted as a key");
        }

        async Task ChooseAsync(string id)
        {
            // Through another provider, so choosing the same id again is a change that re-reads.
            // Each read is awaited: this test has no UI thread, so a superseded read could still land late.
            choose(ids.First(other => other != id));
            await modes.KeyNoticeChecks;
            choose(id);
            await modes.KeyNoticeChecks;
        }
    }

    private static readonly string[] Accounts =
    [
        "OpenAIApiKey", "AnthropicApiKey", "CerebrasApiKey", "GroqApiKey", "DeepgramApiKey", "AssemblyAIApiKey",
        "ElevenLabsApiKey", "MistralApiKey", "SonioxApiKey", "GeminiApiKey", "GeminiTranscribeApiKey", "GrokApiKey",
        "MetaApiKey", "LicenseKey",
    ];

    // ---- no key needed, and switching ----------------------------------------------------

    private static async Task SourcesWithoutAKeyShowNothingAsync(ModeRepository repository)
    {
        var modes = Create(repository, new Store());
        modes.NewCommand.Execute(null);
        modes.BeginEditorSession();
        await ExpectAsync(modes, null, null, "a new mode on HyperWhisper Cloud");

        modes.IsYourProviderSource = true;
        await ExpectAsync(modes, "openai", null, "Your provider");
        modes.CloudProvider = "geminitranscribe";
        await ExpectAsync(modes, "geminitranscribe", null, "a provider change");
        modes.IsHwCloudSource = true;
        await ExpectAsync(modes, null, null, "back to HyperWhisper Cloud");
        modes.IsYourProviderSource = true;
        await modes.KeyNoticeChecks;
        modes.IsOnDeviceSource = true;
        await ExpectAsync(modes, null, null, "On-device");

        modes.IsPpYourProviderSource = true;
        await ExpectAsync(modes, null, "openai", "post-processing Your provider");
        modes.PostProcessingEnabled = false;
        await ExpectAsync(modes, null, null, "post-processing off");
        modes.PostProcessingMode = "cloud";
        await ExpectAsync(modes, null, "openai", "post-processing on again");
        modes.LocalPostProcessingEnabled = true;
        await ExpectAsync(modes, null, null, "post-processing on-device");
        modes.IsPpYourProviderSource = true;
        await modes.KeyNoticeChecks;
        modes.PostProcessingProvider = "custom";
        await ExpectAsync(modes, null, null, "a custom endpoint");
        modes.PostProcessingProvider = "anthropic";
        await ExpectAsync(modes, null, "anthropic", "a vendor after a custom endpoint");
        modes.IsPpHwCloudSource = true;
        await ExpectAsync(modes, null, null, "post-processing on HyperWhisper Cloud");
        // What a mode synced from macOS stores. The picker does not list it, and it needs no key.
        modes.PostProcessingProvider = "hyperwhisper";
        await ExpectAsync(modes, null, null, "an id the picker does not list");
        modes.StopKeyNotices();
    }

    private static async Task ExpectAsync(ModesViewModel modes, string? transcription, string? postProcessing, string when)
    {
        await modes.KeyNoticeChecks;
        Check(modes.TranscriptionProviderNeedingKey == transcription,
            $"{when}: the transcription notice names {modes.TranscriptionProviderNeedingKey ?? "nobody"}, expected {transcription ?? "nobody"}");
        Check(modes.PostProcessingProviderNeedingKey == postProcessing,
            $"{when}: the post-processing notice names {modes.PostProcessingProviderNeedingKey ?? "nobody"}, expected {postProcessing ?? "nobody"}");
    }

    // ---- store failure --------------------------------------------------------------------

    private static async Task FailedReadsShowNothingAsync(ModeRepository repository)
    {
        foreach (var throws in new[] { false, true })
        {
            var store = new Store { Fails = true, Throws = throws };
            var modes = Create(repository, store);
            modes.BeginEditorSession();
            modes.IsYourProviderSource = true;
            modes.IsPpYourProviderSource = true;
            await ExpectAsync(modes, null, null, $"a store that {(throws ? "throws" : "fails")}");
            Check(store.Reads.Count > 0, "the failing store was never read");

            // The keyring is back: the next choice reads it again.
            store.Fails = false;
            modes.CloudProvider = "groq";
            await ExpectAsync(modes, "groq", null, "a store that recovered");
            modes.StopKeyNotices();
        }
    }

    // ---- a key its provider refused --------------------------------------------------------

    private static async Task RejectedKeyIsNamedUntilReplacedAsync(ModeRepository repository)
    {
        var store = new Store();
        store.Set("OpenAIApiKey", "revoked");
        var probe = new Probe(new(ProviderHealthOutcome.Unauthorized));
        var readiness = Readiness(store, probe);
        var modes = new ModesViewModel(repository, readiness: readiness);
        modes.BeginEditorSession();
        modes.IsYourProviderSource = true;
        modes.IsPpYourProviderSource = true;
        await modes.KeyNoticeChecks;
        modes.CloudProvider = "openai";
        await ExpectAsync(modes, null, null, "a stored key nobody checked");
        Check(probe.Calls == 0, "the editor asked a provider");

        // The Model Library's own refresh is what learns this. One key serves both pickers.
        await readiness.CheckAsync(UnifiedModelCatalog.LoadBundled().First(row => row.CredentialAccount == "OpenAIApiKey"));
        modes.StopKeyNotices();
        modes.BeginEditorSession();
        await ExpectAsync(modes, "openai", "openai", "a key the provider rejected");

        store.Set("OpenAIApiKey", "replacement");
        modes.StopKeyNotices();
        modes.BeginEditorSession();
        await ExpectAsync(modes, null, null, "a replaced key");
        Check(probe.Calls == 1, "opening the editor asked a provider");
        modes.StopKeyNotices();
    }

    // ---- slow stores ------------------------------------------------------------------------

    private static async Task SlowReadsNeitherBlockNorFlashAsync(ModeRepository repository)
    {
        var store = new Store();
        store.Set("GroqApiKey", "key");
        var modes = Create(repository, store);
        var raised = new List<string?>();
        modes.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is Transcription or PostProcessing) raised.Add(modes.TranscriptionProviderNeedingKey);
        };
        modes.BeginEditorSession();
        using (var gate = new ManualResetEventSlim())
        {
            store.Gate = gate;
            // Returns although the store does not: a read on this thread would hang the test here.
            modes.IsYourProviderSource = true;
            var first = modes.KeyNoticeChecks;
            modes.CloudProvider = "groq";
            Check(raised.Count == 0, "a notice was raised before the store answered");
            var second = modes.KeyNoticeChecks;
            gate.Set();
            await Task.WhenAll(first, second);
            store.Gate = null;
        }
        // openai has no key, but its answer landed after the user had moved on to groq.
        Check(raised.Count == 0 && modes.TranscriptionProviderNeedingKey is null,
            "a superseded read showed its notice over a provider that has a key");

        // The editor closes while a read is running.
        using (var gate = new ManualResetEventSlim())
        {
            store.Gate = gate;
            modes.CloudProvider = "openai";
            var late = modes.KeyNoticeChecks;
            modes.StopKeyNotices();
            gate.Set();
            await late;
            store.Gate = null;
        }
        Check(raised.Count == 0, "a read that ended after the editor closed raised a notice");
    }

    // ---- reads only while the editor is open -------------------------------------------------

    private static async Task OnlyAnOpenEditorReadsTheStoreAsync(ModeRepository repository)
    {
        var store = new Store();
        var modes = Create(repository, store);
        modes.IsYourProviderSource = true;
        modes.CloudProvider = "groq";
        await modes.KeyNoticeChecks;
        Check(store.Reads.Count == 0, "a mode change with no editor open read the credential store");

        modes.BeginEditorSession();
        await modes.KeyNoticeChecks;
        Check(store.Reads.SequenceEqual(["GroqApiKey"]), $"opening the editor read {string.Join(",", store.Reads)}");
        modes.Language = "de";
        modes.Name = "Renamed";
        await modes.KeyNoticeChecks;
        Check(store.Reads.Count == 1, "an unrelated edit read the credential store again");

        modes.StopKeyNotices();
        Check(modes.TranscriptionProviderNeedingKey is null, "the notice survived the editor");
        modes.CloudProvider = "openai";
        await modes.KeyNoticeChecks;
        Check(store.Reads.Count == 1, "a closed editor still reads the credential store");
    }

    // ---- fixtures ----------------------------------------------------------------------------

    private static ModesViewModel Create(ModeRepository repository, Store store)
        => new(repository, readiness: Readiness(store, new Probe(new(ProviderHealthOutcome.Healthy))));

    private static ModelReadinessService Readiness(Store store, Probe probe)
        => new(new SecureStoreProviderCredentialSource(store), probe, new NoLocalModels());

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Key notice: " + message);
    }

    private sealed class Store : ICredentialStore
    {
        public Dictionary<string, byte[]> Values { get; } = [];
        public System.Collections.Concurrent.ConcurrentQueue<string> Reads { get; } = new();
        public ManualResetEventSlim? Gate { get; set; }
        public bool Fails { get; set; }
        public bool Throws { get; set; }
        public void Set(string account, string value) => Values[account] = Encoding.UTF8.GetBytes(value);
        public PlatformResult<byte[]?> Read(string resource, string account)
        {
            Reads.Enqueue(account);
            Gate?.Wait();
            if (Fails && Throws) throw new InvalidOperationException("simulated keyring exception");
            if (Fails) return PlatformResult<byte[]?>.Failure("credential.read_failed", "simulated");
            return PlatformResult<byte[]?>.Success(
                resource == "HyperWhisper" && Values.TryGetValue(account, out var value) ? value.ToArray() : null);
        }
        public PlatformResult Write(string resource, string account, ReadOnlySpan<byte> value) => PlatformResult.Success();
        public PlatformResult Delete(string resource, string account) => PlatformResult.Success();
    }

    private sealed class Probe(ProviderHealthResponse response) : IProviderHealthProbe
    {
        public int Calls { get; private set; }
        public ValueTask<ProviderHealthResponse> CheckAsync(ProviderHealthRequest request, CancellationToken cancellationToken = default)
        { Calls++; return ValueTask.FromResult(response); }
    }

    private sealed class NoLocalModels : ILocalModelReadinessSource
    {
        public ValueTask<bool> IsInstalledAsync(ModelCapability model, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(false);
    }
}
