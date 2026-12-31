using System.Net.NetworkInformation;
using HyperWhisper.Data.Entities;
using HyperWhisper.ModelReadiness;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.PortableApplication.Persistence;
using HyperWhisper.Services;

namespace HyperWhisper.Linux;

/// <summary>
/// Refuses a cloud mode that cannot transcribe now, before the user speaks (macOS validateAPIKeys): no
/// network, or no key or account for the mode's provider. A missing key for clean-up alone does not stop
/// a recording. The rule itself is the Windows app's.
/// </summary>
/// <param name="readKey">What is known about the key stored under an account, with no request.</param>
internal sealed class LinuxCloudStartGate(
    Func<string, Task<ReadinessState>> readKey,
    Func<string, string> text,
    Func<string, string> providerName,
    Func<bool>? isOnline = null)
{
    internal const string OfflineCode = "provider.offline";
    internal const string MissingKeyCode = "provider.api_key_missing";
    internal const string MissingAccountCode = "account.key_missing";
    private const string CloudAccount = "LicenseKey";
    // A key store that asks the user to unlock it must not hold the recording.
    internal static TimeSpan KeyReadLimit { get; } = TimeSpan.FromSeconds(1);

    /// <summary>Whether any network is connected. One without internet counts as online.</summary>
    internal static bool IsOnline()
    {
        try { return NetworkInterface.GetIsNetworkAvailable(); }
        catch (NetworkInformationException) { return true; }
    }

    public async Task<PlatformResult> CheckAsync(Mode mode)
    {
        if (!string.Equals(mode.ProviderType, "cloud", StringComparison.OrdinalIgnoreCase)) return PlatformResult.Success();
        var online = (isOnline ?? IsOnline)();
        var provider = LegacyCloudProviderFold.TryFold(mode.CloudProvider, mode.CloudAccuracyTier, out var folded, out _)
            ? folded : mode.CloudProvider;
        var account = string.IsNullOrWhiteSpace(provider) ? null : UnifiedModelCatalog.CredentialAccountFor(provider);
        return RecordingStartRules.BlockFor(cloudMode: true, online, !online || await HasKeyAsync(account)) switch
        {
            CloudStartBlock.Offline => PlatformResult.Failure(OfflineCode, text("alerts.api.internet.offline")),
            CloudStartBlock.MissingCredential when account == CloudAccount =>
                PlatformResult.Failure(MissingAccountCode, text("linux.settings.cloud.activate.subtitle")),
            CloudStartBlock.MissingCredential => PlatformResult.Failure(MissingKeyCode, string.Format(
                System.Globalization.CultureInfo.CurrentCulture, text("linux.home.apiKey.missing"), providerName(provider!))),
            _ => PlatformResult.Success(),
        };
    }

    // An unknown provider has no key to look for: the transcription names that problem itself.
    private async Task<bool> HasKeyAsync(string? account)
    {
        if (account is null || account.StartsWith("Provider_", StringComparison.Ordinal)) return true;
        try { return await Task.Run(() => readKey(account)).WaitAsync(KeyReadLimit) != ReadinessState.MissingCredential; }
        catch (Exception) { return true; }
    }
}
