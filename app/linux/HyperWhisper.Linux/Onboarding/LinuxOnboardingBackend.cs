using HyperWhisper.ModelReadiness;

namespace HyperWhisper.Linux;

/// <summary>Where setup sends speech: the three cards of the source step, as on macOS.</summary>
internal enum LinuxOnboardingSource { Cloud, OnDevice, OwnKey }

/// <summary>A model setup offers. <paramref name="DescriptionKey"/> is a catalogued string key.</summary>
internal sealed record LinuxOnboardingModel(
    string Id, string Name, string DescriptionKey, long SizeBytes, bool IsParakeet, bool IsRecommended);

/// <summary>A company whose key setup accepts. <paramref name="Id"/> is the id a mode stores.</summary>
internal sealed record LinuxOnboardingProvider(string Id, string Name)
{
    // The picker shows this when no template applies, and a screen reader reads it.
    public override string ToString() => Name;
}

/// <summary>What the source and setup steps settled on; only a usable choice is ever applied.</summary>
internal sealed record LinuxOnboardingChoice(
    LinuxOnboardingSource Source, LinuxOnboardingModel? Model = null, LinuxOnboardingProvider? Provider = null);

internal enum LinuxOnboardingApplyResult { Applied, NotReady, SaveFailed }

/// <summary>
/// Everything the source and setup steps ask of the running app. Setup tests drive the view models
/// through a fake of this, with no window, keyring, download or network.
/// </summary>
internal interface ILinuxOnboardingBackend
{
    IReadOnlyList<LinuxOnboardingModel> Models { get; }
    IReadOnlyList<LinuxOnboardingProvider> Providers { get; }

    /// <summary>The account state or its balance changed.</summary>
    event EventHandler? CloudChanged;
    bool IsCloudActive { get; }
    /// <summary>The balance as the account page shows it, or null while it is not known.</summary>
    string? CloudCredits { get; }
    /// <summary>Checks and stores an account key. Null means it is active, else why it is not.</summary>
    Task<string?> ActivateCloudAsync(string accountKey);
    void OpenGetCredits();

    Task<bool> IsModelInstalledAsync(LinuxOnboardingModel model);
    /// <summary>Downloads a model. Null means it is installed, an empty string that the user stopped
    /// it, anything else why it failed.</summary>
    Task<string?> DownloadModelAsync(LinuxOnboardingModel model, Action<double> progress);
    void CancelDownload();

    bool HasSavedKey(LinuxOnboardingProvider provider);
    Task<ProviderHealthOutcome> TestKeyAsync(LinuxOnboardingProvider provider, string key);
    /// <summary>Stores a key. Null means it is saved, else why it is not.</summary>
    string? SaveKey(LinuxOnboardingProvider provider, string key);
    void OpenGetKey(LinuxOnboardingProvider provider);

    /// <summary>Points the default mode at the choice. The first call remembers what it replaces.</summary>
    Task<LinuxOnboardingApplyResult> ApplyAsync(LinuxOnboardingChoice choice);
    /// <summary>Puts back the mode, the microphone and the provider keys that setup changed. An
    /// activated account key and a downloaded model stay, as on macOS.</summary>
    Task RollBackAsync();
}
