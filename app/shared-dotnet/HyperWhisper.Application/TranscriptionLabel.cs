using HyperWhisper.Data.Entities;
using HyperWhisper.SharedCore;

namespace HyperWhisper.PortableApplication;

/// <summary>Where a transcription model runs. The small corner badge on the provider logo.</summary>
public enum TranscriptionRoute
{
    /// <summary>On this computer. Chip badge, green.</summary>
    OnDevice,
    /// <summary>Through HyperWhisper Cloud (credits). Cloud badge, blue.</summary>
    HyperWhisperCloud,
    /// <summary>Through the user's own API key. Key badge, secondary.</summary>
    OwnKey,
}

/// <summary>
/// What every place that names a mode's transcription model draws (option A, December 2026): the
/// logo of the company that made the model, the model's display name, and a corner badge saying
/// where it runs. The mode card, the status bar, the mode menu and the history rows all build
/// their label from this one value so they cannot drift. macOS has the same shape in
/// <c>TranscriptionLabel.swift</c>.
///
/// <see cref="VendorName"/> is always the shared cloud STT catalog's <c>vendorDisplayName</c>
/// ("SpaceXAI", never "Grok" or "xAI") for a cloud vendor.
/// </summary>
public sealed record TranscriptionLabel(
    TranscriptionRoute Route,
    string VendorKey,
    string VendorName,
    string ModelId,
    string ModelName)
{
    /// <summary>The bare logo name under Assets/Providers, or null to draw <see cref="Monogram"/>.</summary>
    public string? LogoAssetName => ProviderAssets.KnownAssetNameFor(VendorKey);

    public bool HasLogo => LogoAssetName is not null;

    /// <summary>The tile colour behind the logo (the marks are single-colour ink).</summary>
    public string LogoChipColor => LogoAssetName is { } name
        ? ProviderAssets.ChipColorFor(name)
        : ProviderAssets.NeutralChipColor;

    /// <summary>One letter for a vendor with no PNG.</summary>
    public string Monogram => string.IsNullOrEmpty(VendorName) ? "?" : VendorName[..1].ToUpperInvariant();

    public bool IsOnDevice => Route == TranscriptionRoute.OnDevice;
    public bool IsHyperWhisperCloud => Route == TranscriptionRoute.HyperWhisperCloud;
    public bool IsOwnKey => Route == TranscriptionRoute.OwnKey;

    /// <summary>The value saved on a history row (<see cref="Transcript.TranscriptionRoute"/>).</summary>
    public string RouteStorageValue => TranscriptionLabels.RouteToStorage(Route);

    /// <summary>
    /// "via HyperWhisper Cloud", "your SpaceXAI key" or "on this PC". <paramref name="deviceNoun"/>
    /// is the head's own word for the machine ("this PC" on Windows, "this computer" on Linux).
    /// </summary>
    public string RoutePhrase(string deviceNoun) => Route switch
    {
        TranscriptionRoute.HyperWhisperCloud => "via HyperWhisper Cloud",
        TranscriptionRoute.OwnKey => $"your {VendorName} key",
        _ => $"on {deviceNoun}",
    };

    /// <summary>The hover text: "Grok Voice Transcribe 2 · SpaceXAI · via HyperWhisper Cloud".</summary>
    public string Tooltip(string deviceNoun) => $"{ModelName} · {VendorName} · {RoutePhrase(deviceNoun)}";
}

/// <summary>Builds a <see cref="TranscriptionLabel"/> from a mode or from a saved history row.</summary>
public static class TranscriptionLabels
{
    public const string RouteOnDevice = "onDevice";
    public const string RouteHyperWhisperCloud = "hyperwhisperCloud";
    public const string RouteOwnKey = "ownKey";

    public static string RouteToStorage(TranscriptionRoute route) => route switch
    {
        TranscriptionRoute.HyperWhisperCloud => RouteHyperWhisperCloud,
        TranscriptionRoute.OwnKey => RouteOwnKey,
        _ => RouteOnDevice,
    };

    public static TranscriptionRoute? RouteFromStorage(string? value) => value?.Trim() switch
    {
        RouteHyperWhisperCloud => TranscriptionRoute.HyperWhisperCloud,
        RouteOwnKey => TranscriptionRoute.OwnKey,
        RouteOnDevice => TranscriptionRoute.OnDevice,
        _ => null,
    };

    /// <summary>The label for a mode, or null when there is no mode.</summary>
    /// <param name="localModelName">The head's display name for an on-device model id; null keeps the id.</param>
    public static TranscriptionLabel? ForMode(Mode? mode, Func<string, string?>? localModelName = null)
    {
        if (mode is null) return null;
        var isCloud = string.Equals(mode.ProviderType, "cloud", StringComparison.OrdinalIgnoreCase)
            || string.Equals(mode.Model, "cloud", StringComparison.OrdinalIgnoreCase);
        if (!isCloud)
        {
            var localId = string.Equals(mode.LocalEngine, "parakeet", StringComparison.OrdinalIgnoreCase)
                ? mode.LocalParakeetModel ?? "parakeet-v3"
                : mode.ModelType ?? mode.Model ?? "base";
            return ForLocalModel(localId, localModelName?.Invoke(localId));
        }
        return ForCloud(mode.CloudProvider, mode.CloudAccuracyTier, mode.CloudTranscriptionModel);
    }

    /// <summary>
    /// The label for a cloud mode. A blank or <c>hyperwhisper</c> provider is HyperWhisper Cloud,
    /// whose vendor and model come from the accuracy tier and the chosen model (the tier default
    /// when the tier does not offer the stored model, which is what the router sends). Anything
    /// else is the user's own key for that vendor.
    /// </summary>
    public static TranscriptionLabel ForCloud(string? cloudProvider, string? cloudAccuracyTier, string? cloudTranscriptionModel)
    {
        string provider;
        try { provider = SharedCoreBridge.EffectiveModeCloudProvider(cloudProvider); }
        catch (Exception) { provider = string.IsNullOrWhiteSpace(cloudProvider) ? "hyperwhisper" : cloudProvider!; }
        provider = provider.Trim();

        if (string.Equals(provider, "hyperwhisper", StringComparison.OrdinalIgnoreCase))
        {
            var tier = cloudAccuracyTier ?? string.Empty;
            SharedCoreBridge.CloudSttVendorInfo? vendor = null;
            string? modelId = null;
            string? modelName = null;
            try
            {
                vendor = SharedCoreBridge.CloudSttVendorForEntry(tier);
                if (vendor is not null)
                {
                    modelId = !string.IsNullOrWhiteSpace(cloudTranscriptionModel)
                        && SharedCoreBridge.CloudSttContainsDictationModel(vendor.EntryId, cloudTranscriptionModel.Trim())
                            ? cloudTranscriptionModel.Trim()
                            : SharedCoreBridge.CloudSttDefaultModel(vendor.EntryId);
                    modelName = SharedCoreBridge.CloudSttModelDisplayName(vendor.EntryId, modelId)
                        ?? SharedCoreBridge.CloudSttTierLabel(vendor.EntryId);
                }
            }
            catch (Exception)
            {
                // A core fault still draws a label rather than taking the view down.
            }
            return new TranscriptionLabel(
                TranscriptionRoute.HyperWhisperCloud,
                vendor?.VendorKey ?? "hyperwhisper",
                vendor?.VendorDisplayName ?? "HyperWhisper",
                modelId ?? string.Empty,
                modelName ?? modelId ?? "HyperWhisper Cloud");
        }

        SharedCoreBridge.CloudSttVendorInfo? own = null;
        string? ownModelName = null;
        var ownModelId = cloudTranscriptionModel?.Trim() ?? string.Empty;
        try
        {
            own = SharedCoreBridge.CloudSttVendorForProvider(provider);
            if (own is not null)
            {
                if (string.IsNullOrEmpty(ownModelId))
                    ownModelId = SharedCoreBridge.CloudSttDefaultModel(own.EntryId) ?? string.Empty;
                ownModelName = SharedCoreBridge.CloudSttModelDisplayName(own.EntryId, ownModelId, provider);
            }
        }
        catch (Exception)
        {
        }
        var vendorName = own?.VendorDisplayName ?? (provider.Length > 0 ? char.ToUpperInvariant(provider[0]) + provider[1..] : provider);
        return new TranscriptionLabel(
            TranscriptionRoute.OwnKey,
            own?.VendorKey ?? provider,
            vendorName,
            ownModelId,
            ownModelName ?? (string.IsNullOrEmpty(ownModelId) ? vendorName : ownModelId));
    }

    /// <summary>The label for an on-device model id. The vendor follows the model family.</summary>
    public static TranscriptionLabel ForLocalModel(string modelId, string? displayName = null)
    {
        var (key, name) = LocalVendor(modelId);
        return new TranscriptionLabel(
            TranscriptionRoute.OnDevice,
            key,
            name,
            modelId,
            string.IsNullOrWhiteSpace(displayName) ? modelId : displayName);
    }

    /// <summary>
    /// The company behind an on-device model id: NVIDIA for Parakeet, Nemotron and Canary,
    /// Cohere for Cohere's models, Apple for Apple Speech, and OpenAI for every Whisper size.
    /// </summary>
    public static (string Key, string Name) LocalVendor(string? modelId)
    {
        var id = modelId?.Trim().ToLowerInvariant() ?? string.Empty;
        if (id.StartsWith("parakeet") || id.StartsWith("nemotron") || id.StartsWith("canary"))
            return ("nvidia", "NVIDIA");
        if (id.StartsWith("cohere")) return ("cohere", "Cohere");
        if (id.StartsWith("apple")) return ("apple", "Apple");
        return ("openai", "OpenAI");
    }

    /// <summary>
    /// The label a saved history row draws, or null for a row saved before the model was stored
    /// (it keeps its old provider label; nothing is guessed).
    /// </summary>
    public static TranscriptionLabel? ForHistory(Transcript? transcript) =>
        transcript is null
            ? null
            : FromStored(transcript.TranscriptionRoute, transcript.TranscriptionVendor,
                transcript.TranscriptionModelId, transcript.TranscriptionModelName);

    public static TranscriptionLabel? FromStored(string? route, string? vendorKey, string? modelId, string? modelName)
    {
        if (RouteFromStorage(route) is not { } parsed) return null;
        if (string.IsNullOrWhiteSpace(modelId) && string.IsNullOrWhiteSpace(modelName)) return null;
        var key = vendorKey?.Trim() ?? string.Empty;
        string? vendorName = null;
        try { vendorName = SharedCoreBridge.CloudSttVendorDisplayName(key); }
        catch (Exception) { }
        if (vendorName is null)
        {
            var local = LocalVendorNames.TryGetValue(key, out var n) ? n : null;
            vendorName = local ?? key;
        }
        var id = modelId?.Trim() ?? string.Empty;
        return new TranscriptionLabel(parsed, key, vendorName, id,
            string.IsNullOrWhiteSpace(modelName) ? id : modelName.Trim());
    }

    /// <summary>Stamps the label on a new history row.</summary>
    public static void Stamp(Transcript transcript, TranscriptionLabel? label)
    {
        if (label is null) return;
        transcript.TranscriptionRoute = label.RouteStorageValue;
        transcript.TranscriptionVendor = label.VendorKey;
        transcript.TranscriptionModelId = label.ModelId;
        transcript.TranscriptionModelName = label.ModelName;
    }

    private static readonly Dictionary<string, string> LocalVendorNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["nvidia"] = "NVIDIA",
        ["openai"] = "OpenAI",
        ["cohere"] = "Cohere",
        ["apple"] = "Apple",
        ["hyperwhisper"] = "HyperWhisper",
    };
}
