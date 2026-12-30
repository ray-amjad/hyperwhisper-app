using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using HyperWhisper.Data.Entities;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.SharedCore;
using Microsoft.EntityFrameworkCore;

namespace HyperWhisper.PortableApplication.Persistence;

public sealed partial class ApplicationBackupService(
    ApplicationDb database,
    PortableSettingsService settings,
    ICredentialStore? credentialStore = null,
    string appVersion = "unknown")
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        ReferenceHandler = ReferenceHandler.IgnoreCycles
    };
    private readonly ApplicationDb _database = database ?? throw new ArgumentNullException(nameof(database));
    private readonly PortableSettingsService _settings = settings ?? throw new ArgumentNullException(nameof(settings));
    private readonly ICredentialStore? _credentialStore = credentialStore;
    private readonly string _appVersion = string.IsNullOrWhiteSpace(appVersion)
        ? throw new ArgumentException("App version is required.", nameof(appVersion))
        : appVersion;

    public Task<string> ExportAsync(CancellationToken cancellationToken = default)
        => ExportAsync(BackupExportSelection.All, cancellationToken);

    public async Task<string> ExportAsync(
        BackupExportSelection selection,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selection);
        if (!selection.IncludeModes && selection.SelectedModeIds is not null)
            throw new ArgumentException("Selected mode IDs require mode export to be enabled.", nameof(selection));
        await using var context = _database.CreateContext();
        var modes = selection.IncludeModes
            ? await context.Modes.AsNoTracking().OrderBy(item => item.SortOrder).ToListAsync(cancellationToken)
            : [];
        if (selection.SelectedModeIds is { } selectedModeIds)
        {
            var availableIds = modes.Select(item => item.Id).ToHashSet();
            if (selectedModeIds.Any(id => !availableIds.Contains(id)))
                throw new ArgumentException("A selected mode does not exist.", nameof(selection));
            modes = modes.Where(item => selectedModeIds.Contains(item.Id)).ToList();
        }
        var vocabulary = selection.IncludeVocabulary
            ? await context.VocabularyItems.AsNoTracking().OrderBy(item => item.SortOrder).ToListAsync(cancellationToken)
            : [];
        var platformExtensions = ReadObject(_settings.Get<JsonElement?>("backup.platformExtensions")) ?? new JsonObject();
        var linuxExtension = platformExtensions["linux"]?.DeepClone() as JsonObject ?? new JsonObject();
        var linuxSettings = linuxExtension["settings"]?.DeepClone() as JsonObject ?? new JsonObject();
        ApplyLinuxSettings(linuxSettings);
        linuxExtension["settings"] = linuxSettings;
        platformExtensions["linux"] = linuxExtension;
        var root = new JsonObject
        {
            ["schemaVersion"] = 2,
            ["exportDate"] = DateTimeOffset.UtcNow.ToString("O"),
            ["appVersion"] = _appVersion,
            ["platform"] = "linux",
        };
        if (selection.IncludeSettings)
        {
            root["settings"] = BuildSharedSettings();
            root["platformExtensions"] = platformExtensions;
        }
        if (selection.IncludeModes)
        {
            var modeNodes = modes.Select(ToUniversalMode).ToArray();
            if (modeNodes.Length > 0 && !modeNodes.Any(item => item["isDefault"]?.GetValue<bool>() == true))
                modeNodes[0]["isDefault"] = true;
            root["modes"] = new JsonArray(modeNodes);
        }
        if (selection.IncludeVocabulary)
            root["vocabulary"] = new JsonArray(vocabulary.Select(item => new JsonObject
            {
                ["id"] = item.Id.ToString("D"), ["word"] = item.Word,
                ["replacement"] = item.Replacement, ["sortOrder"] = item.SortOrder,
                ["source"] = "manual",
            }).ToArray());
        if (selection.IncludeCredentials)
            root["apiKeys"] = ExportCredentials();
        var json = root.ToJsonString(SerializerOptions);
        var failures = SharedCoreBridge.ValidateBackup(json);
        if (failures.Count != 0) throw new InvalidOperationException("The generated universal backup did not pass shared-core validation.");
        return json;
    }

    /// <summary>
    /// Writes the Linux platform extension settings into <paramref name="linuxSettings"/>.
    /// </summary>
    private void ApplyLinuxSettings(JsonObject linuxSettings)
    {
        linuxSettings["language"] = _settings.Get("language", "auto");
        linuxSettings["localWhisperBackend"] = _settings.Get("localWhisperBackend", "auto");
        linuxSettings["allowLocalWhisperCpuFallback"] = _settings.Get("allowLocalWhisperCpuFallback", true);
        linuxSettings["localLlmBackend"] = _settings.Get("localLlmBackend", "cpu");
        linuxSettings["allowLocalLlmCpuFallback"] = _settings.Get("allowLocalLlmCpuFallback", true);
        linuxSettings["localApiEnabled"] = _settings.Get("localApiEnabled", false);
        linuxSettings["localApiPort"] = _settings.Get("localApiPort", 51671);
        linuxSettings["autostartEnabled"] = _settings.Get("autostartEnabled", false);
        linuxSettings["toggleShortcutModifiers"] = _settings.Get("toggleShortcutModifiers", "Control, Alt");
        linuxSettings["toggleShortcutKey"] = _settings.Get("toggleShortcutKey", string.Empty);
        linuxSettings["cancelShortcutModifiers"] = _settings.Get("cancelShortcutModifiers", "None");
        linuxSettings["cancelShortcutKey"] = _settings.Get("cancelShortcutKey", "Escape");
        linuxSettings["changeModeShortcutModifiers"] = _settings.Get("changeModeShortcutModifiers", "Control, Shift");
        linuxSettings["changeModeShortcutKey"] = _settings.Get("changeModeShortcutKey", "Period");
        linuxSettings["pushToTalkMode"] = _settings.Get("pushToTalkMode", "Disabled");
        linuxSettings["pushToTalkModifier"] = _settings.Get("pushToTalkModifier", "LeftAlt");
        linuxSettings["pushToTalkShortcutModifiers"] = _settings.Get("pushToTalkShortcutModifiers", "None");
        linuxSettings["pushToTalkShortcutKey"] = _settings.Get("pushToTalkShortcutKey", string.Empty);
        linuxSettings["pushToTalkDoublePressLock"] = _settings.Get("pushToTalkDoublePressLock", false);
        linuxSettings["autoIncreaseMicVolume"] = _settings.Get("autoIncreaseMicVolume", false);
        linuxSettings["keepMicrophoneWarm"] = _settings.Get("keepMicrophoneWarm", false);
        linuxSettings["audioEnvironmentPolicy"] = _settings.Get("audioEnvironmentPolicy", "unchanged");
        linuxSettings["autoDeleteEnabled"] = _settings.Get("autoDeleteEnabled", false);
        linuxSettings["autoDeleteDaysOld"] = _settings.Get("autoDeleteDaysOld", 30);
        linuxSettings["enableVoiceActivityTrimming"] = _settings.Get("audio.enableVoiceActivityTrimming", true);
        linuxSettings["themeMode"] = _settings.Get("themeMode", "system");
        linuxSettings["minimizeToTray"] = _settings.Get("minimizeToTray", true);
        linuxSettings["soundEffectsVolume"] = _settings.Get("soundEffectsVolume", 1d);
        linuxSettings["customEndpoints"] = JsonSerializer.SerializeToNode(
            _settings.Get<PortableCustomPostProcessingEndpoint[]>("customEndpoints", []), SerializerOptions);
    }

    private void CopySetting<T>(JsonObject source, string key)
    {
        if (source[key] is not null) _settings.Set(key, source[key]!.GetValue<T>());
    }

    // By value (#2945): GetValue<int> throws on `14.0`, and that rejects the whole restore.
    private void CopyIntegerSetting(JsonObject source, string key)
    {
        if (source[key] is not null) _settings.Set(key, Int(source, key));
    }

    /// <summary>
    /// Builds the universal-v2 shared <c>settings</c> block from the live settings
    /// store, through the shared core's Linux settings adapter
    /// (<c>hw-backup mapping.rs: linux_settings_to_universal</c>).
    /// </summary>
    /// <remarks>
    /// The WHOLE store is handed to the core, which promotes only the keys that
    /// have a row in its <c>LINUX_*_PAIRS</c> tables — so nothing Linux-only and
    /// nothing device-local (<c>selectedModeId</c>, model paths) can reach the
    /// exported file through this path. The Linux half of the map is near-identity:
    /// <c>PortableSettingsService</c>'s dotted keys ARE the universal keys. The
    /// export defaults live in the same tables, which is what keeps an untouched
    /// profile exporting all 23 shared keys. <see cref="ApplyLinuxSettings"/>
    /// stays native on purpose — its defaults are already duplicated against the
    /// live UI defaults, and a Rust copy would be a third home.
    /// </remarks>
    private JsonObject BuildSharedSettings()
    {
        var settings = _settings.Snapshot();
        var nativeJson = JsonSerializer.Serialize(settings, SerializerOptions);
        var shared = JsonNode.Parse(SharedCoreBridge.LinuxSettingsToUniversal(nativeJson)) as JsonObject
            ?? new JsonObject();
        // Older Linux profiles saved the switch under a local key. Only replace the core's
        // default, never an explicit update preference imported from another platform.
        if (!settings.ContainsKey("general.checkForUpdatesAutomatically")
            && settings.TryGetValue("autoUpdateEnabled", out var legacy)
            && legacy.ValueKind is JsonValueKind.True or JsonValueKind.False)
            shared["general"]!["checkForUpdatesAutomatically"] = legacy.GetBoolean();
        // Streaming mode was removed. The core still has a Linux row for the block and fills it with
        // its defaults, so it is dropped here: new exports carry no streaming settings at all.
        shared.Remove(RetiredStreamingCategory);
        return shared;
    }

    /// <summary>The universal settings category of the removed streaming mode.</summary>
    private const string RetiredStreamingCategory = "streaming";

    // The universal settings the schema types "integer" (shared-backup/hyperwhisper-backup.schema.json).
    private static readonly string[] IntegerSettingKeys = ["advanced.maxRecordingDuration", "advanced.typingSpeedWPM"];

    /// <summary>
    /// Applies an imported universal-v2 shared <c>settings</c> block to the live
    /// settings store, through the shared core's Linux settings adapter
    /// (<c>hw-backup mapping.rs: universal_to_linux_settings</c>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The core reproduces <c>CopyCategory</c>'s rules exactly: the pairs tables
    /// are a per-category ALLOWLIST, so an unknown key inside a known category and
    /// a whole unknown category are both dropped, and an explicit JSON <c>null</c>
    /// leaves the live value alone. That drop is the Linux half of the unknown-key
    /// gap issue #288 names; it is reproduced here, not fixed.
    /// </para>
    /// <para>
    /// The core's answer is DEEP-MERGED over a baseline snapshot of the live store
    /// before it is written back, mirroring <c>BackupManager.swift</c>'s
    /// <c>currentSettingsBaseline()</c> → <c>deepMerged(over:)</c> → apply. The
    /// merge is inert today — the core is present-only, so every key it omits is
    /// simply carried over from the baseline unchanged, which is exactly what the
    /// old per-key <c>Set</c> loop did. It is wired anyway because it is the
    /// defence the day the core returns a COMPLETE native blob. Note the baseline
    /// is snapshotted HERE, not at the start of the import, so the
    /// <c>platformExtensions.linux</c> writes that <c>ApplySelectedSettings</c>
    /// performs first are inside it and survive.
    /// </para>
    /// </remarks>
    private void ApplySharedSettings(JsonObject settings)
    {
        // An older backup may carry the removed streaming block: it is skipped, not applied, and
        // the import goes on. Any native key the core still maps from it is dropped as well.
        var withoutStreaming = settings.DeepClone().AsObject();
        withoutStreaming.Remove(RetiredStreamingCategory);
        var fromCore = JsonNode.Parse(
            SharedCoreBridge.UniversalSettingsToLinuxSettings(withoutStreaming.ToJsonString())) as JsonObject
            ?? new JsonObject();
        foreach (var key in PortableApplication.ViewModels.SettingsViewModel.RetiredStreamingSettingKeys)
            fromCore.Remove(key);
        // The core copies these schema integers raw, so a valid `60.0` would be stored as a double
        // and every later Get<int> of it would throw (#2115). Store the whole number instead.
        // A value no Int32 read accepts (3000000000, 2.5) is dropped, so the live value stays:
        // stored raw, it would throw on every read and fail the next launch (#2616).
        foreach (var key in IntegerSettingKeys)
        {
            if (fromCore[key] is not { } node) continue;
            if (TryReadIntegralInt32(node, out var whole)) fromCore[key] = whole;
            else fromCore.Remove(key);
        }

        var baseline = new JsonObject();
        foreach (var entry in _settings.Snapshot())
            baseline[entry.Key] = JsonNode.Parse(entry.Value.GetRawText());

        var merged = DeepMerge(baseline, fromCore);
        _settings.Replace(merged.ToDictionary(
            entry => entry.Key,
            entry => JsonSerializer.SerializeToElement(entry.Value, SerializerOptions),
            StringComparer.Ordinal));
    }

    /// <summary>
    /// <paramref name="overlay"/> deep-merged over <paramref name="baseline"/>:
    /// overlay wins per key, nested objects merge recursively, and a key only in
    /// the baseline survives. Mirrors <c>BackupManager.swift</c>'s
    /// <c>deepMerged(over:)</c>. Both blobs are flat maps of dotted keys today, so
    /// the recursion never fires; it is kept so the semantics stay macOS's.
    /// </summary>
    private static JsonObject DeepMerge(JsonObject baseline, JsonObject overlay)
    {
        var merged = baseline.DeepClone().AsObject();
        foreach (var entry in overlay)
        {
            if (entry.Value is JsonObject nestedOverlay && merged[entry.Key] is JsonObject nestedBaseline)
            {
                merged[entry.Key] = DeepMerge(nestedBaseline, nestedOverlay);
                continue;
            }
            merged[entry.Key] = entry.Value?.DeepClone();
        }
        return merged;
    }

    private static JsonObject ToUniversalMode(Mode mode)
    {
        var extensions = ReadObject(mode.ForeignPlatformExtensions) ?? new JsonObject();
        var linux = extensions["linux"]?.DeepClone() as JsonObject ?? new JsonObject();
        linux["localEngine"] = mode.LocalEngine;
        linux["localParakeetModel"] = mode.LocalParakeetModel;
        linux["providerType"] = mode.ProviderType;
        linux["modelType"] = mode.ModelType;
        linux["enableScreenOCR"] = mode.EnableScreenOCR;
        linux["customVocabulary"] = mode.CustomVocabulary is null
            ? null
            : new JsonArray(mode.CustomVocabulary.Select(term => (JsonNode?)JsonValue.Create(term)).ToArray());
        linux["isSystemProvided"] = mode.IsSystemProvided;
        linux["createdDate"] = AsUtc(mode.CreatedDate).ToString("O");
        linux["modifiedDate"] = AsUtc(mode.ModifiedDate).ToString("O");
        extensions["linux"] = linux;
        return new JsonObject
        {
            ["id"] = mode.Id.ToString("D"), ["name"] = mode.Name, ["preset"] = mode.Preset,
            ["language"] = mode.Language, ["model"] = mode.Model, ["isDefault"] = mode.IsDefault,
            ["sortOrder"] = mode.SortOrder, ["punctuation"] = mode.Punctuation,
            ["capitalization"] = mode.Capitalization, ["profanityFilter"] = mode.ProfanityFilter,
            ["removeTrailingPeriod"] = mode.RemoveTrailingPeriod, ["englishSpelling"] = mode.EnglishSpelling,
            ["cloudProvider"] = mode.CloudProvider, ["cloudTranscriptionModel"] = mode.CloudTranscriptionModel,
            ["cloudTranscriptionDomain"] = mode.CloudTranscriptionDomain,
            ["postProcessingMode"] = mode.PostProcessingMode, ["postProcessingProvider"] = mode.PostProcessingProvider,
            ["languageModel"] = mode.LanguageModel, ["localPostProcessingModel"] = mode.LocalPostProcessingModel,
            ["userSystemPrompt"] = mode.UserSystemPrompt, ["customInstructions"] = mode.CustomInstructions,
            ["geminiCustomPrompt"] = mode.GeminiCustomPrompt, ["cloudAccuracyTier"] = mode.CloudAccuracyTier,
            ["cloudPostProcessingModel"] = mode.CloudPostProcessingModel,
            ["platformExtensions"] = extensions,
        };
    }

    // Entity-side defaults for a cloud-routing field the backup does not supply.
    // Read from the Mode entity so the canonical default lives in exactly one
    // place — the literals that used to sit inline here were a THIRD copy of the
    // pair, and drifting from Mode.cs would have gone unnoticed.
    private static readonly Mode ModeDefaults = new();

    /// <summary>
    /// Canonicalize a universal mode's name and five cloud-routing fields in the Rust
    /// shared core. The same <c>normalize_universal_mode_json</c> call the Windows
    /// importer makes, so the two heads now agree: before this, Linux ran no
    /// cloudAccuracyTier / cloudPostProcessingModel migration, no catalog
    /// cloudProvider fold, no legacy model-alias resolution and no
    /// cloudTranscriptionDomain gate. Absent fields stay absent — the caller
    /// applies <see cref="ModeDefaults"/>.
    ///
    /// <paramref name="withoutPeerSlice"/> hands the core the mode WITHOUT its
    /// <c>platformExtensions.windows</c> slice, so that slice's tier and
    /// post-processing model do not override the top-level ones. Set when the linux
    /// slice won (#1747): Linux keeps those two fields only at the top level, so a
    /// windows slice preserved from an older Windows import holds a stale copy.
    ///
    /// A backup file is the one input that is arbitrarily old: it can be written
    /// by any past version, on any platform, and restored years later, and it
    /// bypasses the one-shot EF migration entirely, because that migration is
    /// already recorded as applied by the time a restore runs. So a v7-era
    /// backup carrying the retired <c>googleChirp3</c> (or a v5-era <c>high</c>)
    /// is canonicalised HERE or nowhere. The failure it prevents is silent — an
    /// unmigrated tier id resolves to Deepgram at read time with no error, which
    /// changes the user's vendor, credits and <c>X-STT-Provider</c> without
    /// telling them.
    /// </summary>
    private static JsonObject NormalizeCloudRouting(JsonObject mode, bool withoutPeerSlice = false)
    {
        if (withoutPeerSlice && mode["platformExtensions"] is JsonObject extensions && extensions.ContainsKey(PeerModeSlice))
        {
            mode = mode.DeepClone().AsObject();
            mode["platformExtensions"]!.AsObject().Remove(PeerModeSlice);
        }
        return JsonNode.Parse(SharedCoreBridge.NormalizeUniversalMode(mode.ToJsonString()))
            as JsonObject
            ?? throw new JsonException("Mode normalization did not return an object.");
    }

    private static Mode ParseMode(JsonNode? node)
    {
        var value = node as JsonObject ?? throw new JsonException("Mode must be an object.");
        var extensions = value["platformExtensions"] as JsonObject;
        var linux = extensions?["linux"] as JsonObject;
        // The per-mode fields both .NET heads write under the same names (#1712):
        // the linux slice when there is a readable one (a JSON object), else the
        // Windows head's slice. A readable Windows slice with a NEWER modifiedDate
        // also wins: the mode was edited on Windows after this linux slice was
        // preserved there (#1716).
        var peer = ReadablePeerSlice(extensions?[PeerModeSlice] as JsonObject);
        var own = linux is null || PeerSliceIsNewer(linux, peer) ? peer : linux;
        // The cloud tier and post-processing models: a windows slice's copy beats the
        // top-level one only when that slice won. A linux record keeps all three at the
        // top level, so a preserved windows slice holds stale copies (#1747). The core
        // fold reads the tier and cloud model; the local model is read here, as Windows
        // UniversalBackupMapper does.
        var peerWon = peer is not null && own == peer;
        var normalized = NormalizeCloudRouting(value, withoutPeerSlice: linux is not null && own == linux);
        var preservedExtensions = extensions?.DeepClone() as JsonObject;
        // No slice says: a Cloud mode is `model == "cloud"` OR a set cloudProvider
        // (#1690). A Cloud mode with a blank provider stores HyperWhisper Cloud.
        var providerType = String(own, "providerType")
            ?? (String(value, "model") == "cloud" || !string.IsNullOrWhiteSpace(String(value, "cloudProvider")) ? "cloud" : "local");
        var cloudProvider = String(normalized, "cloudProvider");
        if (providerType == "cloud" && string.IsNullOrWhiteSpace(cloudProvider))
            cloudProvider = SharedCoreBridge.EffectiveModeCloudProvider(cloudProvider);
        return new Mode
        {
            Id = Guid.Parse(value["id"]!.GetValue<string>()), Name = normalized["name"]!.GetValue<string>(),
            Preset = String(value, "preset") ?? "hyper", Language = String(value, "language") ?? "en",
            Model = String(value, "model") ?? "base", ModelType = String(own, "modelType") ?? String(value, "model") ?? "base",
            IsDefault = Bool(value, "isDefault"), SortOrder = Int(value, "sortOrder"),
            Punctuation = Bool(value, "punctuation", true), Capitalization = Bool(value, "capitalization", true),
            ProfanityFilter = Bool(value, "profanityFilter"), RemoveTrailingPeriod = Bool(value, "removeTrailingPeriod"),
            EnglishSpelling = String(value, "englishSpelling"), CloudProvider = cloudProvider,
            CloudTranscriptionModel = String(normalized, "cloudTranscriptionModel"), CloudTranscriptionDomain = String(normalized, "cloudTranscriptionDomain"),
            PostProcessingMode = Int(value, "postProcessingMode"), PostProcessingProvider = String(value, "postProcessingProvider"),
            LanguageModel = String(value, "languageModel"), LocalPostProcessingModel = (peerWon ? String(peer, "localPostProcessingModel") : null) ?? String(value, "localPostProcessingModel"),
            UserSystemPrompt = String(value, "userSystemPrompt"), CustomInstructions = String(value, "customInstructions"),
            GeminiCustomPrompt = String(value, "geminiCustomPrompt"),
            CloudAccuracyTier = String(normalized, "cloudAccuracyTier") ?? ModeDefaults.CloudAccuracyTier,
            CloudPostProcessingModel = String(normalized, "cloudPostProcessingModel") ?? ModeDefaults.CloudPostProcessingModel,
            LocalEngine = String(own, "localEngine") ?? "whisper", LocalParakeetModel = String(own, "localParakeetModel"),
            ProviderType = providerType,
            EnableScreenOCR = ScreenOcr(linux is null ? null : own, linux, extensions), CustomVocabulary = StringList(own, "customVocabulary"),
            IsSystemProvided = Bool(own, "isSystemProvided"),
            ForeignPlatformExtensions = preservedExtensions is null || preservedExtensions.Count == 0 ? null : preservedExtensions.ToJsonString(),
            CreatedDate = Date(own, "createdDate") ?? DateTime.UtcNow,
            ModifiedDate = Date(own, "modifiedDate") ?? DateTime.UtcNow,
        };
    }

    /// <summary>
    /// The other .NET head's per-mode slice (#1712). Windows writes the same
    /// per-mode fields as Linux under the same names and JSON types
    /// (<c>customVocabulary</c>, <c>localEngine</c>, <c>localParakeetModel</c>,
    /// <c>providerType</c>, <c>modelType</c>, <c>isSystemProvided</c>,
    /// <c>createdDate</c>, <c>modifiedDate</c>); macOS writes none of them. Read
    /// when the mode has no readable <c>linux</c> slice (absent, or not a JSON
    /// object), or when it carries a newer <c>modifiedDate</c> than the linux slice
    /// (<see cref="PeerSliceIsNewer"/>). The winning slice is read whole, so a stale
    /// preserved Windows value never mixes into a newer linux record. Mirrors
    /// Windows <c>UniversalBackupMapper.ReadPeerModeExtensions</c>.
    /// </summary>
    private const string PeerModeSlice = "windows";

    /// <summary>
    /// True when the readable Windows slice carries a strictly newer
    /// <c>modifiedDate</c> than the linux slice (#1716). A Linux → Windows (edit) →
    /// Linux trip brings the Windows edit back in the windows slice and the OLD
    /// values in the preserved linux slice; the newer one is the user's latest
    /// edit. A tie, or a missing date on either side, keeps the linux slice, so an
    /// unedited trip restores the same values it did before. Mirrors Windows
    /// <c>UniversalBackupMapper.PeerSliceIsNewer</c>.
    /// </summary>
    private static bool PeerSliceIsNewer(JsonObject linux, JsonObject? peer)
        => Date(linux, "modifiedDate") is { } ownDate
            && Date(peer, "modifiedDate") is { } peerDate
            && peerDate > ownDate;

    // EF hands back a stored date with no kind; every writer stores UTC
    // (DateTime.UtcNow), so an unspecified kind is UTC, not local time.
    private static DateTime AsUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Local => value.ToUniversalTime(),
        DateTimeKind.Unspecified => DateTime.SpecifyKind(value, DateTimeKind.Utc),
        _ => value,
    };

    /// <summary>
    /// The peer slice, or null when one of the shared fields in it cannot be read
    /// (a wrong JSON type, a date that does not parse). A bad peer value must not
    /// reject the whole backup: Linux never read this slice before #1712, and
    /// Windows <c>ReadPeerModeExtensions</c> also drops an unreadable peer slice
    /// and keeps the defaults.
    /// </summary>
    private static JsonObject? ReadablePeerSlice(JsonObject? peer)
    {
        if (peer is null) return null;
        try
        {
            _ = String(peer, "modelType"); _ = String(peer, "localEngine");
            _ = String(peer, "localParakeetModel"); _ = String(peer, "providerType");
            _ = StringList(peer, "customVocabulary"); _ = Bool(peer, "isSystemProvided");
            _ = Date(peer, "createdDate"); _ = Date(peer, "modifiedDate");
            _ = String(peer, "localPostProcessingModel");
            return peer;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// The FOREIGN per-mode slices, in lookup order, for a field every head writes
    /// under the same name in its own slice (today only <c>enableScreenOCR</c>).
    /// Linux reads its own slice first, then these: the remaining heads in the
    /// fixed order macos, windows, linux — the rule in <c>shared-backup/AGENTS.md</c>.
    /// </summary>
    private static readonly string[] ForeignModeSliceOrder = ["macos", "windows"];

    /// <summary>
    /// A mode's screen OCR flag (#1498): the <c>linux</c> slice's value when it
    /// carries one (an explicit <c>false</c> wins too), else the first foreign
    /// slice that carries it as a JSON Bool, else <c>false</c>. Mirrors macOS
    /// <c>UniversalModeDTO.platformExtensionBool</c>. <paramref name="newer"/> is the
    /// Windows slice when it beat the linux slice on <c>modifiedDate</c> (#1716); its
    /// JSON Bool comes first.
    /// </summary>
    private static bool ScreenOcr(JsonObject? newer, JsonObject? linux, JsonObject? extensions)
    {
        const string key = "enableScreenOCR";
        if (newer != linux
            && newer?[key] is JsonValue newerValue
            && newerValue.GetValueKind() is JsonValueKind.True or JsonValueKind.False)
            return newerValue.GetValue<bool>();
        if (linux?[key] is not null) return Bool(linux, key);
        foreach (var platform in ForeignModeSliceOrder)
        {
            if (extensions?[platform] is JsonObject slice
                && slice[key] is JsonValue value
                && value.GetValueKind() is JsonValueKind.True or JsonValueKind.False)
                return value.GetValue<bool>();
        }
        return false;
    }

    private static List<string>? StringList(JsonObject? value, string key)
    {
        if (value?[key] is null) return null;
        if (value[key] is JsonArray array)
            return array.Select(item => item?.GetValue<string>() ?? throw new JsonException("Vocabulary terms must be strings.")).ToList();
        var legacy = value[key]!.GetValue<string>();
        return legacy.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
    }

    private static DateTime? Date(JsonObject? value, string key)
    {
        var raw = String(value, key);
        if (raw is null) return null;
        if (!DateTime.TryParse(raw, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var parsed))
            throw new JsonException("Mode timestamp must be an ISO-8601 date.");
        return parsed;
    }

    private static VocabularyItem ParseVocabulary(JsonNode? node)
    {
        var value = node as JsonObject ?? throw new JsonException("Vocabulary item must be an object.");
        // Trimmed on the way in (#2930), the way VocabularyRepository.UpsertAsync and Windows store a
        // word, so 'Kubernetes ' matches an existing 'Kubernetes' instead of landing as a second entry.
        return new VocabularyItem { Id = Guid.Parse(value["id"]!.GetValue<string>()), Word = value["word"]!.GetValue<string>().Trim(), Replacement = String(value, "replacement"), SortOrder = Int(value, "sortOrder") };
    }


    private static void ValidateModes(IReadOnlyList<Mode> modes)
    {
        if (modes.Select(item => item.Id).Distinct().Count() != modes.Count
            || modes.Select(item => item.Name.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() != modes.Count
            || modes.Any(item => string.IsNullOrWhiteSpace(item.Name)))
            throw new InvalidOperationException("Duplicate or invalid modes.");
    }

    /// <summary>
    /// A backup made before #1475/#1777 can carry a word with line breaks inside it. It imports as
    /// one word per non-empty line, the way the add field saves a paste: the first line keeps the
    /// item's id, each further line gets a fresh id and the same replacement. A split line that
    /// repeats a word already in the backup is dropped, so the split alone never fails the import
    /// with a duplicate.
    /// </summary>
    private static List<VocabularyItem> SplitMultiLineWords(List<VocabularyItem> vocabulary)
    {
        if (!vocabulary.Any(item => VocabularyWords.HasLineBreak(item.Word))) return vocabulary;
        var singleLineWords = vocabulary.Where(item => !VocabularyWords.HasLineBreak(item.Word))
            .Select(item => item.Word.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var splitWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<VocabularyItem>(vocabulary.Count);
        foreach (var item in vocabulary)
        {
            // A blank word stays as is, so ValidateVocabulary still refuses it.
            if (!VocabularyWords.HasLineBreak(item.Word) || VocabularyWords.SplitLines(item.Word).Count == 0) { result.Add(item); continue; }
            var first = true;
            foreach (var line in VocabularyWords.SplitLines(item.Word))
            {
                if (singleLineWords.Contains(line) || !splitWords.Add(line)) continue;
                result.Add(new VocabularyItem { Id = first ? item.Id : Guid.NewGuid(), Word = line, Replacement = item.Replacement, SortOrder = item.SortOrder });
                first = false;
            }
        }
        return result;
    }

    private static void ValidateVocabulary(IReadOnlyList<VocabularyItem> vocabulary)
    {
        if (vocabulary.Select(item => item.Id).Distinct().Count() != vocabulary.Count
            || vocabulary.Select(item => item.Word.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() != vocabulary.Count
            || vocabulary.Any(item => string.IsNullOrWhiteSpace(item.Word)))
            throw new InvalidOperationException("Duplicate or invalid vocabulary.");
    }

    private static JsonObject? ReadObject(JsonElement? element) => element is { ValueKind: JsonValueKind.Object } value ? JsonNode.Parse(value.GetRawText()) as JsonObject : null;
    private static JsonObject? ReadObject(string? json) { try { return string.IsNullOrWhiteSpace(json) ? null : JsonNode.Parse(json) as JsonObject; } catch (JsonException) { return null; } }
    private static string? String(JsonObject? value, string key) => value?[key] is null ? null : value[key]!.GetValue<string?>();
    private static bool Bool(JsonObject? value, string key, bool fallback = false) => value?[key]?.GetValue<bool?>() ?? fallback;
    // By value, like the core (#2115): `"sortOrder": 1.0` is 1. A fraction or a string still throws.
    private static int Int(JsonObject value, string key) => value[key] switch
    {
        null => 0,
        var node when TryReadIntegralInt32(node, out var result) => result,
        _ => throw new InvalidOperationException($"{key} must be an integer.")
    };
}
