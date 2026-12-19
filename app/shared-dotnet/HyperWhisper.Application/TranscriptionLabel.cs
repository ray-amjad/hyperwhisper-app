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
/// The one set of sizes and colours for the logo + route badge, used by the Windows and Linux
/// controls (macOS mirrors them in <c>TranscriptionLabelView.swift</c>). Ray's mock-up (option A):
/// a 16 px logo on the mode card, 14 px wherever the label sits inline (status bar, History), and
/// a 12 px badge on the logo's bottom-right corner: a white disc with the route glyph (cloud, key,
/// chip) drawn in the route colour at 8 px, ringed in the card colour so it stands off the logo.
/// A white disc reads on the dark theme and on every logo tile; a white glyph on a coloured disc
/// at this size turned into a coloured dot.
/// </summary>
public static class TranscriptionLabelMetrics
{
    /// <summary>The logo tile on a mode card.</summary>
    public const double CardLogo = 16;

    /// <summary>The logo tile inline: status bar, History list and detail.</summary>
    public const double InlineLogo = 14;

    /// <summary>The badge's outer diameter, ring included.</summary>
    public const double Badge = 12;

    /// <summary>The ring around the badge disc (card colour).</summary>
    public const double BadgeRing = 1;

    /// <summary>The route glyph's box inside the badge.</summary>
    public const double BadgeGlyph = 8;

    /// <summary>How far the badge sits past the logo's right and bottom edges.</summary>
    public const double BadgeOverhang = 4;

    /// <summary>The badge disc.</summary>
    public const string BadgeDiscColor = "#FFFFFF";

    /// <summary>The route glyph's colour on the white disc (the mock-up's blue / grey / green).</summary>
    public static string BadgeGlyphColor(TranscriptionRoute route) => route switch
    {
        TranscriptionRoute.HyperWhisperCloud => "#0A6CFF",
        TranscriptionRoute.OwnKey => "#48484E",
        _ => "#1F9D45",
    };

    /// <summary>The logo size for a placement.</summary>
    public static double LogoSize(bool onModeCard) => onModeCard ? CardLogo : InlineLogo;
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
    /// "via HyperWhisper Cloud", "your SpaceXAI key" or "on this PC", in the UI language.
    /// <paramref name="onDeviceKey"/> is the head's own catalog key for the machine
    /// (<see cref="TranscriptionRoutePhrases.ThisPcKey"/> on Windows,
    /// <see cref="TranscriptionRoutePhrases.ThisComputerKey"/> on Linux). <paramref name="text"/>
    /// reads a key from the head's catalog (Windows <c>Loc.S</c>, the Linux bridge); null, or a
    /// miss, reads the English.
    /// </summary>
    public string RoutePhrase(string onDeviceKey, Func<string, string?>? text = null) => Route switch
    {
        TranscriptionRoute.HyperWhisperCloud => TranscriptionRoutePhrases.Text(TranscriptionRoutePhrases.HyperWhisperCloudKey, text),
        TranscriptionRoute.OwnKey => TranscriptionRoutePhrases.Format(TranscriptionRoutePhrases.OwnKeyKey, text, VendorName),
        _ => TranscriptionRoutePhrases.Text(onDeviceKey, text),
    };

    /// <summary>The hover text: "Grok Voice Transcribe 2 · SpaceXAI · via HyperWhisper Cloud".</summary>
    public string Tooltip(string onDeviceKey, Func<string, string?>? text = null) =>
        $"{ModelName} · {VendorName} · {RoutePhrase(onDeviceKey, text)}";
}

/// <summary>
/// The catalog keys of the route phrase in a model label's hover text (Strings.resx, shared by
/// Windows and Linux). Company and model names are never translated: the vendor goes into
/// <see cref="OwnKeyKey"/>'s <c>{0}</c>.
/// </summary>
public static class TranscriptionRoutePhrases
{
    public const string HyperWhisperCloudKey = "model.label.route.hyperwhisperCloud";
    public const string OwnKeyKey = "model.label.route.ownKey";
    public const string ThisPcKey = "model.label.route.thisPc";
    public const string ThisComputerKey = "model.label.route.thisComputer";

    // The base catalog's English, for a caller with no catalog (tests, a view built before the
    // app's localizer). Strings.resx stays the source the translations follow.
    private static readonly Dictionary<string, string> English = new(StringComparer.Ordinal)
    {
        [HyperWhisperCloudKey] = "via HyperWhisper Cloud",
        [OwnKeyKey] = "your {0} key",
        [ThisPcKey] = "on this PC",
        [ThisComputerKey] = "on this computer",
    };

    public static string Text(string key, Func<string, string?>? text)
    {
        var value = text?.Invoke(key);
        // A catalog that does not know the key hands the key back (Linux) or an empty string.
        if (string.IsNullOrWhiteSpace(value) || string.Equals(value, key, StringComparison.Ordinal))
            value = English.TryGetValue(key, out var english) ? english : key;
        return value;
    }

    public static string Format(string key, Func<string, string?>? text, string argument)
    {
        var format = Text(key, text);
        try { return string.Format(System.Globalization.CultureInfo.CurrentCulture, format, argument); }
        catch (FormatException) { return string.Format(System.Globalization.CultureInfo.InvariantCulture, English[key], argument); }
    }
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
    /// <remarks>
    /// Cloud vs on-device is decided exactly as the routers decide it: <see cref="Mode.ProviderType"/>
    /// is <c>"cloud"</c> (Linux <c>ModeAwareTranscriptionRouter</c>, Windows
    /// <c>TranscriptionOrchestrator</c>), and anything else runs on this machine. The legacy
    /// <see cref="Mode.Model"/> column is NOT read for routing: a local mode can still hold
    /// <c>Model = "cloud"</c> from an older editor, and it runs on device.
    /// </remarks>
    /// <param name="localModelName">The head's display name for an on-device model id; null keeps the id.</param>
    /// <param name="ownKeyWireModel">The head's own-key wire model for (provider, stored id), when the head
    /// resolves ids before hw-net's builder (Windows); null uses <see cref="SharedCoreBridge.ByokWireModelId"/>
    /// on the trimmed id, which is what the portable send path hands the builder.</param>
    public static TranscriptionLabel? ForMode(
        Mode? mode,
        Func<string, string?>? localModelName = null,
        Func<string, string?, string>? ownKeyWireModel = null)
    {
        if (mode is null) return null;
        if (!IsCloudMode(mode))
        {
            var localId = LocalModelId(mode);
            return ForLocalModel(localId, localModelName?.Invoke(localId));
        }
        return ForCloud(mode.CloudProvider, mode.CloudAccuracyTier, mode.CloudTranscriptionModel, ownKeyWireModel);
    }

    /// <summary>The routers' one test: <c>ProviderType == "cloud"</c>.</summary>
    public static bool IsCloudMode(Mode mode) =>
        string.Equals(mode.ProviderType, "cloud", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The on-device model a local mode runs: the Parakeet id for the sherpa-onnx engine, else the
    /// Whisper type. A blank or legacy <c>"cloud"</c> id is skipped (it names no local model).
    /// </summary>
    public static string LocalModelId(Mode mode)
    {
        if (string.Equals(mode.LocalEngine, "parakeet", StringComparison.OrdinalIgnoreCase))
            return UsableLocalId(mode.LocalParakeetModel) ?? "parakeet-v3";
        return UsableLocalId(mode.ModelType) ?? UsableLocalId(mode.Model) ?? "base";
    }

    private static string? UsableLocalId(string? id) =>
        string.IsNullOrWhiteSpace(id) || string.Equals(id.Trim(), "cloud", StringComparison.OrdinalIgnoreCase)
            ? null
            : id.Trim();

    /// <summary>
    /// The label for a cloud mode. A blank or <c>hyperwhisper</c> provider is HyperWhisper Cloud,
    /// whose vendor and model come from the accuracy tier and the chosen model (its alias successor
    /// on the same tier, else the tier default, when the tier does not offer the stored model —
    /// which is what the router sends). Anything
    /// else is the user's own key for that vendor.
    /// </summary>
    public static TranscriptionLabel ForCloud(
        string? cloudProvider,
        string? cloudAccuracyTier,
        string? cloudTranscriptionModel,
        Func<string, string?, string>? ownKeyWireModel = null)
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
                    // The send path's own rule: the stored id, else its alias successor on THIS
                    // tier, else the tier default. Without the successor step a mode on the removed
                    // nova-2-medical SENT nova-3-medical but READ "Nova 3 General" (#3217 verify).
                    modelId = SharedCoreBridge.CloudSttDictationModelForStoredId(vendor.EntryId, cloudTranscriptionModel)
                        ?? SharedCoreBridge.CloudSttDefaultModel(vendor.EntryId);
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
                // The id actually sent: a mode on the removed nova-2-general records nova-3-general
                // on its History row, not the stored id (#3217 verify). Same matching rule (case,
                // trimming) as the builder, from the id the head hands it (#3217 review).
                if (string.IsNullOrEmpty(ownModelId))
                    ownModelId = SharedCoreBridge.CloudSttDefaultModel(own.EntryId) ?? string.Empty;
                else
                    ownModelId = ownKeyWireModel?.Invoke(provider, cloudTranscriptionModel)
                        ?? SharedCoreBridge.ByokWireModelId(provider, ownModelId);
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

    /// <summary>
    /// The label for a LIVE-STREAMING session, built from the config the session was started with
    /// (the Streaming settings' provider, model and cloud tier, not the mode), so a History row
    /// names what was actually streamed to. Null when the catalog cannot answer.
    /// </summary>
    /// <remarks>
    /// The model is what the shared core puts on the wire for that config: an explicit model
    /// (Deepgram's model box, Linux's fixed Gemini Live id); else the catalog entry's
    /// <c>streaming: true</c> model (HyperWhisper Cloud's tier, Gemini Live); else, for Deepgram
    /// and SpaceXAI whose live socket sends the entry default, that default. ElevenLabs' and
    /// OpenAI's live models have no catalog row, so their label names the company only.
    /// HyperWhisper Cloud's tier falls back to <c>deepgramNova3</c> when it is not a live tier,
    /// as the core's relay path does (<c>hw_cloud::stt_provider_for_tier</c>).
    /// </remarks>
    /// <param name="localModelName">The head's display name for an on-device streaming model id.</param>
    public static TranscriptionLabel? ForStreaming(
        LiveTranscriptionProvider provider,
        string? model,
        string? cloudTier,
        Func<string, string?>? localModelName = null)
    {
        try
        {
            var explicitModel = string.IsNullOrWhiteSpace(model) ? null : model.Trim();
            switch (provider)
            {
                case LiveTranscriptionProvider.ParakeetLocal:
                case LiveTranscriptionProvider.NemotronLocal:
                {
                    var id = explicitModel
                        ?? (provider == LiveTranscriptionProvider.ParakeetLocal ? "parakeet-v3" : "nemotron");
                    return ForLocalModel(id, localModelName?.Invoke(id));
                }
                case LiveTranscriptionProvider.HyperWhisperCloud:
                {
                    var requested = cloudTier?.Trim();
                    var tier = SharedCoreBridge.StreamingCloudSttTiers()
                        .FirstOrDefault(id => string.Equals(id, requested, StringComparison.OrdinalIgnoreCase))
                        ?? LiveDefaultCloudTier;
                    return LiveLabel(TranscriptionRoute.HyperWhisperCloud, tier, null, wireDefaultIsCatalogDefault: false);
                }
                default:
                    var entry = LiveOwnKeyEntry(provider);
                    return entry is null
                        ? null
                        : LiveLabel(TranscriptionRoute.OwnKey, entry, explicitModel,
                            wireDefaultIsCatalogDefault: provider is LiveTranscriptionProvider.Deepgram or LiveTranscriptionProvider.Grok);
            }
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>The live tier the relay serves when the stored one is not a live tier.</summary>
    private const string LiveDefaultCloudTier = "deepgramNova3";

    /// <summary>The catalog entry each own-key live socket belongs to (the core's CATALOG_ENTRY_IDs).</summary>
    private static string? LiveOwnKeyEntry(LiveTranscriptionProvider provider) => provider switch
    {
        LiveTranscriptionProvider.Deepgram => "deepgramNova3",
        LiveTranscriptionProvider.ElevenLabs => "elevenLabsScribeV2",
        LiveTranscriptionProvider.OpenAi => "openaiWhisper",
        LiveTranscriptionProvider.Grok => "grokStt",
        LiveTranscriptionProvider.GeminiTranscribe => "geminiTranscribe",
        _ => null,
    };

    private static TranscriptionLabel? LiveLabel(
        TranscriptionRoute route, string entryId, string? explicitModel, bool wireDefaultIsCatalogDefault)
    {
        var vendor = SharedCoreBridge.CloudSttVendorForEntry(entryId);
        if (vendor is null) return null;
        var modelId = explicitModel
            ?? SharedCoreBridge.CloudSttLiveModel(vendor.EntryId)
            ?? (wireDefaultIsCatalogDefault ? SharedCoreBridge.CloudSttDefaultModel(vendor.EntryId) : null);
        string? modelName = null;
        if (!string.IsNullOrEmpty(modelId))
        {
            if (explicitModel is not null && vendor.SttProvider is { } sttProvider)
                modelId = SharedCoreBridge.ResolveCloudSttModelAlias(modelId, sttProvider);
            modelName = SharedCoreBridge.CloudSttModelDisplayName(vendor.EntryId, modelId, vendor.SttProvider);
        }
        return new TranscriptionLabel(
            route,
            vendor.VendorKey,
            vendor.VendorDisplayName,
            modelId ?? string.Empty,
            modelName ?? (string.IsNullOrEmpty(modelId) ? vendor.VendorDisplayName : modelId));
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
