using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using HyperWhisper.Data.Entities;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.PortableApplication.ViewModels;
using HyperWhisper.SharedCore;
using Microsoft.EntityFrameworkCore;

namespace HyperWhisper.PortableApplication.Persistence;

public sealed partial class ApplicationBackupService
{
    public PlatformResult<BackupContents> Inspect(string json)
    {
        var parsed = ParseAndValidate(json);
        if (parsed.IsFailure)
            return PlatformResult<BackupContents>.Failure(parsed.Error!.Code, parsed.Error.Message);

        var backup = parsed.Value!;
        var modeContents = backup.Modes is null
            ? ImmutableArray<BackupModeContents>.Empty
            : backup.Modes
                .OrderBy(item => item.SortOrder).ThenBy(item => item.Name, StringComparer.Ordinal).ThenBy(item => item.Id)
                .Select(item => new BackupModeContents(item.Id, item.Name, item.IsDefault))
                .ToImmutableArray();
        return PlatformResult<BackupContents>.Success(new BackupContents(
            backup.SchemaVersion,
            backup.Platform,
            backup.ExportDate,
            backup.HasSettings,
            backup.HasModes,
            backup.HasVocabulary,
            backup.ContainsCredentials,
            backup.ContainsLicenseKey,
            modeContents,
            backup.Vocabulary?.Count ?? 0));
    }

    public async Task<PlatformResult<BackupMergePreview>> PreviewImportAsync(
        string json,
        BackupImportSelection selection,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selection);
        var parsed = ParseAndValidate(json);
        if (parsed.IsFailure)
            return PlatformResult<BackupMergePreview>.Failure(parsed.Error!.Code, parsed.Error.Message);

        await using var context = _database.CreateContext();
        var currentModes = await context.Modes.AsNoTracking().ToListAsync(cancellationToken);
        var currentVocabulary = await context.VocabularyItems.AsNoTracking().ToListAsync(cancellationToken);
        var calculation = CalculateMerge(parsed.Value!, selection, currentModes, currentVocabulary, allowMissingSelectedModes: true);
        return calculation.IsFailure
            ? PlatformResult<BackupMergePreview>.Failure(calculation.Error!.Code, calculation.Error.Message)
            : PlatformResult<BackupMergePreview>.Success(calculation.Value!.Preview);
    }

    public async Task<PlatformResult> ImportAsync(string json, CancellationToken cancellationToken = default)
    {
        var result = await ImportAsync(json, BackupImportSelection.All, cancellationToken);
        return result.IsSuccess
            ? PlatformResult.Success()
            : PlatformResult.Failure(result.Error!.Code, result.Error.Message);
    }

    public async Task<PlatformResult<BackupImportSummary>> ImportAsync(
        string json,
        BackupImportSelection selection,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selection);
        var parsed = ParseAndValidate(json);
        if (parsed.IsFailure)
            return PlatformResult<BackupImportSummary>.Failure(parsed.Error!.Code, parsed.Error.Message);

        var backup = parsed.Value!;
        // Asked before the transaction opens, so a "no" leaves modes, settings and keys as they were.
        if (selection.ImportCredentials && backup.Credentials.Count > 0 && _credentialStore is not null
            && (await _credentialStore.EnsureKeyFileConsentAsync()).Error is { } refused)
            return refused.Code == KeyFileConsent.RequiredCode
                ? PlatformResult<BackupImportSummary>.Failure("backup.key_file_choice_required",
                    "Nothing was imported. Untick API keys to import the rest, or try again and keep the keys in a file.")
                : PlatformResult<BackupImportSummary>.Failure(refused.Code, refused.Message);

        await using var context = _database.CreateContext();
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var currentModes = await context.Modes.OrderBy(item => item.SortOrder).ThenBy(item => item.Id).ToListAsync(cancellationToken);
        var currentVocabulary = await context.VocabularyItems.OrderBy(item => item.SortOrder).ThenBy(item => item.Word).ToListAsync(cancellationToken);
        var calculation = CalculateMerge(backup, selection, currentModes, currentVocabulary);
        if (calculation.IsFailure)
            return PlatformResult<BackupImportSummary>.Failure(calculation.Error!.Code, calculation.Error.Message);

        var merge = calculation.Value!;
        var previousSettings = _settings.Snapshot();
        var settingsWereSaved = false;
        CredentialRestoreState? credentialRestore = null;
        PortableCustomPostProcessingEndpoint[]? customEndpoints = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            ApplyModes(context, currentModes, merge.Modes, selection.ModeBehavior);
            ApplyVocabulary(context, currentVocabulary, merge.Vocabulary, selection.VocabularyConflictPolicy);
            await context.SaveChangesAsync(cancellationToken);

            // Platform extensions are preservation metadata, not credentials. Preserve
            // them even when the user chooses not to apply the settings section.
            if (backup.Root["platformExtensions"] is JsonObject extensions)
                _settings.Set("backup.platformExtensions", JsonSerializer.SerializeToElement(extensions, SerializerOptions));
            if (merge.Preview.WillImportSettings)
                customEndpoints = ApplySelectedSettings(backup.Root);

            if (backup.Root["platformExtensions"] is JsonObject || merge.Preview.WillImportSettings)
            {
                var saved = _settings.Save();
                if (saved.IsFailure)
                {
                    _settings.Replace(previousSettings);
                    _ = _settings.Save();
                    if (saved.Error!.Code == "private_file_write_failed")
                        return PlatformResult<BackupImportSummary>.Failure("backup.settings_write_failed",
                            "HyperWhisper cannot write to the settings folder. Check its permissions and try again.");
                    return PlatformResult<BackupImportSummary>.Failure(saved.Error.Code, saved.Error.Message);
                }
                settingsWereSaved = true;
            }

            if (selection.ImportCredentials && backup.Credentials.Count > 0)
            {
                var imported = ImportCredentials(backup.Credentials, cancellationToken);
                if (imported.IsFailure)
                {
                    RestoreSettings(previousSettings, settingsWereSaved);
                    return PlatformResult<BackupImportSummary>.Failure(imported.Error!.Code, imported.Error.Message);
                }
                credentialRestore = imported.Value!;
            }

            await transaction.CommitAsync(cancellationToken);
            credentialRestore?.Complete();
        }
        catch (Exception exception) when (exception is JsonException or FormatException or InvalidOperationException)
        {
            credentialRestore?.Rollback();
            RestoreSettings(previousSettings, settingsWereSaved);
            return PlatformResult<BackupImportSummary>.Failure(
                "backup.invalid_settings",
                "The universal backup contains invalid Linux settings.");
        }
        catch
        {
            credentialRestore?.Rollback();
            RestoreSettings(previousSettings, settingsWereSaved);
            throw;
        }

        // Last, once nothing can fail the import any more: this step can remove a stored
        // key, and a failed import must leave the endpoints and their keys as they were.
        var (keysRemoved, endpointsNotApplied) = ApplyCustomEndpoints(customEndpoints);
        var preview = merge.Preview;
        return PlatformResult<BackupImportSummary>.Success(new BackupImportSummary(
            preview.WillImportSettings,
            preview.ModesAdded,
            preview.ModesReplaced,
            preview.ModesRemoved,
            preview.VocabularyAdded,
            preview.VocabularyReplaced,
            preview.VocabularySkipped,
            preview.CredentialsToImport,
            keysRemoved,
            endpointsNotApplied));
    }

    private void RestoreSettings(IReadOnlyDictionary<string, JsonElement> previousSettings, bool saveToDisk)
    {
        _settings.Replace(previousSettings);
        if (saveToDisk) _ = _settings.Save();
    }

    /// <summary>
    /// Applies the backup's settings, except its custom endpoints: those are returned for
    /// <see cref="ApplyCustomEndpoints"/> (null when the backup carries none).
    /// </summary>
    private PortableCustomPostProcessingEndpoint[]? ApplySelectedSettings(JsonObject root)
    {
        PortableCustomPostProcessingEndpoint[]? importedEndpoints = null;
        if (root["platformExtensions"] is JsonObject extensions)
        {
            if (extensions["linux"]?["settings"] is JsonObject linuxSettings)
            {
                CopySetting<string>(linuxSettings, "language");
                CopySetting<string>(linuxSettings, "localWhisperBackend");
                CopySetting<bool>(linuxSettings, "allowLocalWhisperCpuFallback");
                CopySetting<string>(linuxSettings, "localLlmBackend");
                CopySetting<bool>(linuxSettings, "allowLocalLlmCpuFallback");
                CopySetting<bool>(linuxSettings, "localApiEnabled");
                CopyIntegerSetting(linuxSettings, "localApiPort");
                CopySetting<bool>(linuxSettings, "autostartEnabled");
                string[] shortcutKeys =
                [
                    "toggleShortcutModifiers", "toggleShortcutKey", "cancelShortcutModifiers", "cancelShortcutKey",
                    "changeModeShortcutModifiers", "changeModeShortcutKey", "pushToTalkMode", "pushToTalkModifier",
                    "pushToTalkShortcutModifiers", "pushToTalkShortcutKey",
                ];
                if (shortcutKeys.Any(linuxSettings.ContainsKey))
                {
                    foreach (var key in shortcutKeys) CopySetting<string>(linuxSettings, key);
                    if (SettingsViewModel.ValidateStoredShortcuts(_settings).IsFailure)
                        throw new InvalidOperationException("Invalid shortcuts in the backup.");
                }
                CopySetting<bool>(linuxSettings, "pushToTalkDoublePressLock");
                CopySetting<bool>(linuxSettings, "autoIncreaseMicVolume");
                CopySetting<bool>(linuxSettings, "keepMicrophoneWarm");
                CopySetting<string>(linuxSettings, "audioEnvironmentPolicy");
                CopySetting<bool>(linuxSettings, "autoDeleteEnabled");
                CopyIntegerSetting(linuxSettings, "autoDeleteDaysOld");
                if (linuxSettings["enableVoiceActivityTrimming"] is { } vad)
                    _settings.Set("audio.enableVoiceActivityTrimming", vad.GetValue<bool>());
                CopySetting<string>(linuxSettings, "themeMode");
                CopySetting<bool>(linuxSettings, "minimizeToTray");
                CopySetting<double>(linuxSettings, "soundEffectsVolume");
                if (linuxSettings["customEndpoints"] is { } customEndpoints)
                    importedEndpoints = (customEndpoints.Deserialize<PortableCustomPostProcessingEndpoint[]>(SerializerOptions) ?? [])
                        .Where(item => item is not null).ToArray();
            }
            else if (extensions["windows"]?["settings"]?["customEndpoints"] is { } windowsCustomEndpoints)
            {
                importedEndpoints = (windowsCustomEndpoints.Deserialize<PortableCustomPostProcessingEndpoint[]>(SerializerOptions) ?? [])
                    .Where(item => item is not null).ToArray();
            }
            if (extensions["linux"]?["settings"]?["soundEffectsVolume"] is null
                && extensions["macos"]?["settings"]?["audio"]?["soundEffectsVolume"] is { } macVolume)
                _settings.Set("soundEffectsVolume", Math.Clamp(macVolume.GetValue<double>(), 0, 1));
        }
        if (root["settings"] is JsonObject sharedSettings) ApplySharedSettings(sharedSettings);
        return importedEndpoints;
    }

    /// <summary>
    /// Replaces the custom endpoints with the backup's. A stored API key belongs to the
    /// address the user saved it for, so it stays only when the endpoint is already here
    /// with that same address. Any other imported id, a new one included, has its stored
    /// key removed BEFORE the endpoint is written; when the key cannot be removed, the
    /// imported endpoint is not applied and the local one, if any, stays. When the list
    /// cannot be saved, the removed keys are put back, but only once settings.json is seen
    /// to hold the old list: a key is never on disk next to an address it was not saved for.
    /// </summary>
    private (int KeysRemoved, int NotApplied) ApplyCustomEndpoints(PortableCustomPostProcessingEndpoint[]? imported)
    {
        if (imported is null) return (0, 0);
        var local = ReadCustomEndpoints();
        var removedKeys = new Dictionary<Guid, byte[]>();
        var refused = new HashSet<Guid>();
        try
        {
            foreach (var sameId in imported.GroupBy(item => item.Id))
            {
                var current = local.FirstOrDefault(item => item.Id == sameId.Key);
                if (current is not null && sameId.All(item =>
                        LlmPostProcessing.IsSameCustomEndpointAddress(current.EndpointUrl, item.EndpointUrl)))
                    continue;
                if (!TryRemoveCustomEndpointKey(sameId.Key, out var key)) refused.Add(sameId.Key);
                else if (key is not null) removedKeys[sameId.Key] = key;
            }

            var accepted = imported.Where(item => !refused.Contains(item.Id))
                .Concat(local.Where(item => refused.Contains(item.Id))).ToArray();
            _settings.Set("customEndpoints", accepted);
            if (_settings.Save().IsSuccess) return (removedKeys.Count, refused.Count);

            // A failed save can still have replaced the file, so the file decides.
            var onDisk = _settings.ReadSaved<PortableCustomPostProcessingEndpoint[]>("customEndpoints");
            if (onDisk.IsSuccess && (onDisk.Value ?? []).SequenceEqual(accepted))
                return (removedKeys.Count, refused.Count);
            _settings.Set("customEndpoints", local);
            var keysLost = removedKeys.Count;
            if (onDisk.IsSuccess && (onDisk.Value ?? []).Where(item => item is not null).SequenceEqual(local))
                keysLost = removedKeys.Count(item => _credentialStore!.Write(
                    CredentialResource, CustomEndpointAccount(item.Key), item.Value).IsFailure);
            return (keysLost, imported.Select(item => item.Id).Distinct().Count());
        }
        finally
        {
            foreach (var key in removedKeys.Values) CryptographicOperations.ZeroMemory(key);
        }
    }

    private PortableCustomPostProcessingEndpoint[] ReadCustomEndpoints()
    {
        try
        {
            return (_settings.Get<PortableCustomPostProcessingEndpoint[]>("customEndpoints", []) ?? [])
                .Where(item => item is not null).ToArray();
        }
        catch (JsonException) { return []; }
    }

    private static string CustomEndpointAccount(Guid id) => $"CustomEndpoint_{id:D}";

    /// <summary>
    /// False when a key may still be stored. Otherwise none is, and <paramref name="removed"/>
    /// is the one that was (null when there was none); the caller zeroes it.
    /// </summary>
    private bool TryRemoveCustomEndpointKey(Guid id, out byte[]? removed)
    {
        removed = null;
        if (_credentialStore is not { } store) return false;
        var account = CustomEndpointAccount(id);
        var stored = store.Read(CredentialResource, account);
        if (stored.IsFailure) return false;
        if (stored.Value is not { } secret) return true;
        if (store.Delete(CredentialResource, account).IsFailure)
        {
            CryptographicOperations.ZeroMemory(secret);
            return false;
        }
        removed = secret;
        return true;
    }

    private static void ApplyModes(
        DbContext context,
        List<Mode> current,
        IReadOnlyList<Mode> imported,
        BackupModeImportBehavior behavior)
    {
        if (imported.Count == 0) return;
        if (behavior == BackupModeImportBehavior.ReplaceAll)
        {
            context.RemoveRange(current);
            context.AddRange(imported);
            // A backup written on another machine carries whatever `isDefault`
            // that machine held — two rows, or none. Replacing the whole set
            // used to import that state verbatim (issue #536).
            DefaultModePolicy.Apply(imported.OrderBy(item => item.SortOrder).ToList());
            return;
        }

        foreach (var importedMode in imported)
        {
            var existing = current.SingleOrDefault(item => item.Id == importedMode.Id);
            if (existing is null)
            {
                context.Add(importedMode);
                current.Add(importedMode);
            }
            else
            {
                context.Entry(existing).CurrentValues.SetValues(importedMode);
            }
        }
        // An imported default wins over the local one; otherwise the local set
        // keeps — or is given — its own. Which mode that is comes from the
        // shared core (issue #536), so a backup restored on Linux, Windows and
        // macOS lands on the same default rather than on three tie-breaks that
        // happened to be written separately.
        var preferred = imported.Where(item => item.IsDefault)
            .OrderBy(item => item.SortOrder)
            .Select(item => (Guid?)item.Id)
            .FirstOrDefault();
        DefaultModePolicy.Apply(
            current.OrderBy(item => item.SortOrder).ToList(),
            preferred);
    }

    private static void ApplyVocabulary(
        DbContext context,
        List<VocabularyItem> current,
        IReadOnlyList<VocabularyItem> imported,
        VocabularyConflictPolicy policy)
    {
        foreach (var item in imported.OrderBy(item => item.SortOrder).ThenBy(item => item.Word, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.Id))
        {
            var existing = current.FirstOrDefault(candidate => string.Equals(candidate.Word.Trim(), item.Word, StringComparison.OrdinalIgnoreCase));
            if (existing is null)
            {
                // A word renamed since the export keeps its row id (UpsertAsync matches by id), so
                // the backup's old spelling can carry an id that is already a row. Re-adding that id
                // threw an EF identity conflict and rolled back the whole import (#2929). The old
                // word comes back as a new row with a fresh id, as Windows inserts every new word;
                // the renamed row is left as the user edited it.
                if (current.Any(candidate => candidate.Id == item.Id)) item.Id = Guid.NewGuid();
                context.Add(item);
                current.Add(item);
            }
            else if (policy == VocabularyConflictPolicy.Replace)
            {
                existing.Word = item.Word.Trim();
                existing.Replacement = item.Replacement;
                existing.SortOrder = item.SortOrder;
                existing.Source = item.Source;
            }
        }
    }

    private static PlatformResult<MergeCalculation> CalculateMerge(
        ParsedBackup backup,
        BackupImportSelection selection,
        IReadOnlyList<Mode> currentModes,
        IReadOnlyList<VocabularyItem> currentVocabulary,
        bool allowMissingSelectedModes = false)
    {
        if (selection.ModeBehavior == BackupModeImportBehavior.ReplaceAll && selection.SelectedModeIds is not null)
            return PlatformResult<MergeCalculation>.Failure("backup.invalid_selection", "Selected mode IDs require merge-selected mode behavior.");
        if (selection.ModeBehavior == BackupModeImportBehavior.MergeSelected && selection.SelectedModeIds is null)
            return PlatformResult<MergeCalculation>.Failure("backup.invalid_selection", "Merge-selected mode behavior requires an explicit mode ID selection.");

        IReadOnlyList<Mode> modes = [];
        var missing = ImmutableArray<Guid>.Empty;
        if (selection.ImportModes && backup.Modes is not null)
        {
            if (selection.ModeBehavior == BackupModeImportBehavior.ReplaceAll)
            {
                if (backup.Modes.Count == 0)
                    return PlatformResult<MergeCalculation>.Failure("backup.no_modes", "Replacing modes requires at least one mode in the backup.");
                modes = backup.Modes;
            }
            else
            {
                var selected = selection.SelectedModeIds!;
                modes = backup.Modes.Where(item => selected.Contains(item.Id)).ToList();
                missing = selected.Except(backup.Modes.Select(item => item.Id)).Order().ToImmutableArray();
                if (missing.Length != 0 && !allowMissingSelectedModes)
                    return PlatformResult<MergeCalculation>.Failure("backup.selected_modes_missing", "One or more selected modes are not present in the backup.");
                var untouchedNames = currentModes.Where(item => !selected.Contains(item.Id)).Select(item => item.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (modes.Any(item => untouchedNames.Contains(item.Name)))
                    return PlatformResult<MergeCalculation>.Failure("backup.mode_name_conflict", "A selected mode conflicts with an existing mode name.");
            }
        }

        IReadOnlyList<VocabularyItem> vocabulary = selection.ImportVocabulary && backup.Vocabulary is not null
            ? backup.Vocabulary
            : [];
        var currentModeIds = currentModes.Select(item => item.Id).ToHashSet();
        var importedModeIds = modes.Select(item => item.Id).ToHashSet();
        // Trimmed on both sides like ApplyVocabulary (#2930): the incoming word was trimmed by
        // ParseVocabulary, and a row saved before the repository trimmed may still carry a space.
        var existingWords = currentVocabulary.Select(item => item.Word.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var vocabularyConflicts = vocabulary.Count(item => existingWords.Contains(item.Word));
        var preview = new BackupMergePreview(
            selection.ImportSettings && backup.HasSettings,
            modes.Count(item => !currentModeIds.Contains(item.Id)),
            modes.Count(item => currentModeIds.Contains(item.Id)),
            selection.ImportModes && backup.HasModes && selection.ModeBehavior == BackupModeImportBehavior.ReplaceAll
                ? currentModes.Count(item => !importedModeIds.Contains(item.Id))
                : 0,
            vocabulary.Count - vocabularyConflicts,
            selection.VocabularyConflictPolicy == VocabularyConflictPolicy.Replace ? vocabularyConflicts : 0,
            selection.VocabularyConflictPolicy == VocabularyConflictPolicy.Skip ? vocabularyConflicts : 0,
            missing,
            selection.ImportCredentials ? backup.Credentials.Count : 0);
        return PlatformResult<MergeCalculation>.Success(new MergeCalculation(preview, modes, vocabulary));
    }

    // #2115: schemaVersion is read by value, so `2.0` is 2 the way the shared core reads it.
    // A missing key reads as 0; `2.5`, `"2"` or any non-number is not an integer.
    private static bool TryReadSchemaVersion(JsonNode? node, out int schemaVersion)
    {
        schemaVersion = 0;
        return node is null || TryReadIntegralInt32(node, out schemaVersion);
    }

    /// <summary>
    /// Reads a JSON number whose value is a whole number (<c>2</c>, <c>2.0</c>, <c>2e0</c>) as an
    /// <see cref="int"/>, the way the shared core's <c>integral_i64</c> and the schema's
    /// <c>"type": "integer"</c> do (#2115). A fraction, a string or any other node is false.
    /// </summary>
    internal static bool TryReadIntegralInt32(JsonNode node, out int result)
    {
        result = 0;
        if (node is not JsonValue value || value.GetValueKind() != JsonValueKind.Number) return false;
        if (value.TryGetValue(out result)) return true;
        if (!value.TryGetValue(out double number)
            || Math.Floor(number) != number
            || number < int.MinValue || number > int.MaxValue) return false;
        result = (int)number;
        return true;
    }

    private static PlatformResult<ParsedBackup> ParseAndValidate(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return PlatformResult<ParsedBackup>.Failure("backup.invalid_json", "Backup JSON is required.");
        JsonObject? root;
        try { root = JsonNode.Parse(json) as JsonObject; }
        catch (JsonException) { return PlatformResult<ParsedBackup>.Failure("backup.invalid_json", "The application backup is not valid JSON."); }
        if (root is null) return PlatformResult<ParsedBackup>.Failure("backup.invalid_json", "The application backup must be a JSON object.");

        if (!TryReadSchemaVersion(root["schemaVersion"], out var schemaVersion))
            return PlatformResult<ParsedBackup>.Failure("backup.unsupported_version", "The application backup version must be an integer.");
        if (schemaVersion != 2)
            return PlatformResult<ParsedBackup>.Failure("backup.unsupported_version", "The application backup version is not supported.");
        var validation = SharedCoreBridge.ValidateBackup(json);
        if (validation.Count != 0)
            return PlatformResult<ParsedBackup>.Failure("backup.invalid", $"The universal backup failed validation at {validation[0].Path}.");

        try
        {
            List<Mode>? modes = null;
            if (root["modes"] is JsonArray modeNodes)
            {
                modes = modeNodes.Select(ParseMode).ToList();
                ValidateModes(modes);
                if (modes.Count > 0)
                {
                    if (!modes.Any(item => item.IsDefault)) modes[0].IsDefault = true;
                    var firstDefault = modes.Where(item => item.IsDefault).OrderBy(item => item.SortOrder).ThenBy(item => item.Id).First();
                    foreach (var mode in modes) mode.IsDefault = mode.Id == firstDefault.Id;
                }
            }
            List<VocabularyItem>? vocabulary = null;
            if (root["vocabulary"] is JsonArray vocabularyNodes)
            {
                var parsedVocabulary = vocabularyNodes.Select(ParseVocabulary).ToList();
                // A word longer than the cap froze the Linux page for minutes on every visit (#2390).
                // Refused, not truncated: an import never changes a word without saying so.
                var tooLong = parsedVocabulary.FindIndex(item => VocabularyWords.SplitLines(item.Word).Any(line => line.Length > VocabularyWords.MaxWordChars));
                if (tooLong >= 0)
                    return PlatformResult<ParsedBackup>.Failure("backup.invalid", $"The universal backup failed validation at vocabulary[{tooLong}].word.");
                vocabulary = VocabularyWords.PrepareBackupImport(parsedVocabulary);
                ValidateVocabulary(vocabulary);
            }
            var platform = root["platform"]!.GetValue<string>();
            var exportDate = DateTimeOffset.Parse(root["exportDate"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture);
            var credentials = ParseCredentials(root);
            if (credentials.IsFailure)
                return PlatformResult<ParsedBackup>.Failure(credentials.Error!.Code, credentials.Error.Message);
            return PlatformResult<ParsedBackup>.Success(new ParsedBackup(
                root,
                schemaVersion,
                platform,
                exportDate,
                root.ContainsKey("settings"),
                root.ContainsKey("modes"),
                root.ContainsKey("vocabulary"),
                root["apiKeys"] is JsonObject keys && keys.Count > 0,
                root["licenseKey"] is JsonValue license && !string.IsNullOrEmpty(license.GetValue<string?>()),
                modes,
                vocabulary,
                credentials.Value!));
        }
        catch (Exception exception) when (exception is JsonException or FormatException or InvalidOperationException or ArgumentException)
        {
            return PlatformResult<ParsedBackup>.Failure("backup.invalid_records", "The universal backup contains invalid or duplicate records.");
        }
    }

    private sealed record ParsedBackup(
        JsonObject Root,
        int SchemaVersion,
        string Platform,
        DateTimeOffset ExportDate,
        bool HasSettings,
        bool HasModes,
        bool HasVocabulary,
        bool ContainsCredentials,
        bool ContainsLicenseKey,
        List<Mode>? Modes,
        List<VocabularyItem>? Vocabulary,
        ImmutableDictionary<string, string> Credentials);

    private sealed record MergeCalculation(
        BackupMergePreview Preview,
        IReadOnlyList<Mode> Modes,
        IReadOnlyList<VocabularyItem> Vocabulary);
}
