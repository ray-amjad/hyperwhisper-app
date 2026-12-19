using uniffi.hyperwhisper_core;

namespace HyperWhisper.SharedCore;

public static partial class SharedCoreBridge
{
    public sealed record CloudSttFileConstraints(
        long? MaximumBytes,
        TimeSpan? MaximumDuration,
        IReadOnlyList<string> AcceptedFormats);
    public static string CanonicalCloudSttTier(string? value) =>
        HyperwhisperCoreMethods.MigrateCloudAccuracyTier(value);

    public static string? CloudSttProvider(string tierId) =>
        HyperwhisperCoreMethods.CloudSttProvider(tierId);

    /// <summary>
    /// The <c>cloudProvider</c> a CLOUD mode runs on (issue #1709). A missing value — null,
    /// empty or whitespace — means HyperWhisper Cloud, and that answer comes from the shared
    /// core (<c>cloud_stt_effective_mode_cloud_provider</c>), the one rule macOS and Windows
    /// read too. <c>openapi.yaml</c> lets <c>POST /modes</c> omit the key, so such a mode is
    /// stored with a null provider and every reader on this head must agree on what it means.
    /// </summary>
    /// <remarks>
    /// A non-blank value is returned AS STORED. This head's parsers
    /// (<c>ModeAwareTranscriptionRouter.TryMapProvider</c> and friends) already trim and
    /// lower-case it. The legacy ids <c>googlespeech</c> and <c>microsoftazurespeech</c> are
    /// folded in STORAGE instead — once at startup (<c>LegacyCloudProviderFold</c>, issue #601)
    /// and on every write path — with the native heads' tier-preservation rule, which a
    /// read-time fold here could not apply. #1709 changes the blank case only. Call this only
    /// for a cloud mode: a local mode's null is deliberate.
    /// </remarks>
    public static string EffectiveModeCloudProvider(string? storedCloudProvider) =>
        string.IsNullOrWhiteSpace(storedCloudProvider)
            ? HyperwhisperCoreMethods.CloudSttEffectiveModeCloudProvider(storedCloudProvider)
            : storedCloudProvider;

    /// <summary>
    /// The shared storage fold for a mode's <c>cloudProvider</c>
    /// (<c>normalize_cloud_provider</c>), the call Windows (<c>ModeService</c>) and macOS
    /// (<c>PersistenceController</c>) make. A legacy standalone alias (<c>googlespeech</c>,
    /// <c>microsoftazurespeech</c>, and their camelCase spellings) comes back as
    /// <c>hyperwhisper</c> with the accuracy tier it stood for; any other value comes back
    /// lower-cased with a null tier, and null/empty pass through.
    /// </summary>
    public static (string? Provider, string? AccuracyTier) NormalizeCloudProvider(string? value)
    {
        var folded = HyperwhisperCoreMethods.CloudSttNormalizeCloudProvider(value);
        return (folded.@provider, folded.@accuracyTier);
    }

    /// <summary>
    /// Cloud-tier entry ids HyperWhisper Cloud can also serve LIVE, in catalog
    /// order — the eligible set for the streaming cloud-tier picker.
    ///
    /// Catalog-derived (<c>cloudTierEligible</c> AND some model with
    /// <c>streaming: true</c>), never a hand-kept list. Note this is NOT the
    /// entry-level <c>features.streaming</c> hint, which is true for six vendors
    /// we serve no WebSocket route for.
    /// </summary>
    public static IReadOnlyList<string> StreamingCloudSttTiers() =>
        HyperwhisperCoreMethods.CloudSttStreamingCloudTierEntryIds();

    /// <summary>
    /// A HyperWhisper Cloud accuracy tier's own display name, e.g. "ElevenLabs Scribe v2" for
    /// `elevenLabsScribeV2`. The tier is the whole model choice a HyperWhisper Cloud mode has, so
    /// this is the string to draw wherever such a mode is asked what model it runs. Null when the
    /// id is not a catalog tier, so the caller can decide what to draw instead.
    /// </summary>
    public static string? CloudSttTierLabel(string? tierId)
    {
        if (string.IsNullOrWhiteSpace(tierId)) return null;
        var entry = HyperwhisperCoreMethods.CloudSttEntry(tierId.Trim());
        return string.IsNullOrWhiteSpace(entry?.@displayName) ? null : entry!.@displayName;
    }

    public static IReadOnlyList<string> CloudSttDictationModels(string tierId) =>
        HyperwhisperCoreMethods.CloudSttModels(tierId).Select(model => model.@id)
            .Where(id => !IsLiveOnlyCloudSttModel(id)).ToArray();

    /// <summary>
    /// One model row of a vendor group, carrying the TIER that owns it.
    ///
    /// The tier is what the mode saves and what the send path puts in
    /// <c>X-STT-Provider</c>, so a merged company row must keep it per model:
    /// under "Google", <c>chirp-3</c> belongs to <c>googleChirp</c> and
    /// <c>gemini-3-flash</c> to <c>gemini</c>, and picking the wrong one changes
    /// the billing and turns custom vocabulary off.
    /// </summary>
    public sealed record CloudSttVendorModel(
        string TierId,
        string ModelId,
        string DisplayName,
        bool PreviewStatus,
        bool SupportsCustomVocabulary);

    /// <summary>
    /// One COMPANY row of the HyperWhisper Cloud Provider picker, with every
    /// model that company offers across all of its tiers.
    ///
    /// A company that owns several tiers gets one row: Google holds Chirp 3 and
    /// the whole Gemini family together, and the tier follows from the model the
    /// user picks. macOS and Windows have drawn this shape since PR #200; Linux
    /// drew a flat list of 12 tier ids labelled from a translation file until
    /// #837.
    /// </summary>
    public sealed record CloudSttVendorGroup(
        string VendorKey,
        string DisplayName,
        string DefaultTierId,
        IReadOnlyList<string> TierIds,
        IReadOnlyList<CloudSttVendorModel> Models);

    /// <summary>
    /// Every company row for the HyperWhisper Cloud Provider picker, in catalog
    /// order. Live-only models are filtered out, exactly as
    /// <see cref="CloudSttDictationModels"/> filters them: a pre-recorded POST
    /// carrying one is an HTTP 400 on every dictation.
    ///
    /// A group whose models are ALL live-only is dropped, so the picker can
    /// never seat a company with an empty Model row.
    /// </summary>
    public static IReadOnlyList<CloudSttVendorGroup> CloudSttVendorGroups() =>
        HyperwhisperCoreMethods.CloudSttCloudTierVendorGroups()
            .Select(group => new CloudSttVendorGroup(
                VendorKey: group.@vendorKey,
                DisplayName: group.@displayName,
                DefaultTierId: group.@entries[0].@id,
                TierIds: group.@entries.Select(entry => entry.@id).ToArray(),
                Models: group.@entries
                    .SelectMany(entry => entry.@models
                        .Where(model => !IsLiveOnlyCloudSttModel(model.@id))
                        .Select(model => new CloudSttVendorModel(
                            TierId: entry.@id,
                            ModelId: model.@id,
                            DisplayName: model.@displayName,
                            PreviewStatus: model.@previewStatus == true,
                            SupportsCustomVocabulary: model.@supportsCustomVocabulary == true)))
                    .ToArray()))
            .Where(group => group.Models.Count > 0)
            .ToArray();

    /// <summary>
    /// The model a catalog entry serves LIVE: its <c>streaming: true</c> row (the default one
    /// first), or null when the entry lists none.
    /// </summary>
    public static string? CloudSttLiveModel(string entryId)
    {
        var live = HyperwhisperCoreMethods.CloudSttModels(entryId).Where(model => model.@streaming == true).ToArray();
        return (live.FirstOrDefault(model => model.@isDefault == true) ?? live.FirstOrDefault())?.@id;
    }

    public static string? CloudSttDefaultModel(string tierId) =>
        HyperwhisperCoreMethods.CloudSttDefaultModelId(tierId);

    /// <summary>
    /// The picker-space language codes a cloud-stt entry declares, folded to primary subtags
    /// with <c>auto</c> always present, or null when the entry's set is "unverified" or the id
    /// is unknown, and the caller should keep its full list. The fold lives in the Rust core,
    /// so this answers exactly what Windows <c>CloudSttCatalog.PickerLanguageCodesForId</c>
    /// and macOS <c>CloudSTTCatalog.pickerLanguageCodes</c> answer.
    /// </summary>
    public static IReadOnlyList<string>? CloudSttPickerLanguageCodes(string? entryId) =>
        string.IsNullOrWhiteSpace(entryId) ? null : HyperwhisperCoreMethods.CloudSttPickerLanguageCodes(entryId.Trim());

    /// <summary>
    /// PER-MODEL supported language codes from <c>shared-models/models-catalog.json</c>,
    /// or null when that file carries no explicit list for the model (a wildcard
    /// row, a <c>supportsAllLanguages</c> row, or no row at all) and the caller
    /// should keep whatever broader set it already has.
    ///
    /// This is a DIFFERENT file and a different code space from
    /// <c>cloud-stt-catalog.json</c>'s <c>languages.codes</c>: that field is
    /// PROVIDER-level and holds upstream's own codes, this one is per model and
    /// folded to the picker space. Where a provider's models disagree — Azure
    /// MAI's 60 vs 42 — only this one can answer "what does THIS model do".
    ///
    /// <paramref name="provider"/> is the models-catalog provider key
    /// (<c>microsoftAzureSpeech</c>), not the cloud-stt entry id
    /// (<c>azureMaiTranscribe</c>) and not the <c>sttProvider</c> dispatch key
    /// (<c>azure-mai</c>). The three namespaces are deliberately separate.
    /// </summary>
    public static IReadOnlyList<string>? SharedModelVoiceLanguageCodes(string provider, string? modelId)
    {
        var support = HyperwhisperCoreMethods.ModelsLanguageSupport(provider, HwKind.Voice, modelId ?? "");
        return support.@supportsAll || support.@codes.Count == 0 ? null : support.@codes;
    }

    public static CloudSttFileConstraints? CloudSttFileLimits(string tierId)
    {
        var entry = HyperwhisperCoreMethods.CloudSttEntry(tierId);
        if (entry is null) return null;
        var maximumBytes = entry.@maxFileSizeMb is { } mb
            ? checked((long)Math.Round(mb * 1024 * 1024, MidpointRounding.AwayFromZero))
            : (long?)null;
        var maximumDuration = entry.@maxDurationMinutes is { } minutes
            ? TimeSpan.FromMinutes(minutes)
            : (TimeSpan?)null;
        return new(maximumBytes, maximumDuration, entry.@acceptedFormats);
    }

    public static bool CloudSttContainsModel(string tierId, string modelId) =>
        HyperwhisperCoreMethods.CloudSttModels(tierId)
            .Any(model => string.Equals(model.id, modelId, StringComparison.Ordinal));

    // LiveOnlyCloudSttModelIds / IsLiveOnlyCloudSttModel: SharedCoreBridge.ModelRedirect.cs.

    /// <summary>
    /// Tier membership for a PRE-RECORDED request: the model must be in the
    /// tier AND not live-only. Plain <see cref="CloudSttContainsModel"/> accepts
    /// a live-only id, because it genuinely IS a model of the tier — the Linux
    /// model box is a bare text field, and a backup restore or a Local API write
    /// can put one there on any platform. Callers that route a file or a
    /// dictation must use this one and fall back to the tier default.
    /// </summary>
    public static bool CloudSttContainsDictationModel(string tierId, string modelId) =>
        !IsLiveOnlyCloudSttModel(modelId) && CloudSttContainsModel(tierId, modelId);

    /// <summary>
    /// A legacy cloud-STT model id resolved to the id the catalog still carries,
    /// scoped by the persisted <c>cloudProvider</c> identifier.
    /// </summary>
    /// <remarks>
    /// The one alias table lives in <c>hw-catalog</c>
    /// (<c>model_alias.rs</c>) and is what Windows
    /// <c>CloudTranscriptionModels.ResolveModelAlias</c> and macOS
    /// <c>CloudTranscriptionModels.resolveModelAlias</c> both call. This head had
    /// no wrapper for it at all, which is why its Local API could only compare
    /// model ids as raw strings (issue #566).
    ///
    /// <paramref name="providerIdentifier"/> is the storage spelling
    /// (<c>deepgram</c>, <c>microsoftAzureSpeech</c>) — NOT the cloud-STT entry
    /// id (<c>deepgramNova3</c>) and not the <c>sttProvider</c> dispatch key
    /// (<c>azure-mai</c>). Null or an unrecognised identifier means "provider
    /// unknown", and the core then chains every table, exactly as a C# null
    /// provider does on Windows.
    /// </remarks>
    public static string ResolveCloudSttModelAlias(string? modelId, string? providerIdentifier) =>
        string.IsNullOrEmpty(modelId)
            ? modelId ?? string.Empty
            : HyperwhisperCoreMethods.CloudSttResolveModelAlias(modelId, providerIdentifier);

    /// <summary>
    /// The model a HyperWhisper Cloud mode's editor shows for a saved id, SCOPED TO THE
    /// SAVED TIER: the id itself when <paramref name="tierId"/> lists it, else its alias
    /// successor when the SAME tier lists that, else <c>null</c> (the caller falls back to
    /// the tier default, as before). An alias never moves a mode onto a sibling tier:
    /// <c>gemini-2.0-flash</c> under <c>geminiTranscribe</c> aliases to
    /// <c>gemini-3.8-flash</c>, a row of tier <c>gemini</c>, so it is rejected (Codex
    /// review round 2, #3217). A removed id whose successor is in the saved tier opens on
    /// it, so <c>nova-2-medical</c> under <c>deepgramNova3</c> keeps medical (round 1).
    /// The alias pass chains every table: a live row is returned before any alias runs,
    /// and the tier check rejects anything else that is not the tier's own, so a live row
    /// is never rewritten. Same rule as the send paths
    /// (Windows <c>ResolveDictationModelId</c>, macOS <c>resolvedSTTModelId</c>).
    /// </summary>
    public static string? CloudTierModelForSavedId(string? tierId, string? savedId)
    {
        var trimmed = savedId?.Trim();
        if (string.IsNullOrEmpty(tierId) || string.IsNullOrEmpty(trimmed)) return null;
        var rows = HyperwhisperCoreMethods.CloudSttModels(tierId);
        string? Row(string id) => rows.FirstOrDefault(
            model => string.Equals(model.id, id, StringComparison.OrdinalIgnoreCase))?.id;
        return Row(trimmed) ?? Row(ResolveCloudSttModelAlias(trimmed, null));
    }

    /// <summary>
    /// The PRE-RECORDED model a HyperWhisper Cloud request on <paramref name="tierId"/>
    /// dispatches for a stored id: the id when the tier serves it for dictation, else its
    /// alias successor (every table) when the SAME tier serves that, else <c>null</c> and the
    /// caller uses the tier default. The one rule the send path (<c>X-STT-Model</c>) and every
    /// label (History, mode card, status bar) share, so a mode on the removed
    /// <c>nova-2-medical</c> both RUNS and READS as Nova 3 Medical (#3217 verify: the label fell
    /// to the tier default, Nova 3 General). A member id is never rewritten.
    /// </summary>
    public static string? CloudSttDictationModelForStoredId(string? tierId, string? storedId)
    {
        var trimmed = storedId?.Trim();
        if (string.IsNullOrEmpty(tierId) || string.IsNullOrEmpty(trimmed)) return null;
        if (CloudSttContainsDictationModel(tierId, trimmed)) return trimmed;
        var successor = ResolveCloudSttModelAlias(trimmed, null);
        return !string.IsNullOrWhiteSpace(successor) && CloudSttContainsDictationModel(tierId, successor)
            ? successor
            : null;
    }

    /// <summary>
    /// The model an OWN-KEY request for <paramref name="providerIdentifier"/> puts on the wire
    /// when its hw-net request builder is handed <paramref name="builderModelId"/>, so the
    /// History row and the Local API <c>model</c> field report the id actually sent: a mode on
    /// the removed <c>nova-2-general</c> reports <c>nova-3-general</c> (#3217 verify).
    /// </summary>
    /// <remarks>
    /// Each arm copies its builder's matching rule EXACTLY (case and trimming), because the
    /// rules differ (#3217 review):
    /// <list type="bullet">
    /// <item>Deepgram, Mistral, Grok, and OpenAI, Gemini, Gemini Transcribe (#3216)
    /// (<c>resolve_model</c>): trim, then the shared alias table, whole key,
    /// case-insensitive.</item>
    /// <item>AssemblyAI (<c>request_params</c>): the alias table on the id AS PASSED, not
    /// trimmed, case-insensitive. A <c>-medical</c> id is reported whole, as every label names it;
    /// the builder sends the base id plus the medical domain.</item>
    /// <item>Soniox (<c>soniox::resolve_model</c>): trim, then only the EXACT lowercase
    /// <c>stt-async-v4</c> / <c>stt-async-v5</c> become the default; <c>STT-ASYNC-V5</c> is sent
    /// as is.</item>
    /// </list>
    /// Every other provider is returned unchanged. A blank id returns blank; the caller applies
    /// the provider default, as the send path does. Pass the id the head hands the builder:
    /// Linux hands it the trimmed mode value (<c>BodyModel</c>); Windows resolves aliases in each
    /// service first (<c>WindowsByokWireModel</c>). SharedCore.Tests pins every arm against the
    /// real builders.
    /// </remarks>
    public static string ByokWireModelId(string? providerIdentifier, string? builderModelId)
    {
        var id = builderModelId ?? string.Empty;
        var trimmed = id.Trim();
        if (trimmed.Length == 0) return trimmed;
        var provider = providerIdentifier?.Trim().ToLowerInvariant();
        return provider switch
        {
            "deepgram" or "mistral" or "grok" or "openai" or "gemini" or "geminitranscribe"
                => ResolveCloudSttModelAlias(trimmed, provider),
            "assemblyai" => ResolveCloudSttModelAlias(id, provider),
            // For a lowercase id the table's case-insensitive match is the builder's exact one.
            "soniox" => string.Equals(trimmed, trimmed.ToLowerInvariant(), StringComparison.Ordinal)
                ? ResolveCloudSttModelAlias(trimmed, provider)
                : trimmed,
            _ => id,
        };
    }

    /// <summary>
    /// Tier membership that resolves legacy aliases first — the alias-resolving
    /// half of a foreign-model guard.
    /// </summary>
    /// <remarks>
    /// <see cref="CloudSttContainsModel"/> is an exact, case-sensitive scan, so a
    /// legacy-but-serviceable id such as AssemblyAI <c>universal</c> reads as
    /// "not one of this provider's models" and a guard built on it would silently
    /// upgrade the request to a different-priced model. That is the failure
    /// #528's second correction exists to prevent, and it is why this method
    /// exists rather than the raw scan (issue #566).
    ///
    /// It rescues an alias only when the alias TARGET is still catalogued.
    /// <c>universal</c> resolves to <c>universal-2</c>, which the
    /// <c>assemblyAI</c> entry carries. Keeping every alias target catalogued is
    /// the alias table's job, not this method's: <c>hw-catalog</c>'s
    /// <c>alias_targets_are_catalogued</c> test pins it (issue #796).
    ///
    /// The comparison is case-insensitive to match Windows
    /// <c>CloudTranscriptionModels.GetById</c>, whose final compare is
    /// <c>OrdinalIgnoreCase</c>.
    /// </remarks>
    public static bool CloudSttContainsModelResolvingAlias(
        string tierId,
        string? modelId,
        string? providerIdentifier)
    {
        var trimmed = modelId?.Trim();
        if (string.IsNullOrEmpty(trimmed)) return false;
        var canonical = ResolveCloudSttModelAlias(trimmed, providerIdentifier);
        return HyperwhisperCoreMethods.CloudSttModels(tierId)
            .Any(model => string.Equals(model.id, canonical, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The company behind one cloud STT catalog entry: its <c>vendor</c> key and the
    /// <c>vendorDisplayName</c> the catalog spells it with ("SpaceXAI" for Grok). This is the one
    /// company name every model label draws, on every platform.
    /// </summary>
    public sealed record CloudSttVendorInfo(
        string EntryId,
        string VendorKey,
        string VendorDisplayName,
        string? SttProvider);

    /// <summary>
    /// The vendor of a HyperWhisper Cloud tier (a catalog entry id such as <c>grokStt</c>), or
    /// null when the id is not a catalog entry.
    /// </summary>
    public static CloudSttVendorInfo? CloudSttVendorForEntry(string? entryId)
    {
        if (string.IsNullOrWhiteSpace(entryId)) return null;
        var entry = HyperwhisperCoreMethods.CloudSttEntry(CanonicalCloudSttTier(entryId.Trim()));
        return entry is null ? null : VendorInfo(entry);
    }

    /// <summary>
    /// The vendor a mode's own-key <c>cloudProvider</c> (<c>grok</c>, <c>openai</c>, ...) points
    /// at, matched against each entry's <c>sttProvider</c>, then its <c>vendor</c>, then its id.
    /// A bring-your-own-key entry wins a tie. Null when nothing matches.
    /// </summary>
    public static CloudSttVendorInfo? CloudSttVendorForProvider(string? cloudProvider)
    {
        if (string.IsNullOrWhiteSpace(cloudProvider)) return null;
        var key = cloudProvider.Trim();
        var entries = HyperwhisperCoreMethods.CloudSttEntries();
        bool Byok(SttEntry e) => e.@access?.@byokEligible == true;
        SttEntry? Find(Func<SttEntry, string?> field) =>
            entries.Where(e => string.Equals(field(e), key, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(Byok)
                .FirstOrDefault();
        var match = Find(e => e.@sttProvider) ?? Find(e => e.@vendor) ?? Find(e => e.@id);
        return match is null ? null : VendorInfo(match);
    }

    /// <summary>
    /// A model's display name inside one catalog entry, resolving legacy aliases, or null when
    /// the entry does not list it.
    /// </summary>
    public static string? CloudSttModelDisplayName(string entryId, string? modelId, string? providerIdentifier = null)
    {
        if (string.IsNullOrWhiteSpace(modelId)) return null;
        var models = HyperwhisperCoreMethods.CloudSttModels(entryId);
        var canonical = ResolveCloudSttModelAlias(modelId.Trim(), providerIdentifier);
        var model = models.FirstOrDefault(m => string.Equals(m.@id, modelId.Trim(), StringComparison.Ordinal))
            ?? models.FirstOrDefault(m => string.Equals(m.@id, canonical, StringComparison.OrdinalIgnoreCase));
        return model is null || string.IsNullOrWhiteSpace(model.@displayName) ? null : model.@displayName;
    }

    /// <summary>
    /// The catalog's display name for a <c>vendor</c> key (<c>xai</c> to "SpaceXAI"), or null when
    /// no entry carries that vendor.
    /// </summary>
    public static string? CloudSttVendorDisplayName(string? vendorKey)
    {
        if (string.IsNullOrWhiteSpace(vendorKey)) return null;
        var entry = HyperwhisperCoreMethods.CloudSttEntries()
            .FirstOrDefault(e => string.Equals(e.@vendor, vendorKey.Trim(), StringComparison.OrdinalIgnoreCase));
        return entry is null ? null : VendorInfo(entry).VendorDisplayName;
    }

    private static CloudSttVendorInfo VendorInfo(SttEntry entry) =>
        new(entry.@id,
            entry.@vendor,
            string.IsNullOrWhiteSpace(entry.@vendorDisplayName) ? entry.@vendorLabel : entry.@vendorDisplayName!,
            entry.@sttProvider);
}
