using HyperWhisper.ModelManagement;
using HyperWhisper.ModelReadiness;
using HyperWhisper.PortableApplication.ViewModels;

/// <summary>The library looks at every saved key once when it opens.</summary>
static class LibraryKeyCheckTests
{
    public static async Task RunAsync(PortableModelManager manager)
    {
        var credentials = new KeyRing { ["GroqApiKey"] = "groq", ["OpenAIApiKey"] = "bad", ["LicenseKey"] = "account" };
        var probe = new ProviderProbe { Answer = request => request.Credential.Value switch
        {
            "bad" => ProviderHealthOutcome.Unauthorized,
            "far" => ProviderHealthOutcome.Unreachable,
            _ => ProviderHealthOutcome.Healthy,
        } };
        var clock = new ManualClock();
        var readiness = new ModelReadinessService(credentials, probe, new CountingLocalSource());
        using var library = new ModelLibraryViewModel(manager, readiness) { Clock = clock };
        var states = new List<(string Account, ReadinessState State)>();
        library.KeyStateChanged += (account, state) => { lock (states) states.Add((account, state)); };
        ManagedModelViewModel[] Rows(string account) => library.Items
            .Where(row => !row.IsLocal && row.CredentialAccount == account).ToArray();
        void All(string account, ReadinessState state, string glyph, string word)
        {
            var rows = Rows(account);
            Check(rows.Length > 0, $"no row runs on {account}");
            foreach (var row in rows)
                Check(row.Readiness == state && row.StatusGlyphKey == glyph && row.PrimaryActionText == word,
                    $"{row.Id} shows {row.Readiness}, {row.StatusGlyphKey}, {row.PrimaryActionText}");
        }

        await library.CheckKeysAsync();
        Check(probe.Asked.Order().SequenceEqual(["groq", "openai"]),
            "not one request per saved key: " + string.Join(", ", probe.Asked));
        // Speech and clean-up rows of a provider share its key, so they share the answer.
        Check(Rows("OpenAIApiKey").Select(row => row.IsVoiceModel).Distinct().Count() == 2, "OpenAI rows are of one kind");
        All("GroqApiKey", ReadinessState.Healthy, "HwIconCheck", "Connected");
        All("OpenAIApiKey", ReadinessState.Unauthorized, "HwIconWarning", "Key invalid");
        All("DeepgramApiKey", ReadinessState.MissingCredential, "HwIconLock", "Connect");
        // The account's rows name other providers (Anthropic, Azure). None of them is asked.
        All("LicenseKey", ReadinessState.Healthy, "HwIconCheck", "Connected");
        lock (states) Check(states.Contains(("OpenAIApiKey", ReadinessState.Unauthorized)), "the key's state was not passed on");

        await library.CheckKeysAsync();
        Check(probe.Asked.Count == 2, "a second visit within the minute asked again");
        clock.Now += ModelLibraryViewModel.KeyCheckLifetime;
        await library.CheckKeysAsync();
        Check(probe.Asked.Count == 4, "an old answer was kept");

        // A key saved now is asked about at once, whatever the clock says.
        credentials["OpenAIApiKey"] = "far";
        readiness.NotifyCredentialChanged("OpenAIApiKey");
        await library.CheckKeysAsync();
        Check(probe.Asked.Count == 5, "the replaced key was not the only one asked about");
        All("OpenAIApiKey", ReadinessState.Unreachable, "HwIconWarning", "Provider unreachable");
        credentials["DeepgramApiKey"] = "new";
        await library.CheckKeysAsync();
        All("DeepgramApiKey", ReadinessState.Healthy, "HwIconCheck", "Connected");

        // The answer about a key that was replaced meanwhile is dropped.
        var gate = new TaskCompletionSource();
        probe.Wait = gate.Task;
        credentials["GroqApiKey"] = "bad";
        readiness.NotifyCredentialChanged("GroqApiKey");
        var slow = library.CheckKeysAsync();
        while (Rows("GroqApiKey")[0].Readiness != ReadinessState.Checking) await Task.Delay(5);
        Check(Rows("GroqApiKey")[0] is { StatusGlyphKey: "HwIconCheck", PrimaryActionText: "Connected" }, "a key being checked shows a padlock");
        probe.Wait = Task.CompletedTask;
        credentials["GroqApiKey"] = "groq";
        readiness.NotifyCredentialChanged("GroqApiKey");
        await library.CheckKeysAsync();
        gate.SetResult();
        await slow;
        All("GroqApiKey", ReadinessState.Healthy, "HwIconCheck", "Connected");

        await SavedOnAWindowAsync(manager);
    }

    /// <summary>
    /// Avalonia gives a click another context object than the one the library was made on, so what the
    /// library posts comes after the save. It must not stop the check of the key that was just saved.
    /// </summary>
    private static async Task SavedOnAWindowAsync(PortableModelManager manager)
    {
        var gate = new TaskCompletionSource();
        var credentials = new KeyRing { ["GroqApiKey"] = "groq" };
        var probe = new ProviderProbe { Answer = _ => ProviderHealthOutcome.Healthy, Wait = gate.Task };
        var readiness = new ModelReadinessService(credentials, probe, new CountingLocalSource());
        var window = new PostedContext();
        var before = SynchronizationContext.Current;
        ModelLibraryViewModel library;
        SynchronizationContext.SetSynchronizationContext(window);
        try { library = new ModelLibraryViewModel(manager, readiness); }
        finally { SynchronizationContext.SetSynchronizationContext(before); }
        using var _ = library;
        readiness.NotifyCredentialChanged("GroqApiKey");
        var check = library.CheckKeysAsync();
        window.Run();
        gate.SetResult();
        await check;
        window.Run();
        Check(library.Items.First(row => row.CredentialAccount == "GroqApiKey").Readiness == ReadinessState.Healthy,
            "the key that was just saved was not checked");
        await library.CheckKeysAsync();
        Check(probe.Asked.Count == 1, "the answer about the saved key was not kept");
    }

    private sealed class PostedContext : SynchronizationContext
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<Action> _posted = new();
        public override void Post(SendOrPostCallback callback, object? state) => _posted.Enqueue(() => callback(state));
        public void Run() { while (_posted.TryDequeue(out var action)) action(); }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class KeyRing : Dictionary<string, string>, IProviderCredentialSource
    {
        public ValueTask<ProviderCredential?> GetCredentialAsync(string account, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(TryGetValue(account, out var value) ? new ProviderCredential(value) : null);
    }

    private sealed class ProviderProbe : IProviderHealthProbe
    {
        public required Func<ProviderHealthRequest, ProviderHealthOutcome> Answer { get; init; }
        public Task Wait { get; set; } = Task.CompletedTask;
        public List<string> Asked { get; } = [];
        public async ValueTask<ProviderHealthResponse> CheckAsync(ProviderHealthRequest request, CancellationToken cancellationToken = default)
        {
            lock (Asked) Asked.Add(request.ProviderId);
            var wait = Wait;
            await wait.WaitAsync(cancellationToken);
            return new(Answer(request));
        }
    }
}
