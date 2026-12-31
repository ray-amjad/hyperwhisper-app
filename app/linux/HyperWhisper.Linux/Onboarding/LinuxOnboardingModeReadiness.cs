using HyperWhisper.Data.Entities;
using HyperWhisper.ModelReadiness;
using HyperWhisper.SharedCore;

namespace HyperWhisper.Linux;

internal sealed class LinuxOnboardingModeReadiness(
    IProviderCredentialSource credentials,
    ILocalModelReadinessSource localModels,
    IReadOnlyList<ModelCapability>? capabilities = null)
{
    private readonly IProviderCredentialSource _credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
    private readonly ILocalModelReadinessSource _localModels = localModels ?? throw new ArgumentNullException(nameof(localModels));
    private readonly IReadOnlyList<ModelCapability> _capabilities = capabilities ?? UnifiedModelCatalog.LoadBundled();

    public async ValueTask<bool> IsReadyAsync(Mode mode, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mode);
        cancellationToken.ThrowIfCancellationRequested();
        if (string.Equals(mode.ProviderType, "local", StringComparison.OrdinalIgnoreCase))
        {
            var parakeet = string.Equals(mode.LocalEngine, "parakeet", StringComparison.OrdinalIgnoreCase);
            var modelId = parakeet
                ? mode.LocalParakeetModel ?? mode.Model ?? "parakeet-v3"
                : mode.ModelType ?? mode.Model ?? "base";
            var provider = parakeet ? "parakeet" : "localWhisper";
            var capability = _capabilities.FirstOrDefault(item =>
                item.Deployment == ModelDeployment.Local
                && item.Workload == ModelWorkload.Voice
                && item.Surface == ModelSurface.BatchTranscription
                && string.Equals(item.ProviderId, provider, StringComparison.OrdinalIgnoreCase)
                && string.Equals(item.ModelId, modelId, StringComparison.Ordinal));
            return capability is not null
                && await _localModels.IsInstalledAsync(capability, cancellationToken).ConfigureAwait(false);
        }

        if (!string.Equals(mode.ProviderType, "cloud", StringComparison.OrdinalIgnoreCase)) return false;
        // A cloud mode with no stored provider runs on HyperWhisper Cloud (issue #1709), so it is
        // ready exactly when an explicit "hyperwhisper" mode would be.
        var providerId = NormalizeCloudProvider(SharedCoreBridge.EffectiveModeCloudProvider(mode.CloudProvider));
        var knownProvider = string.Equals(providerId, "hyperwhisper", StringComparison.Ordinal)
            || _capabilities.Any(item => item.Deployment == ModelDeployment.Cloud
                && item.Workload == ModelWorkload.Voice
                && item.Surface == ModelSurface.BatchTranscription
                && string.Equals(item.ProviderId, providerId, StringComparison.OrdinalIgnoreCase)
                && (string.IsNullOrWhiteSpace(mode.CloudTranscriptionModel)
                    || string.Equals(item.ModelId, mode.CloudTranscriptionModel, StringComparison.Ordinal)));
        if (!knownProvider) return false;
        var credential = await _credentials.GetCredentialAsync(
            UnifiedModelCatalog.CredentialAccountFor(providerId), cancellationToken).ConfigureAwait(false);
        return credential?.IsPresent == true;
    }

    /// <summary>
    /// The provider id a cloud mode's readiness is judged on. The legacy standalone aliases go
    /// through the shared storage fold (issue #601), the same call the Local API, the startup
    /// pass and the Mode editor make, so <c>googlespeech</c> / <c>microsoftazurespeech</c> read
    /// as HyperWhisper Cloud here too; this used to map them to <c>google-chirp</c> /
    /// <c>azure-mai</c>, which no capability matched after catalog v8. The macOS spelling
    /// <c>xai</c> is not a legacy alias in the catalog, so its fold onto <c>grok</c> stays.
    /// </summary>
    internal static string NormalizeCloudProvider(string provider)
    {
        var folded = (SharedCoreBridge.NormalizeCloudProvider(provider.Trim()).Provider ?? string.Empty)
            .Trim().ToLowerInvariant();
        return folded switch
        {
            "xai" => "grok",
            // A mode stores this vendor without the hyphen the catalog spells it with.
            "geminitranscribe" => "gemini-transcribe",
            _ => folded,
        };
    }
}
