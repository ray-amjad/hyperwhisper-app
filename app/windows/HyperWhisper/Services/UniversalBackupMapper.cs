using System.Text.Json;
using System.Text.Json.Nodes;
using HyperWhisper.Data.Entities;
using HyperWhisper.Models;
using HyperWhisper.Services.AppShell;
using HyperWhisper.SharedCore;
using uniffi.hyperwhisper_core;

namespace HyperWhisper.Services;

/// <summary>
/// UNIVERSAL BACKUP MAPPER
///
/// Bidirectional mapping between Windows EF Core entities / SettingsService
/// and the cross-platform universal backup format (schemaVersion 2).
///
/// Export: Windows entities → UniversalBackup
/// Import: UniversalBackup → Windows entities
/// </summary>
public static class UniversalBackupMapper
{
    private static readonly JsonSerializerOptions CamelCaseOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    // =========================================================================
    // SHARED-CORE MODE NORMALIZATION
    // =========================================================================

    /// <summary>
    /// Canonicalize an imported mode's name and five cloud-routing fields in the Rust
    /// shared core (<c>normalize_universal_mode_json</c>): the cloudProvider
    /// catalog fold, the legacy model-alias tables, the present-only
    /// cloudAccuracyTier / cloudPostProcessingModel migration including the
    /// platformExtensions.windows override, and the cloudTranscriptionDomain
    /// gate. Linux's importer calls the same function, so both heads agree.
    /// </summary>
    /// <remarks>
    /// PRESENT-ONLY: the core returns a field ABSENT (null here) when no source
    /// supplied one, so the caller keeps the Mode entity's own default instead of
    /// the core's. The normalized name and five cloud-routing properties are read
    /// from the result; every other field is taken from the original DTO.
    ///
    /// <paramref name="withoutOwnSlice"/> hands the core the mode WITHOUT its
    /// <c>platformExtensions.windows</c> slice, so that slice's tier and
    /// post-processing model do not override the top-level ones. Set when a newer
    /// linux slice won (#1747): the Linux head keeps those two fields only at the
    /// top level, so the top level holds its edit and the windows slice a stale copy.
    /// </remarks>
    private static UniversalMode NormalizeCloudRouting(UniversalMode universal, bool withoutOwnSlice = false)
    {
        try
        {
            var node = JsonSerializer.SerializeToNode(universal, CamelCaseOptions)!.AsObject();
            if (withoutOwnSlice && node["platformExtensions"] is JsonObject extensions)
                extensions.Remove("windows");
            var json = HyperwhisperCoreMethods.NormalizeUniversalModeJson(node.ToJsonString());
            return JsonSerializer.Deserialize<UniversalMode>(json, CamelCaseOptions) ?? universal;
        }
        catch (Exception ex)
        {
            // A malformed mode must not abort the whole restore; fall back to the
            // raw values, which is what an un-normalized import used to do.
            LoggingService.Warn(
                $"UniversalBackupMapper: cloud-routing normalization failed for '{universal.Name}': {ex.Message}");
            return universal;
        }
    }

    // PRESENT-ONLY storage-string migrations, still used by the EXPORT half
    // (MapMode). The IMPORT half no longer needs them — NormalizeCloudRouting
    // above does the whole job in one core call — but on export there is no
    // universal mode to hand the core, only a Mode entity, so the two scalar
    // migrations are called directly.
    //
    // Present-only: a null/whitespace source returns null so the caller keeps
    // whatever default it already had, rather than letting the core write its own
    // default where the field was intentionally absent.
    private static string? MigrateCloudAccuracyTierPresent(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        return HyperwhisperCoreMethods.MigrateCloudAccuracyTier(value);
    }

    private static string? MigrateCloudPpModelPresent(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        return HyperwhisperCoreMethods.MigrateCloudPpModel(value);
    }

    // Entity-side defaults for an absent field (read from the Mode entity so the
    // canonical default lives in exactly one place).
    private static readonly Mode ModeDefaults = new();

    // =========================================================================
    // EXPORT: Windows → Universal
    // =========================================================================

    /// <summary>
    /// Maps current Windows settings to universal settings format, through the
    /// shared core's Windows settings adapter
    /// (<c>hw-backup mapping.rs: windows_settings_to_universal</c>).
    /// </summary>
    /// <remarks>
    /// The (native, universal) renames — <c>textOutput.pasteResultText</c> ←
    /// <c>AutoPasteEnabled</c> — live in the core's <c>WINDOWS_*_PAIRS</c> tables,
    /// so Windows, Linux and macOS answer from one map. The core emits the
    /// universal categories and nothing else; <see cref="BuildPlatformExtensions"/>
    /// is still the only thing that writes <c>platformExtensions.windows</c>, and it
    /// stays a CURATED list.
    /// <para>
    /// Streaming mode was removed, so the snapshot carries no <c>Streaming*</c> key
    /// and a new backup has no <c>settings.streaming</c> block. It is cleared here
    /// as well, so nothing (a core default, a preserved key) can bring it back.
    /// </para>
    /// </remarks>
    public static UniversalSettings MapSettings(SettingsService settings)
    {
        var universalJson = HyperwhisperCoreMethods.WindowsSettingsToUniversalSettingsJson(
            settings.BuildBackupSettingsSnapshot());
        var universal = JsonSerializer.Deserialize<UniversalSettings>(universalJson, CamelCaseOptions)
            ?? new UniversalSettings();

        MergeUnknownSettings(universal, settings.BackupUnknownSettings);
        universal.Streaming = null;
        return universal;
    }

    // =========================================================================
    // UNKNOWN SETTINGS KEYS — capture on import, re-emit on export
    // =========================================================================

    /// <summary>
    /// The five known universal settings categories. <c>streaming</c> stays known
    /// (so an old backup's block is never mistaken for a future section) but is
    /// retired: its keys are neither applied nor preserved.
    /// </summary>
    private static readonly string[] SettingsSections =
        ["general", "textOutput", "storage", "streaming", "advanced"];

    /// <summary>
    /// Builds the section-keyed blob stored in
    /// <c>SettingsService.BackupUnknownSettings</c> from a freshly deserialized
    /// <see cref="UniversalSettings"/>, or <c>null</c> when the backup carried no
    /// unknown key at all.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The blob MIRRORS the universal <c>settings</c> tree: a key unknown inside a
    /// known section nests under that section's name, and a whole unknown section
    /// sits at the top of the same object. That is unambiguous — a root-level entry
    /// can never collide with one of the five section names, because those five are
    /// declared properties and therefore never reach
    /// <see cref="UniversalSettings.Additional"/>.
    /// </para>
    /// <para>
    /// Same routing rule as the macOS adapter's category-keyed
    /// <c>platformExtensions.macos.settings</c> (<c>mapping.rs</c>: every key routes
    /// home by its recorded category, no per-key allowlist that could silently
    /// misroute a future key). Windows copies the RULE, not the parking location:
    /// <c>platformExtensions.windows</c> stays a curated list, which is exactly why
    /// these keys need a field of their own.
    /// </para>
    /// </remarks>
    private static string? BuildUnknownSettings(UniversalSettings universal)
    {
        var blob = new JsonObject();

        // Whole unknown sections, at the root of the blob.
        CopyUnknown(blob, universal.Additional, typeof(UniversalSettings));

        // Unknown keys inside a known section, under that section's name.
        AddSection(blob, "general", universal.General?.Additional, typeof(UniversalGeneralSettings));
        AddSection(blob, "textOutput", universal.TextOutput?.Additional, typeof(UniversalTextOutputSettings));
        AddSection(blob, "storage", universal.Storage?.Additional, typeof(UniversalStorageSettings));
        // Not "streaming": streaming mode was removed, so an old backup's streaming
        // block (known or unknown keys) is skipped, not preserved for re-export.
        AddSection(blob, "advanced", universal.Advanced?.Additional, typeof(UniversalAdvancedSettings));

        return blob.Count == 0 ? null : blob.ToJsonString();

        static void AddSection(
            JsonObject blob, string name, Dictionary<string, JsonElement>? unknown, Type declaring)
        {
            var section = new JsonObject();
            CopyUnknown(section, unknown, declaring);
            if (section.Count > 0) blob[name] = section;
        }

        static void CopyUnknown(
            JsonObject target, Dictionary<string, JsonElement>? unknown, Type declaring)
        {
            if (unknown == null) return;
            var declared = DeclaredJsonNames(declaring);
            foreach (var entry in unknown)
            {
                // Belt and braces: System.Text.Json already excludes declared names
                // on deserialize, so this only matters if a name is promoted to a
                // real property later.
                if (declared.Contains(entry.Key)) continue;
                target[entry.Key] = JsonNode.Parse(entry.Value.GetRawText());
            }
        }
    }

    /// <summary>
    /// Re-attaches a stored <see cref="BuildUnknownSettings"/> blob onto a typed
    /// <see cref="UniversalSettings"/> so <c>System.Text.Json</c> emits every
    /// captured key at exactly its original nesting level —
    /// <c>textOutput.storeWordTimestamps</c> comes back under <c>textOutput</c>,
    /// never at the root — with no manual path arithmetic.
    /// </summary>
    /// <remarks>
    /// A captured key that has since become a real property is DROPPED, so a live
    /// value can never be shadowed by a stale one (and so the serializer cannot hit
    /// a duplicate-key conflict).
    /// </remarks>
    private static void MergeUnknownSettings(UniversalSettings universal, string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored)) return;

        try
        {
            if (JsonNode.Parse(stored) is not JsonObject blob) return;

            foreach (var entry in blob)
            {
                if (entry.Value is null) continue;

                if (!SettingsSections.Contains(entry.Key))
                {
                    // A whole unknown section.
                    Assign(universal.Additional ??= [], typeof(UniversalSettings),
                        entry.Key, entry.Value);
                    continue;
                }

                if (entry.Value is not JsonObject section) continue;
                foreach (var keyed in section)
                {
                    if (keyed.Value is null) continue;
                    switch (entry.Key)
                    {
                        case "general":
                            Assign((universal.General ??= new()).Additional ??= [],
                                typeof(UniversalGeneralSettings), keyed.Key, keyed.Value);
                            break;
                        case "textOutput":
                            Assign((universal.TextOutput ??= new()).Additional ??= [],
                                typeof(UniversalTextOutputSettings), keyed.Key, keyed.Value);
                            break;
                        case "storage":
                            Assign((universal.Storage ??= new()).Additional ??= [],
                                typeof(UniversalStorageSettings), keyed.Key, keyed.Value);
                            break;
                        case "streaming":
                            // Retired with streaming mode: a blob preserved by an
                            // older build is not re-emitted.
                            break;
                        case "advanced":
                            Assign((universal.Advanced ??= new()).Additional ??= [],
                                typeof(UniversalAdvancedSettings), keyed.Key, keyed.Value);
                            break;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            // Preserved bookkeeping must never be able to break an export.
            LoggingService.Warn(
                $"UniversalBackupMapper: could not re-attach preserved settings keys: {ex.Message}");
        }

        static void Assign(
            Dictionary<string, JsonElement> target, Type declaring, string key, JsonNode value)
        {
            if (DeclaredJsonNames(declaring).Contains(key)) return;
            target[key] = JsonSerializer.Deserialize<JsonElement>(value.ToJsonString());
        }
    }

    private static readonly Dictionary<Type, HashSet<string>> DeclaredJsonNameCache = [];

    /// <summary>
    /// The <c>[JsonPropertyName]</c> values declared on <paramref name="type"/>.
    /// Read by reflection rather than listed by hand so it cannot drift from the
    /// DTO.
    /// </summary>
    private static HashSet<string> DeclaredJsonNames(Type type)
    {
        lock (DeclaredJsonNameCache)
        {
            if (DeclaredJsonNameCache.TryGetValue(type, out var cached)) return cached;

            var names = type.GetProperties()
                .Select(p => p.GetCustomAttributes(
                    typeof(System.Text.Json.Serialization.JsonPropertyNameAttribute), false)
                    .Cast<System.Text.Json.Serialization.JsonPropertyNameAttribute>()
                    .FirstOrDefault()?.Name)
                .Where(name => name != null)
                .Select(name => name!)
                .ToHashSet(StringComparer.Ordinal);

            DeclaredJsonNameCache[type] = names;
            return names;
        }
    }

    /// <summary>
    /// Maps a Windows Mode entity to a universal mode.
    /// Windows-only fields are packed into platformExtensions.windows.
    /// </summary>
    public static UniversalMode MapMode(Mode mode)
    {
        // The portable routing fields follow ProviderType, not the stored legacy
        // columns (#1477). The mode editor used to leave Model = "cloud" and
        // CloudProvider = "hyperwhisper" on a mode switched to On-device, and
        // macOS (model == "cloud") and Linux (cloudProvider != null) would restore
        // that mode as a HyperWhisper Cloud mode. The reverse holds too: a cloud
        // mode exports model "cloud" even when its stored Model is a stale local
        // id (an On-device mode switched back to Cloud before ApplyCloud, the
        // ARM64 ModeService migration, or a Local API POST with providerType
        // "cloud" and a non-"cloud" model). macOS stores the portable model
        // verbatim and routes anything but "cloud" to a local model; the cloud
        // model itself travels in cloudTranscriptionModel.
        var isCloud = LocalModeModel.IsCloud(mode);

        var universal = new UniversalMode
        {
            Id = mode.Id,
            Name = mode.Name,
            Preset = mode.Preset,
            Language = mode.Language,
            Model = isCloud ? LocalModeModel.CloudModel : LocalModeModel.PortableLocalModel(mode),
            IsDefault = mode.IsDefault,
            SortOrder = mode.SortOrder,
            Punctuation = mode.Punctuation,
            Capitalization = mode.Capitalization,
            ProfanityFilter = mode.ProfanityFilter,
            RemoveTrailingPeriod = mode.RemoveTrailingPeriod,
            EnglishSpelling = mode.EnglishSpelling,
            CloudProvider = isCloud ? mode.CloudProvider : null,
            CloudTranscriptionModel = isCloud ? mode.CloudTranscriptionModel : null,
            CloudTranscriptionDomain = mode.CloudTranscriptionDomain,
            PostProcessingMode = mode.PostProcessingMode,
            PostProcessingProvider = PostProcessingProviderExtensions.ToUniversalStorageValue(mode.PostProcessingProvider),
            LanguageModel = mode.LanguageModel,
            LocalPostProcessingModel = mode.LocalPostProcessingModel,
            UserSystemPrompt = mode.UserSystemPrompt,
            CustomInstructions = mode.CustomInstructions,
            GeminiCustomPrompt = mode.GeminiCustomPrompt,
            // mode.CloudAccuracyTier/CloudPostProcessingModel are non-null entity fields
            // (carry defaults), so these are effectively always present; the present-only
            // helper still guards the empty case rather than forcing the core default.
            CloudAccuracyTier = MigrateCloudAccuracyTierPresent(mode.CloudAccuracyTier),
            CloudPostProcessingModel = MigrateCloudPpModelPresent(mode.CloudPostProcessingModel)
        };

        // Pack Windows-only fields into platformExtensions.windows
        var winExt = new WindowsModeExtensions
        {
            ModelType = mode.ModelType,
            LocalEngine = mode.LocalEngine,
            LocalParakeetModel = mode.LocalParakeetModel,
            ProviderType = mode.ProviderType,
            CloudAccuracyTier = mode.CloudAccuracyTier,
            CloudPostProcessingModel = mode.CloudPostProcessingModel,
            LocalPostProcessingModel = mode.LocalPostProcessingModel,
            EnableScreenOCR = mode.EnableScreenOCR,
            CustomVocabulary = mode.CustomVocabulary,
            IsSystemProvided = mode.IsSystemProvided,
            CreatedDate = mode.CreatedDate,
            ModifiedDate = mode.ModifiedDate
        };

        var winJson = JsonSerializer.SerializeToElement(winExt, CamelCaseOptions);
        universal.PlatformExtensions = new Dictionary<string, JsonElement>
        {
            ["windows"] = winJson
        };

        // Re-attach any preserved foreign (non-Windows) per-mode slices captured on
        // a prior v2 import (H4) so e.g. a macOS mode's per-mode data survives a
        // Windows round-trip. Our own "windows" slice always wins.
        if (!string.IsNullOrWhiteSpace(mode.ForeignPlatformExtensions))
        {
            try
            {
                var foreign = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                    mode.ForeignPlatformExtensions);
                if (foreign != null)
                {
                    foreach (var kvp in foreign)
                    {
                        if (kvp.Key == "windows") continue;
                        universal.PlatformExtensions[kvp.Key] = kvp.Value;
                    }
                }
            }
            catch (Exception ex)
            {
                LoggingService.Warn(
                    $"UniversalBackupMapper: Failed to merge foreign platform extensions for '{mode.Name}': {ex.Message}");
            }
        }

        return universal;
    }

    /// <summary>
    /// Maps a Windows VocabularyItem to a universal vocabulary item (drops CreatedDate).
    /// </summary>
    public static UniversalVocabularyItem MapVocabularyItem(VocabularyItem item)
    {
        return new UniversalVocabularyItem
        {
            Id = item.Id,
            Word = item.Word,
            Replacement = item.Replacement,
            SortOrder = item.SortOrder,
            Source = item.Source
        };
    }

    /// <summary>
    /// Reads all API keys from ApiKeyService and maps to universal format.
    /// </summary>
    public static UniversalApiKeys MapApiKeys(ApiKeyService apiKeyService)
        => MapApiKeys(apiKeyService.GetApiKey, apiKeyService.GetApiKey);

    /// <summary>
    /// The export mapping itself, over two key readers rather than
    /// <see cref="ApiKeyService"/>.
    /// </summary>
    /// <remarks>
    /// internal (not private): test seam for HyperWhisper.SmokeTests via
    /// InternalsVisibleTo. ApiKeyService is a singleton over the Windows
    /// PasswordVault, so the only alternative way to pin this mapping is to write
    /// real credentials into the machine's credential store from a test.
    /// </remarks>
    internal static UniversalApiKeys MapApiKeys(
        Func<PostProcessingProvider, string?> readPostProcessingKey,
        Func<TranscriptionApiKeyType, string?> readTranscriptionKey)
    {
        return new UniversalApiKeys
        {
            OpenAI = readPostProcessingKey(PostProcessingProvider.OpenAI),
            Anthropic = readPostProcessingKey(PostProcessingProvider.Anthropic),
            Groq = readPostProcessingKey(PostProcessingProvider.Groq),
            Gemini = readPostProcessingKey(PostProcessingProvider.Gemini),
            Cerebras = readPostProcessingKey(PostProcessingProvider.Cerebras),
            // Fireworks removed — deprecated no-op backup field, never populated.
            Deepgram = readTranscriptionKey(TranscriptionApiKeyType.Deepgram),
            AssemblyAI = readTranscriptionKey(TranscriptionApiKeyType.AssemblyAI),
            ElevenLabs = readTranscriptionKey(TranscriptionApiKeyType.ElevenLabs),
            Mistral = readTranscriptionKey(TranscriptionApiKeyType.Mistral),
            Soniox = readTranscriptionKey(TranscriptionApiKeyType.Soniox),
            Grok = readPostProcessingKey(PostProcessingProvider.Grok),
            // Its OWN slot, not the legacy Gemini post-processing key above. The
            // two are different APIs behind the same "AIza" key shape, so leaving
            // this out restores a machine that looks configured for Google and has
            // no Gemini 3.5 Transcribe key at all.
            GeminiTranscribe = readTranscriptionKey(TranscriptionApiKeyType.GeminiTranscribe),
            Meta = readTranscriptionKey(TranscriptionApiKeyType.Meta)
        };
    }

    /// <summary>
    /// Builds the TOP-LEVEL <c>platformExtensions</c> map: this platform's own
    /// <c>"windows"</c> slice, plus every foreign slice preserved from the last
    /// import (<c>SettingsService.BackupForeignPlatformExtensions</c>).
    /// </summary>
    /// <remarks>
    /// Until #288 this returned <c>{"windows": …}</c> and nothing else, so a macOS
    /// or Linux top-level slice died on a Windows round-trip even though the
    /// per-mode slices survived. The rule is the same one <see cref="MapMode"/>
    /// already applies per mode: re-attach foreign slices, and OUR OWN SLICE
    /// ALWAYS WINS over a stale preserved copy.
    /// </remarks>
    public static Dictionary<string, JsonElement> BuildPlatformExtensions(SettingsService settings)
    {
        var result = new Dictionary<string, JsonElement>();

        // Foreign slices FIRST, so the "windows" assignment below overwrites any
        // stale preserved copy of our own slice rather than the other way round.
        if (!string.IsNullOrWhiteSpace(settings.BackupForeignPlatformExtensions))
        {
            try
            {
                var foreign = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                    settings.BackupForeignPlatformExtensions);
                if (foreign != null)
                {
                    foreach (var kvp in foreign)
                    {
                        if (kvp.Key == WindowsPlatformKey) continue;
                        result[kvp.Key] = kvp.Value;
                    }
                }
            }
            catch (Exception ex)
            {
                LoggingService.Warn(
                    $"UniversalBackupMapper: Failed to merge preserved top-level platform extensions: {ex.Message}");
            }
        }

        // Build Windows-specific settings
        var ptt = settings.PushToTalk;
        var keptInDays = settings.AutoDeleteTimeUnit == PortableRetentionUnit.Days;
        var winSettings = new WindowsSettingsExtensions
        {
            MinimizeToTray = settings.MinimizeToTray,
            HideFromClipboardHistory = settings.HideFromClipboardHistory,
            ThemeMode = (int)settings.ThemeMode,
            AutoDeleteEnabled = settings.AutoDeleteEnabled,
            AutoDeleteDaysOld = settings.AutoDeleteDaysOld,
            AutoDeleteTimeUnit = keptInDays ? null : AutoDeletePlan.Stored(settings.AutoDeleteTimeUnit),
            AutoDeleteValue = keptInDays ? null : settings.AutoDeleteValue,
            ParakeetEnabled = settings.ParakeetEnabled,
            UnloadIdleModels = settings.UnloadIdleModels,
            KeepMicrophoneWarm = settings.KeepMicrophoneWarm,
            MediaControlMode = settings.MediaControlMode,
            ToggleShortcut = settings.ToggleShortcut.ToPersistedString(),
            CancelShortcut = settings.CancelShortcut.ToPersistedString(),
            ChangeModeShortcut = settings.ChangeModeShortcut.ToPersistedString(),
            PushToTalk = new WindowsPushToTalkSettings(
                ptt.Mode.ToString(), ptt.Modifier, ptt.CustomShortcut?.ToPersistedString(), ptt.DoublePressLock),
            AutoIncreaseMicVolume = settings.AutoIncreaseMicVolume,
            AutocapitalizeInsert = settings.AutocapitalizeInsert,
            CustomEndpoints = settings.CustomEndpoints
        };

        var settingsJson = JsonSerializer.SerializeToElement(winSettings, CamelCaseOptions);
        var windowsObj = new Dictionary<string, JsonElement>
        {
            ["settings"] = settingsJson
        };
        result[WindowsPlatformKey] = JsonSerializer.SerializeToElement(windowsObj);

        return result;
    }

    /// <summary>This platform's own top-level <c>platformExtensions</c> key.</summary>
    private const string WindowsPlatformKey = "windows";

    /// <summary>
    /// Captures every NON-<c>"windows"</c> top-level <c>platformExtensions</c> slice
    /// of an imported backup into
    /// <c>SettingsService.BackupForeignPlatformExtensions</c>, so
    /// <see cref="BuildPlatformExtensions"/> can re-emit it on the next export.
    /// Mirrors <see cref="MapToMode"/>'s per-mode capture.
    /// </summary>
    /// <remarks>
    /// REPLACE, not merge: the stored map describes the LAST IMPORTED file. Merging
    /// would resurrect a <c>macos</c> slice from an unrelated backup and re-publish
    /// it under a different user's export. An imported file with no foreign slice
    /// therefore CLEARS the store.
    /// </remarks>
    private static void CaptureForeignPlatformExtensions(
        Dictionary<string, JsonElement>? platformExtensions, SettingsService settings)
    {
        var foreign = new Dictionary<string, JsonElement>();
        if (platformExtensions != null)
        {
            foreach (var kvp in platformExtensions)
            {
                if (kvp.Key == WindowsPlatformKey) continue;
                foreign[kvp.Key] = kvp.Value;
            }
        }

        settings.BackupForeignPlatformExtensions =
            foreign.Count == 0 ? null : JsonSerializer.Serialize(foreign);
    }

    /// <summary>
    /// Captures the unknown TOP-LEVEL keys of an imported backup into
    /// <c>SettingsService.BackupUnknownRootKeys</c>, and re-emits them on export.
    /// <c>platformExtensions</c> is never among them — it is a declared property
    /// with its own store.
    /// </summary>
    public static void CaptureUnknownRootKeys(UniversalBackup backup, SettingsService settings)
    {
        var unknown = backup.Additional;
        settings.BackupUnknownRootKeys = unknown is null or { Count: 0 }
            ? null
            : JsonSerializer.Serialize(unknown);
    }

    /// <summary>Inverse of <see cref="CaptureUnknownRootKeys"/>, for the export site.</summary>
    public static Dictionary<string, JsonElement>? ReadUnknownRootKeys(SettingsService settings)
    {
        if (string.IsNullOrWhiteSpace(settings.BackupUnknownRootKeys)) return null;
        try
        {
            var stored = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                settings.BackupUnknownRootKeys);
            if (stored is null or { Count: 0 }) return null;

            // A key that has since become a declared property must not be re-emitted
            // from a stale capture.
            var declared = DeclaredJsonNames(typeof(UniversalBackup));
            var filtered = stored.Where(kvp => !declared.Contains(kvp.Key))
                .ToDictionary(kvp => kvp.Key, kvp => kvp.Value);
            return filtered.Count == 0 ? null : filtered;
        }
        catch (Exception ex)
        {
            LoggingService.Warn(
                $"UniversalBackupMapper: Failed to re-attach preserved top-level keys: {ex.Message}");
            return null;
        }
    }

    // =========================================================================
    // IMPORT: Universal → Windows
    // =========================================================================

    /// <summary>
    /// Applies universal settings to SettingsService (cross-platform settings only).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The universal→native RENAME is the shared core's job
    /// (<c>hw-backup mapping.rs: universal_to_windows_settings</c>), so this
    /// method reads a NATIVE-shaped, PascalCase blob. The setter chain itself
    /// cannot shrink and does not: <see cref="SettingsService"/> is a typed facade
    /// whose setters dirty-check, <c>Save()</c> under a lock and raise
    /// <c>SettingsChanged</c> (which re-registers global shortcuts). There is no
    /// Windows analogue of Linux's <c>PortableSettingsService.Replace</c>.
    /// </para>
    /// <para>
    /// The VALUE rewrites stay native too, and stay in the setters where they
    /// already were: <c>ClipboardRestoreDelaySeconds</c> is clamped to [1, 60].
    /// The core renames and regroups; it never interprets.
    /// </para>
    /// <para>
    /// Streaming mode was removed: an old backup's <c>settings.streaming</c> block
    /// still imports without error, and its keys are ignored.
    /// </para>
    /// </remarks>
    public static void ApplySettings(UniversalSettings universalSettings, SettingsService settings)
    {
        var native = BuildNativeSettings(universalSettings, settings);
        if (native is null) return;

        using var document = JsonDocument.Parse(native.ToJsonString());
        var n = document.RootElement;

        // general
        if (TryBool(n, "LaunchMinimized", out var launchMinimized)) settings.LaunchMinimized = launchMinimized;
        if (TryBool(n, "ShowRecordingWindow", out var showRecordingWindow)) settings.ShowRecordingWindow = showRecordingWindow;
        if (TryBool(n, "CheckForUpdatesAutomatically", out var checkForUpdates)) settings.CheckForUpdatesAutomatically = checkForUpdates;
        if (TryBool(n, "EnableErrorLogging", out var enableErrorLogging)) settings.EnableErrorLogging = enableErrorLogging;
        // Absent means the backup predates the setting — keep what the user has.
        if (TryBool(n, "ShareAnonymousSpeedData", out var shareSpeedData)) settings.ShareAnonymousSpeedData = shareSpeedData;
        if (TryBool(n, "EnableSoundEffects", out var enableSoundEffects)) settings.EnableSoundEffects = enableSoundEffects;

        // textOutput
        if (TryBool(n, "AutoPasteEnabled", out var autoPaste)) settings.AutoPasteEnabled = autoPaste;
        if (TryBool(n, "RemoveFillerWords", out var removeFillerWords)) settings.RemoveFillerWords = removeFillerWords;
        if (TryBool(n, "RestoreClipboardAfterPaste", out var restoreClipboard)) settings.RestoreClipboardAfterPaste = restoreClipboard;
        if (TryBool(n, "HideFromClipboardHistory", out var hideFromHistory)) settings.HideFromClipboardHistory = hideFromHistory;
        if (TryDouble(n, "ClipboardRestoreDelaySeconds", out var clipboardDelay)) settings.ClipboardRestoreDelaySeconds = clipboardDelay;
        if (TryBool(n, "AutocapitalizeInsert", out var autocapitalize)) settings.AutocapitalizeInsert = autocapitalize;

        // storage
        if (TryBool(n, "StoreAsM4A", out var storeAsM4A)) settings.StoreAsM4A = storeAsM4A;
        if (TryBool(n, "KeepAudioFiles", out var keepAudioFiles)) settings.KeepAudioFiles = keepAudioFiles;

        // advanced
        if (TryInt(n, "TypingSpeedWPM", out var typingSpeedWPM)) settings.TypingSpeedWPM = typingSpeedWPM;
        // The core has already dropped macOS's 300 / "no limit" sentinels and
        // clamped anything above 2 hours; the setter clamps again.
        if (TryInt(n, "MaxRecordingDuration", out var maxRecordingDuration))
            settings.MaxRecordingDurationSeconds = maxRecordingDuration;

        // Finally, preserve the settings keys this build has no property for, so a
        // re-export puts them back at their original path instead of dropping them.
        settings.BackupUnknownSettings = BuildUnknownSettings(universalSettings);
    }

    /// <summary>
    /// Converts <paramref name="universalSettings"/> to the native Windows shape in
    /// the shared core, then DEEP-MERGES the result over a baseline snapshot of the
    /// live settings, mirroring <c>BackupManager.swift</c>'s
    /// <c>currentSettingsBaseline()</c> → <c>deepMerged(over:)</c> → apply.
    /// Returns <c>null</c> when the core could not answer, which leaves every live
    /// setting untouched.
    /// </summary>
    /// <remarks>
    /// The merge is currently INERT by construction: the core is present-only, so
    /// every key it omits is filled from the baseline, and a baseline value written
    /// back through its own setter fails that setter's dirty-check and does nothing.
    /// It is wired anyway because it is the defence the day the core returns a COMPLETE
    /// native blob — at that point an absent backup key would otherwise arrive as a
    /// core default and clobber a live setting. <c>SmokeTests</c> asserts the
    /// no-op, so the wiring cannot rot unnoticed.
    /// </remarks>
    private static JsonObject? BuildNativeSettings(
        UniversalSettings universalSettings, SettingsService settings)
    {
        try
        {
            var baseline = JsonNode.Parse(settings.BuildBackupSettingsSnapshot())?.AsObject();
            if (baseline is null) return null;

            // WhenWritingNull means an explicit JSON null never reaches the core,
            // which is what makes null behave exactly like an absent key.
            var universalJson = JsonSerializer.Serialize(universalSettings, CamelCaseOptions);
            var fromCore = JsonNode.Parse(
                HyperwhisperCoreMethods.UniversalSettingsToWindowsSettingsJson(universalJson))?.AsObject();
            if (fromCore is null) return baseline;

            return DeepMerge(baseline, fromCore);
        }
        catch (Exception ex)
        {
            // A malformed settings block must not abort the whole restore.
            LoggingService.Warn($"UniversalBackupMapper: settings conversion failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// <paramref name="overlay"/> deep-merged over <paramref name="baseline"/>:
    /// overlay wins per key, nested objects merge recursively, and a key only in
    /// the baseline survives. Mirrors <c>BackupManager.swift</c>'s
    /// <c>deepMerged(over:)</c>. The blobs are flat today; the recursion is kept so
    /// the semantics stay right if a nested shape ever crosses.
    /// </summary>
    private static JsonObject DeepMerge(JsonObject baseline, JsonObject overlay)
    {
        var merged = baseline.DeepClone().AsObject();
        foreach (var entry in overlay)
        {
            if (entry.Value is JsonObject nestedOverlay
                && merged[entry.Key] is JsonObject nestedBaseline)
            {
                merged[entry.Key] = DeepMerge(nestedBaseline, nestedOverlay);
                continue;
            }
            merged[entry.Key] = entry.Value?.DeepClone();
        }
        return merged;
    }

    private static bool TryBool(JsonElement element, string name, out bool value)
    {
        value = false;
        if (!element.TryGetProperty(name, out var property)) return false;
        if (property.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
        value = property.GetBoolean();
        return true;
    }

    private static bool TryDouble(JsonElement element, string name, out double value)
    {
        value = 0;
        return element.TryGetProperty(name, out var property)
            && property.ValueKind == JsonValueKind.Number
            && property.TryGetDouble(out value);
    }

    private static bool TryInt(JsonElement element, string name, out int value)
    {
        value = 0;
        return element.TryGetProperty(name, out var property)
            && property.ValueKind == JsonValueKind.Number
            && property.TryGetInt32(out value);
    }

    /// <summary>
    /// Applies Windows-specific settings from platformExtensions.windows.settings,
    /// and preserves every OTHER platform's top-level slice for re-export.
    /// </summary>
    /// <returns>
    /// The backup's custom endpoints, NOT applied here: the caller passes them to
    /// <see cref="ApplyCustomEndpoints"/> once nothing later can fail the import.
    /// Null when the backup carries none.
    /// </returns>
    public static List<CustomPostProcessingEndpoint>? ApplyWindowsPlatformSettings(
        Dictionary<string, JsonElement>? platformExtensions,
        SettingsService settings)
    {
        // BEFORE the "windows" lookup, and unconditionally: a macOS or Linux backup
        // has no "windows" slice at all, and that is exactly the case whose foreign
        // slices must survive.
        CaptureForeignPlatformExtensions(platformExtensions, settings);

        if (platformExtensions == null) return null;
        if (!platformExtensions.TryGetValue(WindowsPlatformKey, out var windowsElement)) return null;

        try
        {
            if (windowsElement.TryGetProperty("settings", out var settingsElement))
            {
                var winSettings = JsonSerializer.Deserialize<WindowsSettingsExtensions>(
                    settingsElement.GetRawText(), CamelCaseOptions);

                if (winSettings == null) return null;

                if (winSettings.MinimizeToTray.HasValue) settings.MinimizeToTray = winSettings.MinimizeToTray.Value;
                if (winSettings.HideFromClipboardHistory.HasValue) settings.HideFromClipboardHistory = winSettings.HideFromClipboardHistory.Value;
                if (winSettings.ThemeMode.HasValue) settings.ThemeMode = (ThemeMode)winSettings.ThemeMode.Value;
                if (winSettings.AutoDeleteEnabled.HasValue) settings.AutoDeleteEnabled = winSettings.AutoDeleteEnabled.Value;
                if (AutoDeletePlan.FromBackup(winSettings.AutoDeleteDaysOld, winSettings.AutoDeleteTimeUnit, winSettings.AutoDeleteValue) is { } kept)
                    settings.SetAutoDeleteAfter(kept.Unit, kept.Value);
                if (winSettings.ParakeetEnabled.HasValue) settings.ParakeetEnabled = winSettings.ParakeetEnabled.Value;
                if (winSettings.UnloadIdleModels.HasValue) settings.UnloadIdleModels = winSettings.UnloadIdleModels.Value;
                if (winSettings.KeepMicrophoneWarm.HasValue) settings.KeepMicrophoneWarm = winSettings.KeepMicrophoneWarm.Value;
                if (!string.IsNullOrEmpty(winSettings.MediaControlMode)) settings.MediaControlMode = winSettings.MediaControlMode;

                // #2114: a backup shortcut that is a bare typing key or a single bare
                // modifier resets that role to its default, not to the current value.
                if (!string.IsNullOrEmpty(winSettings.ToggleShortcut))
                    settings.ToggleShortcut = SettingsService.SafeActionShortcut(
                        "Toggle", KeyboardShortcut.FromPersistedString(winSettings.ToggleShortcut), "backup");
                if (!string.IsNullOrEmpty(winSettings.CancelShortcut))
                    settings.CancelShortcut = SettingsService.SafeActionShortcut(
                        "Cancel", KeyboardShortcut.FromPersistedString(winSettings.CancelShortcut), "backup");
                if (!string.IsNullOrEmpty(winSettings.ChangeModeShortcut))
                    settings.ChangeModeShortcut = SettingsService.SafeActionShortcut(
                        "ChangeMode", KeyboardShortcut.FromPersistedString(winSettings.ChangeModeShortcut), "backup");
                if (winSettings.PushToTalk is { } ptt
                    && Enum.TryParse<PushToTalkMode>(ptt.Mode, ignoreCase: true, out var mode)
                    && Enum.IsDefined(mode))
                    settings.PushToTalk = SettingsService.NormalizeStoredPushToTalk(new PushToTalkSettings
                    {
                        Mode = mode,
                        Modifier = ptt.Modifier ?? "LeftAlt",
                        CustomShortcut = ptt.CustomShortcut == null ? null : KeyboardShortcut.FromPersistedString(ptt.CustomShortcut),
                        DoublePressLock = ptt.DoublePressLock
                    });
                // The six Streaming* keys of an older backup are ignored: streaming
                // mode was removed.

                if (winSettings.AutoIncreaseMicVolume.HasValue) settings.AutoIncreaseMicVolume = winSettings.AutoIncreaseMicVolume.Value;
                if (winSettings.AutocapitalizeInsert.HasValue) settings.AutocapitalizeInsert = winSettings.AutocapitalizeInsert.Value;
                return winSettings.CustomEndpoints;
            }
        }
        catch (Exception ex)
        {
            LoggingService.Warn($"UniversalBackupMapper: Failed to apply Windows platform settings: {ex.Message}");
        }

        return null;
    }

    /// <summary>
    /// Merges (or, with <paramref name="replaceExisting"/>, replaces) the custom endpoints.
    /// A stored API key belongs to the address the user saved it for, so it stays only when
    /// the endpoint is already here with that same address. Any other imported id, a new
    /// one included, has its stored key removed BEFORE the endpoint is written; when the
    /// key cannot be removed, the imported endpoint is not applied and the local one, if
    /// any, stays. When the list cannot be saved, the removed keys are put back, but only
    /// once settings.json is seen to hold the old list: a key is never on disk next to an
    /// address it was not saved for.
    /// </summary>
    internal static (int KeysRemoved, int NotApplied) ApplyCustomEndpoints(
        List<CustomPostProcessingEndpoint>? importedEndpoints,
        SettingsService settings,
        bool replaceExisting,
        ApiKeyService apiKeys)
    {
        if (importedEndpoints == null) return (0, 0);
        if (importedEndpoints.Count == 0 && !replaceExisting) return (0, 0);

        var existing = settings.CustomEndpoints;
        var imported = importedEndpoints.Where(e => e != null).ToList();
        var removedKeys = new Dictionary<Guid, string>();
        var refused = new HashSet<Guid>();

        foreach (var sameId in imported.GroupBy(e => e.Id))
        {
            var current = existing.FirstOrDefault(e => e.Id == sameId.Key);
            if (current != null && sameId.All(e =>
                    LlmPostProcessing.IsSameCustomEndpointAddress(current.EndpointURL, e.EndpointURL)))
                continue;

            var removed = apiKeys.RemoveCustomEndpointApiKey(sameId.Key);
            if (removed.IsFailure) refused.Add(sameId.Key);
            else if (removed.Value is { } key) removedKeys[sameId.Key] = key;
        }

        if (refused.Count > 0)
            LoggingService.Warn($"UniversalBackupMapper: {refused.Count} custom endpoint(s) not imported: the stored key could not be removed");

        var accepted = imported.Where(e => !refused.Contains(e.Id)).ToList();
        var saved = settings.SaveImportedCustomEndpoints(replaceExisting
            ? accepted.Concat(existing.Where(e => refused.Contains(e.Id))).ToList()
            : MergeCustomEndpoints(existing, accepted));
        if (saved == true) return (removedKeys.Count, refused.Count);

        var keysLost = saved == false
            ? removedKeys.Count(item => apiKeys.SetCustomEndpointApiKey(item.Key, item.Value).IsFailure)
            : removedKeys.Count;
        LoggingService.Warn($"UniversalBackupMapper: the custom endpoints were not imported: settings.json could not be written; {keysLost} removed key(s) not put back");
        return (keysLost, imported.Select(e => e.Id).Distinct().Count());
    }

    private static List<CustomPostProcessingEndpoint> MergeCustomEndpoints(
        List<CustomPostProcessingEndpoint> existingEndpoints,
        List<CustomPostProcessingEndpoint> importedEndpoints)
    {
        var mergedEndpoints = new List<CustomPostProcessingEndpoint>(existingEndpoints);
        var indexById = new Dictionary<Guid, int>();

        for (var i = 0; i < mergedEndpoints.Count; i++)
        {
            indexById[mergedEndpoints[i].Id] = i;
        }

        foreach (var importedEndpoint in importedEndpoints)
        {
            if (indexById.TryGetValue(importedEndpoint.Id, out var existingIndex))
            {
                mergedEndpoints[existingIndex] = importedEndpoint;
                continue;
            }

            indexById[importedEndpoint.Id] = mergedEndpoints.Count;
            mergedEndpoints.Add(importedEndpoint);
        }

        return mergedEndpoints;
    }

    private const string EnableScreenOcrKey = "enableScreenOCR";

    /// <summary>
    /// The FOREIGN per-mode slices, in lookup order, for a field every head writes
    /// under the same name in its own slice (today only <c>enableScreenOCR</c>).
    /// Windows reads its own slice first, then these: the remaining heads in the
    /// fixed order macos, windows, linux — the rule in <c>shared-backup/AGENTS.md</c>.
    /// </summary>
    private static readonly string[] ForeignModeSliceOrder = ["macos", "linux"];

    /// <summary>
    /// The first JSON Bool <paramref name="key"/> found in a foreign per-mode slice,
    /// in <see cref="ForeignModeSliceOrder"/>; <c>null</c> when none carries it as a
    /// Bool. Mirrors macOS <c>UniversalModeDTO.platformExtensionBool</c>.
    /// </summary>
    internal static bool? ForeignModeExtensionBool(
        Dictionary<string, JsonElement>? platformExtensions, string key)
    {
        if (platformExtensions == null) return null;
        foreach (var platform in ForeignModeSliceOrder)
        {
            if (!platformExtensions.TryGetValue(platform, out var slice)) continue;
            if (slice.ValueKind != JsonValueKind.Object) continue;
            if (!slice.TryGetProperty(key, out var value)) continue;
            if (value.ValueKind is JsonValueKind.True or JsonValueKind.False) return value.GetBoolean();
        }
        return null;
    }

    /// <summary>
    /// The other .NET head's per-mode slice (#1712). Linux writes the same per-mode
    /// fields as Windows under the same names and JSON types (<c>customVocabulary</c>,
    /// <c>localEngine</c>, <c>localParakeetModel</c>, <c>providerType</c>,
    /// <c>modelType</c>, <c>isSystemProvided</c>, <c>createdDate</c>,
    /// <c>modifiedDate</c>); macOS writes none of them.
    /// </summary>
    private const string PeerModeSlice = "linux";

    /// <summary>
    /// The <see cref="PeerModeSlice"/> slice read through the Windows shape, or
    /// <c>null</c> when the mode has none or it does not deserialize. Read when
    /// the mode has no readable <c>windows</c> slice (absent, or it does not
    /// deserialize, as <see cref="MapToMode"/> decides), or when it carries a newer
    /// <c>modifiedDate</c> than the readable own slice (<see cref="PeerSliceIsNewer"/>).
    /// Either way the winning slice is read WHOLE, never key by key: Windows omits a
    /// null field on export, so an absent key in the own slice means "none" and must
    /// not let a stale preserved Linux value back in.
    /// </summary>
    private static WindowsModeExtensions? ReadPeerModeExtensions(UniversalMode universal)
    {
        if (universal.PlatformExtensions == null ||
            !universal.PlatformExtensions.TryGetValue(PeerModeSlice, out var slice) ||
            slice.ValueKind != JsonValueKind.Object)
            return null;
        try
        {
            return JsonSerializer.Deserialize<WindowsModeExtensions>(slice.GetRawText(), CamelCaseOptions);
        }
        catch (Exception ex)
        {
            LoggingService.Warn($"UniversalBackupMapper: Failed to read the {PeerModeSlice} mode slice for '{universal.Name}': {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// True when the peer .NET slice carries a strictly newer <c>modifiedDate</c> than
    /// the own slice (#1716). A Windows → Linux (edit) → Windows trip brings the
    /// Linux edit back in the linux slice and the OLD values in the preserved
    /// windows slice; the newer one is the user's latest edit. A tie, or a missing
    /// date on either side, keeps the own slice, so an unedited trip restores the
    /// same values it did before.
    /// </summary>
    internal static bool PeerSliceIsNewer(WindowsModeExtensions own, WindowsModeExtensions? peer)
    {
        if (own.ModifiedDate is not { } ownDate || peer?.ModifiedDate is not { } peerDate) return false;
        return AsUtc(peerDate) > AsUtc(ownDate);
    }

    // A Windows export writes the EF value, which has no kind and is stored as UTC
    // (ModeService sets DateTime.UtcNow), so an unspecified kind is read as UTC.
    private static DateTime AsUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Local => value.ToUniversalTime(),
        DateTimeKind.Unspecified => DateTime.SpecifyKind(value, DateTimeKind.Utc),
        _ => value,
    };

    /// <summary>
    /// Maps a universal mode to a Windows Mode entity.
    /// Extracts platformExtensions.windows if present, otherwise applies defaults.
    /// </summary>
    public static Mode MapToMode(UniversalMode universal)
    {
        // Try to extract Windows-specific fields from platformExtensions
        WindowsModeExtensions? winExt = null;
        if (universal.PlatformExtensions != null &&
            universal.PlatformExtensions.TryGetValue("windows", out var windowsElement))
        {
            try
            {
                winExt = JsonSerializer.Deserialize<WindowsModeExtensions>(
                    windowsElement.GetRawText(), CamelCaseOptions);
            }
            catch (Exception ex)
            {
                LoggingService.Warn($"UniversalBackupMapper: Failed to deserialize Windows mode extensions for '{universal.Name}': {ex.Message}");
            }
        }

        // When the mode also carries a readable linux slice with a NEWER
        // modifiedDate, the mode was edited on Linux after this windows slice was
        // preserved there, so the linux slice is the record of the fields both
        // .NET heads share (#1716), and the top level is the record of the cloud
        // tier, cloud and local post-processing models, which Linux writes only
        // there (#1747).
        var peerExt = ReadPeerModeExtensions(universal);
        var peerIsNewer = winExt != null && PeerSliceIsNewer(winExt, peerExt);
        var normalized = NormalizeCloudRouting(universal, withoutOwnSlice: peerIsNewer);

        var mode = new Mode
        {
            Id = universal.Id,
            Name = normalized.Name,
            Preset = universal.Preset,
            Language = universal.Language,
            Model = universal.Model,
            IsDefault = universal.IsDefault,
            SortOrder = universal.SortOrder,
            Punctuation = universal.Punctuation,
            Capitalization = universal.Capitalization,
            ProfanityFilter = universal.ProfanityFilter,
            RemoveTrailingPeriod = universal.RemoveTrailingPeriod ?? false,
            EnglishSpelling = universal.EnglishSpelling,
            // The cloudProvider fold, the legacy model-alias resolution and the
            // cloudTranscriptionDomain gate all happen inside the shared core now.
            CloudProvider = normalized.CloudProvider,
            CloudTranscriptionModel = normalized.CloudTranscriptionModel,
            CloudTranscriptionDomain = normalized.CloudTranscriptionDomain,
            PostProcessingMode = universal.PostProcessingMode,
            PostProcessingProvider = PostProcessingProviderExtensions.NormalizeStorageValue(universal.PostProcessingProvider),
            LanguageModel = universal.LanguageModel,
            LocalPostProcessingModel = universal.LocalPostProcessingModel,
            UserSystemPrompt = universal.UserSystemPrompt,
            CustomInstructions = universal.CustomInstructions,
            GeminiCustomPrompt = universal.GeminiCustomPrompt,
            // The core already applied the full precedence chain, including the
            // platformExtensions.windows override (skipped when a newer linux slice
            // won, #1747). It returns the field ABSENT when
            // no source supplied one, so the Mode entity's own default applies here
            // rather than the core's (deepgramNova3 / grok:grok-4.3), which is not
            // what either .NET head ships.
            CloudAccuracyTier = normalized.CloudAccuracyTier ?? ModeDefaults.CloudAccuracyTier,
            CloudPostProcessingModel =
                normalized.CloudPostProcessingModel ?? ModeDefaults.CloudPostProcessingModel
        };

        if (winExt != null)
        {
            // Windows export — use stored values, or the newer linux slice's (above).
            var shared = peerIsNewer ? peerExt! : winExt;
            mode.ModelType = shared.ModelType;
            mode.LocalEngine = shared.LocalEngine ?? "whisper";
            mode.LocalParakeetModel = shared.LocalParakeetModel;
            // A slice with no providerType (an older or hand-edited Windows backup)
            // falls back to the same inference as a sliceless mode, as Linux
            // ParseMode does (#2041), rather than restoring ProviderType = null.
            mode.ProviderType = shared.ProviderType ?? InferProviderType(universal);
            // winExt.CloudAccuracyTier / .CloudPostProcessingModel are NOT read here:
            // the core already folded them in with the right precedence (a present
            // Windows-extension value wins over the universal one, an absent one keeps
            // whatever the universal section and the provider fold produced).
            // localPostProcessingModel likewise: the windows slice's value wins over
            // the top-level one, unless a newer linux slice won (#1747).
            if (!peerIsNewer)
                mode.LocalPostProcessingModel = winExt.LocalPostProcessingModel ?? mode.LocalPostProcessingModel;
            // Own slice first (an explicit true OR false wins), or the newer linux
            // slice; absent falls back to the foreign slices (#1498).
            mode.EnableScreenOCR = shared.EnableScreenOCR
                ?? winExt.EnableScreenOCR
                ?? ForeignModeExtensionBool(universal.PlatformExtensions, EnableScreenOcrKey)
                ?? false;
            mode.CustomVocabulary = shared.CustomVocabulary;
            mode.IsSystemProvided = shared.IsSystemProvided ?? false;
            mode.CreatedDate = shared.CreatedDate ?? DateTime.UtcNow;
            mode.ModifiedDate = shared.ModifiedDate ?? DateTime.UtcNow;
        }
        else
        {
            // macOS or Linux export. A Linux backup carries the same per-mode fields
            // in ITS slice (#1712); anything it lacks gets the defaults.
            mode.ModelType = peerExt?.ModelType ?? universal.Model;
            mode.LocalEngine = peerExt?.LocalEngine ?? "whisper";
            mode.LocalParakeetModel = peerExt?.LocalParakeetModel;
            // No slice says: a Cloud mode is `model == "cloud"` OR a set
            // cloudProvider. macOS may omit the provider on a HyperWhisper Cloud
            // mode, so the provider alone turned it into local Whisper (#1690).
            mode.ProviderType = peerExt?.ProviderType ?? InferProviderType(universal);
            // Tier / post-processing model already resolved by the core above.
            // A macOS or Linux backup carries screen OCR in ITS slice (#1498).
            mode.EnableScreenOCR =
                ForeignModeExtensionBool(universal.PlatformExtensions, EnableScreenOcrKey) ?? false;
            mode.CustomVocabulary = peerExt?.CustomVocabulary;
            mode.IsSystemProvided = peerExt?.IsSystemProvided ?? false;
            mode.CreatedDate = peerExt?.CreatedDate ?? DateTime.UtcNow;
            mode.ModifiedDate = peerExt?.ModifiedDate ?? DateTime.UtcNow;
        }

        // A restored Cloud mode with a blank provider stores HyperWhisper Cloud,
        // the meaning every head gives that blank (#1690, #1709), whichever
        // branch above set ProviderType.
        if (mode.ProviderType == "cloud" && string.IsNullOrWhiteSpace(mode.CloudProvider))
            mode.CloudProvider = global::HyperWhisper.SharedCore.SharedCoreBridge.EffectiveModeCloudProvider(mode.CloudProvider);

        // Preserve every NON-Windows per-mode platformExtensions slice (e.g. the
        // macos blob) verbatim so it survives a Windows round-trip (H4). Stored as
        // raw JSON on the entity; MapMode re-emits it on the next export.
        if (universal.PlatformExtensions != null)
        {
            var foreign = new Dictionary<string, JsonElement>();
            foreach (var kvp in universal.PlatformExtensions)
            {
                if (kvp.Key == "windows") continue;
                foreign[kvp.Key] = kvp.Value;
            }
            if (foreign.Count > 0)
            {
                mode.ForeignPlatformExtensions = JsonSerializer.Serialize(foreign);
            }
        }

        return mode;
    }

    /// <summary>
    /// The provider type of a mode whose winning slice does not say: a Cloud mode is
    /// <c>model == "cloud"</c> OR a set cloudProvider (#1690). Linux
    /// ApplicationBackupExport.ParseMode applies the same rule.
    /// </summary>
    private static string InferProviderType(UniversalMode universal) =>
        universal.Model == LocalModeModel.CloudModel
            || !string.IsNullOrWhiteSpace(universal.CloudProvider) ? "cloud" : "local";

    /// <summary>
    /// Maps a universal vocabulary item to a Windows VocabularyItem (adds CreatedDate).
    /// </summary>
    public static VocabularyItem MapToVocabularyItem(UniversalVocabularyItem universal)
    {
        return new VocabularyItem
        {
            Id = universal.Id,
            Word = universal.Word,
            Replacement = universal.Replacement,
            SortOrder = universal.SortOrder,
            Source = universal.Source,
            CreatedDate = DateTime.UtcNow
        };
    }

    /// <summary>
    /// Writes universal API keys to ApiKeyService (PasswordVault).
    /// Only writes non-blank keys (SetApiKey trims each one); a blank entry or a key
    /// that is not in the backup leaves the stored key alone.
    /// </summary>
    /// <returns>
    /// True when every key in the backup was stored; false when Credential Manager
    /// refused at least one (ApiKeyService has logged which setting) (#742).
    /// </returns>
    public static bool ApplyApiKeys(UniversalApiKeys apiKeys, ApiKeyService apiKeyService)
    {
        var failed = 0;
        ApplyApiKeys(
            apiKeys,
            (provider, value) => { if (apiKeyService.SetApiKey(provider, value).IsFailure) failed++; },
            (type, value) => { if (apiKeyService.SetApiKey(type, value).IsFailure) failed++; });
        return failed == 0;
    }

    /// <summary>
    /// The import mapping itself, over two key writers rather than
    /// <see cref="ApiKeyService"/>. Test seam — see the
    /// <see cref="MapApiKeys(Func{PostProcessingProvider, string}, Func{TranscriptionApiKeyType, string})"/>
    /// export half for why.
    /// </summary>
    internal static void ApplyApiKeys(
        UniversalApiKeys apiKeys,
        Action<PostProcessingProvider, string?> writePostProcessingKey,
        Action<TranscriptionApiKeyType, string?> writeTranscriptionKey)
    {
        if (!string.IsNullOrWhiteSpace(apiKeys.OpenAI)) writePostProcessingKey(PostProcessingProvider.OpenAI, apiKeys.OpenAI);
        if (!string.IsNullOrWhiteSpace(apiKeys.Anthropic)) writePostProcessingKey(PostProcessingProvider.Anthropic, apiKeys.Anthropic);
        if (!string.IsNullOrWhiteSpace(apiKeys.Groq)) writePostProcessingKey(PostProcessingProvider.Groq, apiKeys.Groq);
        if (!string.IsNullOrWhiteSpace(apiKeys.Gemini)) writePostProcessingKey(PostProcessingProvider.Gemini, apiKeys.Gemini);
        if (!string.IsNullOrWhiteSpace(apiKeys.Cerebras)) writePostProcessingKey(PostProcessingProvider.Cerebras, apiKeys.Cerebras);
        // Fireworks removed — deprecated no-op backup field, never applied on restore.
        if (!string.IsNullOrWhiteSpace(apiKeys.Deepgram)) writeTranscriptionKey(TranscriptionApiKeyType.Deepgram, apiKeys.Deepgram);
        if (!string.IsNullOrWhiteSpace(apiKeys.AssemblyAI)) writeTranscriptionKey(TranscriptionApiKeyType.AssemblyAI, apiKeys.AssemblyAI);
        if (!string.IsNullOrWhiteSpace(apiKeys.ElevenLabs)) writeTranscriptionKey(TranscriptionApiKeyType.ElevenLabs, apiKeys.ElevenLabs);
        if (!string.IsNullOrWhiteSpace(apiKeys.Mistral)) writeTranscriptionKey(TranscriptionApiKeyType.Mistral, apiKeys.Mistral);
        if (!string.IsNullOrWhiteSpace(apiKeys.Soniox)) writeTranscriptionKey(TranscriptionApiKeyType.Soniox, apiKeys.Soniox);
        if (!string.IsNullOrWhiteSpace(apiKeys.Grok)) writePostProcessingKey(PostProcessingProvider.Grok, apiKeys.Grok);

        // Own slot, not the legacy `gemini` post-processing key. The fallback
        // covers a backup written with the camelCase catalog spelling
        // (`geminiTranscribe`) instead of the squashed-lowercase apiKeys
        // convention: that lands in AdditionalKeys, and silently dropping it would
        // reproduce exactly the bug this field exists to fix.
        var geminiTranscribe = !string.IsNullOrWhiteSpace(apiKeys.GeminiTranscribe)
            ? apiKeys.GeminiTranscribe
            : ExtraApiKey(apiKeys, "geminiTranscribe");
        if (!string.IsNullOrWhiteSpace(geminiTranscribe))
            writeTranscriptionKey(TranscriptionApiKeyType.GeminiTranscribe, geminiTranscribe);
        if (!string.IsNullOrWhiteSpace(apiKeys.Meta))
            writeTranscriptionKey(TranscriptionApiKeyType.Meta, apiKeys.Meta);
    }

    /// <summary>
    /// A string value from <see cref="UniversalApiKeys.AdditionalKeys"/> — the
    /// JsonExtensionData bag that holds every provider key this build has no
    /// declared field for. Case-insensitive, and null for a non-string value.
    /// </summary>
    internal static string? ExtraApiKey(UniversalApiKeys apiKeys, string name)
    {
        if (apiKeys.AdditionalKeys == null) return null;

        foreach (var kvp in apiKeys.AdditionalKeys)
        {
            if (string.Equals(kvp.Key, name, StringComparison.OrdinalIgnoreCase) &&
                kvp.Value.ValueKind == JsonValueKind.String)
            {
                return kvp.Value.GetString();
            }
        }
        return null;
    }
}
