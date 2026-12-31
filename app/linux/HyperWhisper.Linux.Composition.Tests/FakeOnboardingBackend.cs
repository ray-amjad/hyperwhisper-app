using HyperWhisper.Linux;
using HyperWhisper.ModelReadiness;

/// <summary>Setup's backend with no window, keyring, download or network behind it.</summary>
sealed class FakeOnboardingBackend : ILinuxOnboardingBackend
{
    public static readonly LinuxOnboardingModel Small = new("base", "Base", "onboarding.model.whisperBase.subtitle", 147_000_000, false, true);
    public static readonly LinuxOnboardingModel Large = new("parakeet-v3", "Parakeet v3", "onboarding.model.parakeetV3.subtitle", 670_000_000, true, false);
    public static readonly LinuxOnboardingProvider OpenAi = new("openai", "OpenAI");
    public static readonly LinuxOnboardingProvider Groq = new("groq", "Groq");

    public List<string> Calls { get; } = [];
    public IReadOnlyList<LinuxOnboardingModel> Models { get; init; } = [Small, Large];
    public IReadOnlyList<LinuxOnboardingProvider> Providers { get; } = [OpenAi, Groq];
    public event EventHandler? CloudChanged;
    public bool IsCloudActive { get; private set; }
    public string? CloudCredits { get; private set; }
    public string? ActivationError { get; set; }
    public HashSet<string> Installed { get; } = [];
    public Func<Action<double>, Task<string?>> Download { get; set; } = _ => Task.FromResult<string?>(null);
    public Func<Task<ProviderHealthOutcome>> KeyTest { get; set; } = () => Task.FromResult(ProviderHealthOutcome.Healthy);
    public Dictionary<string, string> Keys { get; } = [];
    public string? SaveError { get; set; }
    public LinuxOnboardingApplyResult ApplyResult { get; set; } = LinuxOnboardingApplyResult.Applied;

    public void SetCloud(bool active, string? credits)
    {
        (IsCloudActive, CloudCredits) = (active, credits);
        CloudChanged?.Invoke(this, EventArgs.Empty);
    }

    public Task<string?> ActivateCloudAsync(string accountKey)
    {
        Calls.Add($"activate {accountKey}");
        if (ActivationError is null) SetCloud(true, "120.0");
        return Task.FromResult(ActivationError);
    }
    public void OpenGetCredits() => Calls.Add("credits page");
    public Task<bool> IsModelInstalledAsync(LinuxOnboardingModel model) => Task.FromResult(Installed.Contains(model.Id));
    public Task<string?> DownloadModelAsync(LinuxOnboardingModel model, Action<double> progress)
    {
        Calls.Add($"download {model.Id}");
        return Download(progress);
    }
    public void CancelDownload() => Calls.Add("cancel download");
    public bool HasSavedKey(LinuxOnboardingProvider provider) => Keys.ContainsKey(provider.Id);
    public Task<ProviderHealthOutcome> TestKeyAsync(LinuxOnboardingProvider provider, string key)
    {
        Calls.Add($"test {provider.Id} {key}");
        return KeyTest();
    }
    public string? SaveKey(LinuxOnboardingProvider provider, string key)
    {
        if (SaveError is null) Keys[provider.Id] = key;
        return SaveError;
    }
    public void OpenGetKey(LinuxOnboardingProvider provider) => Calls.Add($"key page {provider.Id}");
    public Task<LinuxOnboardingApplyResult> ApplyAsync(LinuxOnboardingChoice choice)
    {
        Calls.Add($"apply {choice.Source}");
        return Task.FromResult(ApplyResult);
    }
    public Task RollBackAsync() { Calls.Add("roll back"); return Task.CompletedTask; }
}
