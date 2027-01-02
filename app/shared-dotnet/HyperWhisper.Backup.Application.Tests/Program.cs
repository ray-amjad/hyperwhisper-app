using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HyperWhisper.Data.Entities;
using Microsoft.Data.Sqlite;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.PortableApplication.Persistence;
using HyperWhisper.PortableApplication.ViewModels;
using uniffi.hyperwhisper_core;

var root = Path.Combine(Path.GetTempPath(), "HyperWhisper.Backup.Application.Tests", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    var paths = new TestPaths(root);
    var files = new MemoryPrivateFileService();
    var settings = new PortableSettingsService(files, paths);
    Assert(settings.Load().IsSuccess, "settings did not initialize");
    settings.Set("language", "en");
    Assert(settings.Save().IsSuccess, "settings seed did not save");
    var database = new ApplicationDb(paths);
    await database.MigrateAsync();
    var modes = new ModeRepository(database);
    var first = new Mode { Id = Guid.NewGuid(), Name = "First", IsDefault = true, SortOrder = 0 };
    var second = new Mode { Id = Guid.NewGuid(), Name = "Second", SortOrder = 1 };
    await modes.UpsertAsync(first);
    await modes.UpsertAsync(second);
    var vocabulary = new VocabularyRepository(database);
    await vocabulary.AddAsync(new VocabularyItem { Id = Guid.NewGuid(), Word = "Alpha", Replacement = "old", SortOrder = 0 });
    var credentialStore = new MemoryCredentialStore();
    credentialStore.Seed("OpenAIApiKey", "openai-export-secret");
    credentialStore.Seed("AnthropicApiKey", "anthropic-export-secret");
    credentialStore.Seed("LicenseKey", "account-key-must-never-export");
    var service = new ApplicationBackupService(database, settings, credentialStore);
    await CheckUpdatePreferenceExportAsync(database, paths);
    var versionedExport = JsonNode.Parse(await new ApplicationBackupService(
        database, settings, credentialStore, appVersion: "9.9.9").ExportAsync())!.AsObject();
    Assert(versionedExport["appVersion"]!.GetValue<string>() == "9.9.9",
        "export did not stamp the app version it was given");
    await AssertThrowsAsync<ArgumentException>(
        () => Task.FromResult(new ApplicationBackupService(database, settings, appVersion: " ")),
        "a blank app version was accepted");

    var vocabularyOnly = await service.ExportAsync(new BackupExportSelection(
        IncludeSettings: false, IncludeModes: false, IncludeVocabulary: true));
    var vocabularyOnlyRoot = JsonNode.Parse(vocabularyOnly)!.AsObject();
    Assert(!vocabularyOnlyRoot.ContainsKey("settings") && !vocabularyOnlyRoot.ContainsKey("platformExtensions")
        && !vocabularyOnlyRoot.ContainsKey("modes")
        && vocabularyOnlyRoot.ContainsKey("vocabulary"), "selective export did not preserve section presence");
    Assert(!vocabularyOnlyRoot.ContainsKey("apiKeys") && !vocabularyOnlyRoot.ContainsKey("licenseKey"),
        "export leaked a credential or account/license field");
    var inspectedVocabulary = service.Inspect(vocabularyOnly);
    Assert(inspectedVocabulary.IsSuccess && inspectedVocabulary.Value is
        { HasSettings: false, HasModes: false, HasVocabulary: true, VocabularyCount: 1 },
        "inspection did not distinguish absent sections");
    var credentialExport = JsonNode.Parse(await service.ExportAsync(new BackupExportSelection(
        IncludeSettings: false, IncludeModes: false, IncludeVocabulary: false, IncludeCredentials: true)))!.AsObject();
    Assert(credentialExport["apiKeys"] is JsonObject exportedKeys
        && exportedKeys.Count == 2
        && exportedKeys["openai"]!.GetValue<string>() == "openai-export-secret"
        && exportedKeys["anthropic"]!.GetValue<string>() == "anthropic-export-secret"
        && !credentialExport.ContainsKey("licenseKey")
        && !credentialExport.ToJsonString().Contains("account-key-must-never-export", StringComparison.Ordinal),
        "explicit API-key export was incomplete or leaked an account/license key");
    var selectedExport = JsonNode.Parse(await service.ExportAsync(BackupExportSelection.SelectedModes([second.Id])))!.AsObject();
    Assert(selectedExport["modes"]!.AsArray() is [{ } selectedMode]
        && selectedMode["id"]!.GetValue<string>() == second.Id.ToString("D")
        && selectedMode["isDefault"]!.GetValue<bool>(),
        "selected-mode export did not explicitly produce a self-contained default mode");

    var full = JsonNode.Parse(await service.ExportAsync())!.AsObject();
    full["apiKeys"] = new JsonObject
    {
        ["openai"] = "openai-import-secret",
        ["anthropic"] = "anthropic-import-secret",
        ["groq"] = "groq-import-secret",
        ["unknown-future-provider"] = "must-be-ignored",
    };
    full["licenseKey"] = "must-not-import";
    full["platformExtensions"]!["windows"] = new JsonObject { ["futureWindows"] = 17 };
    full["platformExtensions"]!["linux"]!["settings"]!["language"] = "fr";
    full["platformExtensions"]!["linux"]!["settings"]!["themeMode"] = "dark";
    full["platformExtensions"]!["linux"]!["settings"]!["minimizeToTray"] = false;
    full["settings"]!["general"]!["launchMinimized"] = true;
    full["settings"]!["general"]!["showRecordingWindow"] = false;
    full["settings"]!["advanced"]!["typingSpeedWPM"] = 80;
    var fullModes = full["modes"]!.AsArray();
    fullModes[0]!["name"] = "Imported First";
    fullModes[0]!["platformExtensions"]!["macos"] = new JsonObject { ["futureMac"] = "keep" };
    var fullVocabulary = full["vocabulary"]!.AsArray();
    fullVocabulary[0]!["replacement"] = "new";
    fullVocabulary.Add(new JsonObject
    {
        ["id"] = Guid.NewGuid().ToString("D"), ["word"] = "Beta", ["replacement"] = "second",
        ["sortOrder"] = 1, ["source"] = "manual",
    });
    var importJson = full.ToJsonString();
    var inspection = service.Inspect(importJson);
    Assert(inspection.IsSuccess && inspection.Value is { ContainsCredentials: true, ContainsLicenseKey: true, HasModes: true },
        "inspection did not report sensitive input fields without importing them");

    var skipSelection = new BackupImportSelection(
        ImportSettings: false, ImportModes: false, ImportVocabulary: true,
        VocabularyConflictPolicy: VocabularyConflictPolicy.Skip);
    var skipPreview = await service.PreviewImportAsync(importJson, skipSelection);
    Assert(skipPreview.IsSuccess && skipPreview.Value is
        { WillImportSettings: false, VocabularyAdded: 1, VocabularySkipped: 1, VocabularyReplaced: 0 },
        "skip-conflict preview counts were wrong");
    var skipped = await service.ImportAsync(importJson, skipSelection);
    Assert(skipped.IsSuccess && skipped.Value is { VocabularyAdded: 1, VocabularySkipped: 1 },
        "skip-conflict summary counts were wrong");
    var afterSkip = await vocabulary.ListAsync();
    Assert(afterSkip.Single(item => item.Word == "Alpha").Replacement == "old" && afterSkip.Any(item => item.Word == "Beta"),
        "skip-conflict import changed the conflicting value or omitted the new value");
    Assert((await modes.ListAsync()).Any(item => item.Name == "First") && settings.Get<string>("language") == "en",
        "unselected sections were imported");
    Assert(credentialStore.Text("OpenAIApiKey") == "openai-export-secret"
        && credentialStore.Text("AnthropicApiKey") == "anthropic-export-secret"
        && !credentialStore.Contains("unknown-future-provider"),
        "credentials were imported without explicit selection");

    var credentialSelection = new BackupImportSelection(
        ImportSettings: false, ImportModes: false, ImportVocabulary: false, ImportCredentials: true);
    var credentialPreview = await service.PreviewImportAsync(importJson, credentialSelection);
    Assert(credentialPreview.IsSuccess && credentialPreview.Value!.CredentialsToImport == 3,
        "credential preview did not count only recognized non-empty API keys");
    var credentialImport = await service.ImportAsync(importJson, credentialSelection);
    Assert(credentialImport.IsSuccess && credentialImport.Value!.CredentialsImported == 3
        && credentialStore.Text("OpenAIApiKey") == "openai-import-secret"
        && credentialStore.Text("AnthropicApiKey") == "anthropic-import-secret"
        && credentialStore.Text("GroqApiKey") == "groq-import-secret"
        && credentialStore.Text("LicenseKey") == "account-key-must-never-export",
        "selected API keys were not imported directly into secure storage or an account key changed");

    credentialStore.Seed("AnthropicApiKey", "anthropic-before-failure");
    credentialStore.Seed("GroqApiKey", "groq-before-failure");
    credentialStore.FailWriteAccount = "GroqApiKey";
    var failedCredentialImport = await service.ImportAsync(importJson, credentialSelection);
    credentialStore.FailWriteAccount = null;
    Assert(failedCredentialImport.Error?.Code == "backup.credential_store_failed"
        && credentialStore.Text("AnthropicApiKey") == "anthropic-before-failure"
        && credentialStore.Text("GroqApiKey") == "groq-before-failure",
        "failed secure-store import did not roll back previously written API keys");

    // The Gemini 3.5 Transcribe key is a SEPARATE credential from the legacy
    // "gemini" post-processing key: same "AIza" shape, different API. Before
    // this was wired up, a user who held only the Transcribe key exported a
    // backup that restored a machine with the provider silently unconfigured —
    // and the legacy key restoring fine is exactly what masked it. The provider
    // id is squashed lowercase, matching the Windows [JsonPropertyName] and the
    // macOS member, so one file round-trips across all three platforms.
    var geminiStore = new MemoryCredentialStore();
    geminiStore.Seed("GeminiTranscribeApiKey", "aiza-transcribe-only-secret");
    var geminiService = new ApplicationBackupService(database, settings, geminiStore);
    var geminiExport = JsonNode.Parse(await geminiService.ExportAsync(new BackupExportSelection(
        IncludeSettings: false, IncludeModes: false, IncludeVocabulary: false, IncludeCredentials: true)))!.AsObject();
    Assert(geminiExport["apiKeys"] is JsonObject geminiKeys
        && geminiKeys.Count == 1
        && geminiKeys["geminitranscribe"]!.GetValue<string>() == "aiza-transcribe-only-secret"
        && !geminiKeys.ContainsKey("gemini"),
        "the Gemini 3.5 Transcribe key was not exported under its own provider id");
    var geminiRestore = new MemoryCredentialStore();
    var geminiImport = await new ApplicationBackupService(database, settings, geminiRestore)
        .ImportAsync(geminiExport.ToJsonString(), credentialSelection);
    Assert(geminiImport.IsSuccess && geminiImport.Value!.CredentialsImported == 1
        && geminiRestore.Text("GeminiTranscribeApiKey") == "aiza-transcribe-only-secret"
        && !geminiRestore.Contains("GeminiApiKey"),
        "the Gemini 3.5 Transcribe key did not survive a backup round trip");

    var metaStore = new MemoryCredentialStore();
    metaStore.Seed("MetaApiKey", "meta-export-secret");
    var metaExport = JsonNode.Parse(await new ApplicationBackupService(database, settings, metaStore)
        .ExportAsync(new BackupExportSelection(
            IncludeSettings: false, IncludeModes: false, IncludeVocabulary: false,
            IncludeCredentials: true)))!.AsObject();
    Assert(metaExport["apiKeys"] is JsonObject metaKeys
        && metaKeys.Count == 1
        && metaKeys["meta"]!.GetValue<string>() == "meta-export-secret",
        "the Meta key was not exported only after explicit credential opt-in");
    var metaRestore = new MemoryCredentialStore();
    var metaImport = await new ApplicationBackupService(database, settings, metaRestore)
        .ImportAsync(metaExport.ToJsonString(), credentialSelection);
    Assert(metaImport.IsSuccess && metaImport.Value!.CredentialsImported == 1
        && metaRestore.Text("MetaApiKey") == "meta-export-secret",
        "the Meta key did not survive a transactional secure-store round trip");

    // A Windows or macOS backup spells this id in camelCase. Before the id
    // charset accepted capitals, one such member failed the WHOLE restore —
    // modes, vocabulary and settings with it, not just the keys — while the
    // sibling platforms read the same file fine.
    var camelCaseExport = geminiExport.DeepClone().AsObject();
    camelCaseExport["apiKeys"] = new JsonObject { ["geminiTranscribe"] = "aiza-camel-case-secret" };
    Assert(camelCaseExport.ToJsonString().Contains("geminiTranscribe", StringComparison.Ordinal),
        "the camelCase fixture lost its capital letter before the assertion ran");
    Assert(new ApplicationBackupService(database, settings, new MemoryCredentialStore())
        .Inspect(camelCaseExport.ToJsonString()).Error is null,
        "a camelCase API-key provider id failed the whole restore");
    var camelCaseRestore = new MemoryCredentialStore();
    var camelCaseImport = await new ApplicationBackupService(database, settings, camelCaseRestore)
        .ImportAsync(camelCaseExport.ToJsonString(), credentialSelection);
    Assert(camelCaseImport.IsSuccess && camelCaseImport.Value!.CredentialsImported == 1
        && camelCaseRestore.Text("GeminiTranscribeApiKey") == "aiza-camel-case-secret",
        "a camelCase provider id did not fold onto its canonical account");

    // A key pasted with padding into another platform's backup is restored trimmed,
    // as the Linux key dialog and the Windows store save it (#2410), and an entry of
    // only whitespace leaves the stored key alone.
    var paddedExport = geminiExport.DeepClone().AsObject();
    paddedExport["apiKeys"] = new JsonObject { ["deepgram"] = "  deepgram-padded-secret \r\n", ["openai"] = " \t " };
    var paddedRestore = new MemoryCredentialStore();
    paddedRestore.Seed("OpenAIApiKey", "openai-kept-secret");
    var paddedImport = await new ApplicationBackupService(database, settings, paddedRestore)
        .ImportAsync(paddedExport.ToJsonString(), credentialSelection);
    Assert(paddedImport.IsSuccess && paddedImport.Value!.CredentialsImported == 1
        && paddedRestore.Text("DeepgramApiKey") == "deepgram-padded-secret"
        && paddedRestore.Text("OpenAIApiKey") == "openai-kept-secret",
        "a padded backup key was not restored trimmed, or a blank one replaced a stored key");

    var invalidProvider = full.DeepClone().AsObject();
    invalidProvider["apiKeys"] = new JsonObject { [new string('p', 65)] = "value" };
    Assert(service.Inspect(invalidProvider.ToJsonString()).Error?.Code == "backup.invalid_credentials",
        "an unbounded API-key provider identifier was accepted");
    invalidProvider["apiKeys"] = new JsonObject { ["Invalid Provider"] = "value" };
    Assert(service.Inspect(invalidProvider.ToJsonString()).Error?.Code == "backup.invalid_credentials",
        "an invalid API-key provider identifier was accepted");
    var oversizedCredential = full.DeepClone().AsObject();
    oversizedCredential["apiKeys"] = new JsonObject { ["openai"] = new string('s', 16 * 1024 + 1) };
    Assert(service.Inspect(oversizedCredential.ToJsonString()).Error?.Code == "backup.invalid_credentials",
        "an oversized API-key value was accepted");

    var replaceSelection = skipSelection with { VocabularyConflictPolicy = VocabularyConflictPolicy.Replace };
    var replaced = await service.ImportAsync(importJson, replaceSelection);
    Assert(replaced.IsSuccess && replaced.Value is { VocabularyAdded: 0, VocabularyReplaced: 2 },
        "replace-conflict summary counts were wrong");
    Assert((await vocabulary.ListAsync()).Single(item => item.Word == "Alpha").Replacement == "new",
        "replace-conflict policy did not deterministically replace the existing entry");

    var selectedModes = BackupImportSelection.SelectedModes([first.Id]);
    var modePreview = await service.PreviewImportAsync(importJson, selectedModes);
    Assert(modePreview.IsSuccess && modePreview.Value is { ModesAdded: 0, ModesReplaced: 1, ModesRemoved: 0 },
        "selected-mode preview counts were wrong");
    var selectedResult = await service.ImportAsync(importJson, selectedModes);
    Assert(selectedResult.IsSuccess, "selected-mode import failed");
    var afterSelected = await modes.ListAsync();
    Assert(afterSelected.Single(item => item.Id == first.Id).Name == "Imported First"
        && afterSelected.Single(item => item.Id == second.Id).Name == "Second",
        "selected-mode merge changed an unselected mode");

    var emptySelection = selectedModes with { SelectedModeIds = ImmutableHashSet<Guid>.Empty };
    Assert((await service.ImportAsync(importJson, emptySelection)).IsSuccess,
        "an explicit empty selected-mode set was not treated as a no-op");
    var missingSelection = selectedModes with { SelectedModeIds = ImmutableHashSet.Create(Guid.NewGuid()) };
    var missingPreview = await service.PreviewImportAsync(importJson, missingSelection);
    Assert(missingPreview.IsSuccess && missingPreview.Value!.MissingSelectedModeIds.Length == 1,
        "preview did not report a missing selected mode");
    Assert((await service.ImportAsync(importJson, missingSelection)).Error?.Code == "backup.selected_modes_missing",
        "a missing selected mode was silently ignored");

    var noModes = full.DeepClone().AsObject();
    noModes.Remove("modes");
    var beforeAbsentModes = (await modes.ListAsync()).Select(item => (item.Id, item.Name)).ToArray();
    Assert((await service.ImportAsync(noModes.ToJsonString(), BackupImportSelection.All)).IsSuccess,
        "backup with an absent modes section failed");
    Assert(settings.Get<string>("themeMode") == "dark" && !settings.Get("minimizeToTray", true)
        && settings.Get("general.launchMinimized", false) && !settings.Get("general.showRecordingWindow", true)
        && settings.Get("advanced.typingSpeedWPM", 0) == 80,
        "shell, overlay, tray, or typing-speed settings did not import through their canonical mappings");
    Assert(beforeAbsentModes.SequenceEqual((await modes.ListAsync()).Select(item => (item.Id, item.Name))),
        "an absent modes section modified the current mode library");

    var emptyModes = full.DeepClone().AsObject();
    emptyModes["modes"] = new JsonArray();
    Assert((await service.ImportAsync(emptyModes.ToJsonString(), BackupImportSelection.All)).Error?.Code == "backup.no_modes",
        "an explicitly empty replace-all modes section wiped or bypassed the mode invariant");

    // Issue #2390: a 200,000-character word froze the Linux Vocabulary page for minutes on every
    // visit. Import refuses it at its path and stores nothing; a word at the cap still imports.
    var vocabularyBeforeLongWord = (await vocabulary.ListAsync()).Select(item => item.Word).Order().ToList();
    var longWord = full.DeepClone().AsObject();
    longWord["vocabulary"] = new JsonArray(new JsonObject
    {
        ["id"] = Guid.NewGuid().ToString("D"), ["word"] = new string('w', 200_000), ["replacement"] = "r",
        ["sortOrder"] = 0, ["source"] = "manual",
    });
    var longWordInspect = service.Inspect(longWord.ToJsonString());
    Assert(longWordInspect.Error is { Code: "backup.invalid", Message: "The universal backup failed validation at vocabulary[0].word." },
        $"a 200,000-character vocabulary word was not refused at vocabulary[0].word: {longWordInspect.Error?.Code} {longWordInspect.Error?.Message}");
    Assert((await service.ImportAsync(longWord.ToJsonString(), BackupImportSelection.All)).Error?.Code == "backup.invalid",
        "a 200,000-character vocabulary word was imported");
    Assert(vocabularyBeforeLongWord.SequenceEqual((await vocabulary.ListAsync()).Select(item => item.Word).Order()),
        "a refused long-word import changed the vocabulary");
    longWord["vocabulary"]![0]!["word"] = "short\n" + new string('w', 1_001);
    Assert(service.Inspect(longWord.ToJsonString()).Error?.Code == "backup.invalid",
        "an over-long line inside a multi-line vocabulary word was not refused");
    longWord["vocabulary"]![0]!["word"] = new string('w', VocabularyWords.MaxWordChars);
    Assert(service.Inspect(longWord.ToJsonString()).IsSuccess, "a vocabulary word at the length cap was refused");

    foreach (var role in new[] { "toggle", "cancel", "changeMode", "pushToTalk" })
    {
        var unsafeBackup = full.DeepClone().AsObject();
        var linux = unsafeBackup["platformExtensions"]!["linux"]!["settings"]!;
        linux[role + "ShortcutModifiers"] = "None";
        linux[role + "ShortcutKey"] = "A";
        if (role == "pushToTalk") linux["pushToTalkMode"] = "CustomShortcut";
        var refused = await service.ImportAsync(unsafeBackup.ToJsonString(), BackupImportSelection.All);
        Assert(refused.Error?.Code == "backup.invalid_settings" && settings.Get<string>(role + "ShortcutKey") != "A",
            $"a backup installed a bare typing key for {role}");
    }

    var duplicateChord = full.DeepClone().AsObject();
    var chordSettings = duplicateChord["platformExtensions"]!["linux"]!["settings"]!;
    chordSettings["pushToTalkMode"] = "CustomShortcut";
    chordSettings["pushToTalkShortcutModifiers"] = chordSettings["toggleShortcutModifiers"]!.DeepClone();
    chordSettings["pushToTalkShortcutKey"] = chordSettings["toggleShortcutKey"]!.DeepClone();
    Assert((await service.ImportAsync(duplicateChord.ToJsonString(), BackupImportSelection.All)).Error?.Code == "backup.invalid_settings",
        "a backup assigned push-to-talk to the toggle chord");

    var rollback = full.DeepClone().AsObject();
    rollback["modes"]![0]!["name"] = "Must Roll Back";
    files.FailWrites = true;
    var failed = await service.ImportAsync(rollback.ToJsonString(), BackupImportSelection.All);
    files.FailWrites = false;
    Assert(failed.Error?.Code == "backup.settings_write_failed" && failed.Error.Message.Contains("settings folder"),
        "an unwritable settings folder exposed the private file error");
    Assert(failed.IsFailure && (await modes.ListAsync()).All(item => item.Name != "Must Roll Back")
        && settings.Get<string>("language") == "fr", "settings failure did not roll back DB and in-memory settings");

    using var cancelled = new CancellationTokenSource();
    cancelled.Cancel();
    await AssertThrowsAsync<OperationCanceledException>(
        () => service.ImportAsync(importJson, BackupImportSelection.All, cancelled.Token),
        "cancellation was swallowed");
    Assert((await modes.ListAsync()).All(item => item.Name != "Must Roll Back"), "cancellation mutated the database");

    var viewModelImportPath = Path.Combine(root, "view-model-import.json");
    await File.WriteAllTextAsync(viewModelImportPath, importJson);
    var backupViewModel = new BackupViewModel(service) { Path = viewModelImportPath };
    await backupViewModel.InspectAsync();
    Assert(backupViewModel.HasInspectedBackup && backupViewModel.Contents is
        { ContainsCredentials: true, ContainsLicenseKey: true }
        && backupViewModel.ContainsImportableCredentials && backupViewModel.ContainsUnsupportedSensitiveData
        && backupViewModel.SensitiveDataNotice.Contains("explicitly selected", StringComparison.Ordinal)
        && backupViewModel.SensitiveDataNotice.Contains("never imported", StringComparison.Ordinal),
        "view model did not distinguish importable API keys from unsupported account/license fields");
    Assert(backupViewModel.ImportModeSelections.Count == 2 && !backupViewModel.CanConfirmImport,
        "view model did not expose inspected modes or required a preview");
    backupViewModel.ImportSettings = false;
    backupViewModel.ImportModes = false;
    backupViewModel.SkipVocabularyConflicts = true;
    await backupViewModel.PreviewAsync();
    Assert(!backupViewModel.CanConfirmImport && backupViewModel.Preview is
        { WillImportSettings: false, ModesAdded: 0, ModesReplaced: 0, VocabularySkipped: 2 }
        && backupViewModel.PreviewSummary.Contains("skip 2", StringComparison.Ordinal),
        "view model preview did not reflect selected sections, conflict policy, or require confirmation");
    backupViewModel.ImportConfirmed = true;
    Assert(backupViewModel.CanConfirmImport, "explicit preview confirmation did not enable import");
    backupViewModel.ReplaceVocabularyConflicts = true;
    Assert(!backupViewModel.CanConfirmImport, "changing a selection did not invalidate stale confirmation");
    await backupViewModel.PreviewAsync();
    backupViewModel.ImportConfirmed = true;
    await File.WriteAllTextAsync(viewModelImportPath, "not the inspected backup");
    var importedEventRaised = false;
    backupViewModel.Imported += (_, _) => importedEventRaised = true;
    await backupViewModel.ImportAsync();
    Assert(importedEventRaised && !backupViewModel.CanConfirmImport
        && backupViewModel.OperationSummary.Contains("Imported settings: False", StringComparison.Ordinal),
        "confirmed import did not use the inspected/previewed snapshot or expose its summary");

    var viewModelExportPath = Path.Combine(root, "view-model-export.json");
    backupViewModel.Path = viewModelExportPath;
    backupViewModel.ExportSettings = false;
    backupViewModel.ExportModes = false;
    backupViewModel.ExportVocabulary = true;
    await backupViewModel.ExportAsync();
    var viewModelExport = JsonNode.Parse(await File.ReadAllTextAsync(viewModelExportPath))!.AsObject();
    Assert(!viewModelExport.ContainsKey("settings") && !viewModelExport.ContainsKey("modes")
        && viewModelExport.ContainsKey("vocabulary") && !viewModelExport.ContainsKey("apiKeys")
        && backupViewModel.OperationSummary.Contains("license", StringComparison.Ordinal),
        "view model export did not honor section selection or disclose sensitive-field exclusion");
    backupViewModel.ExportCredentials = true;
    await backupViewModel.ExportAsync();
    Assert(backupViewModel.Status.ErrorCode == "backup.plaintext_acknowledgement_required"
        && backupViewModel.PlaintextCredentialWarning.Contains("plaintext", StringComparison.Ordinal)
        && backupViewModel.PlaintextCredentialWarning.Contains("Anyone with the file", StringComparison.Ordinal),
        "view model exported API keys without a strong explicit plaintext warning acknowledgement");
    backupViewModel.PlaintextCredentialExportAcknowledged = true;
    await backupViewModel.ExportAsync();
    Assert(JsonNode.Parse(await File.ReadAllTextAsync(viewModelExportPath))!["apiKeys"] is JsonObject,
        "view model did not export explicitly acknowledged API keys");
    backupViewModel.Path = "relative.json";
    await backupViewModel.InspectAsync();
    Assert(backupViewModel.Status.ErrorCode == "backup.path_required", "view model path validation was not stable");
    backupViewModel.Path = viewModelImportPath;
    using var viewModelCancellation = new CancellationTokenSource();
    viewModelCancellation.Cancel();
    await backupViewModel.InspectAsync(viewModelCancellation.Token);
    Assert(backupViewModel.Status.ErrorCode == "backup.cancelled", "view model cancellation was not reported distinctly");

    var roundTrip = JsonNode.Parse(await service.ExportAsync())!.AsObject();
    Assert(roundTrip["platformExtensions"]!["windows"]!["futureWindows"]!.GetValue<int>() == 17
        && roundTrip["modes"]!.AsArray().Single(item => item!["id"]!.GetValue<string>() == first.Id.ToString("D"))!
            ["platformExtensions"]!["macos"]!["futureMac"]!.GetValue<string>() == "keep",
        "foreign platform extensions were not preserved across import/export");

    // --- Catalog v8: a backup written by a pre-v8 client -------------------
    //
    // A backup file is the one input that is arbitrarily old, and it bypasses the
    // one-shot EF migration entirely: that migration is already recorded as
    // applied by the time a restore runs, so whatever the file says is what lands
    // in the database. Every retired Chirp 3 spelling has to be canonicalised on
    // the way in — and the failure is silent, because an unmigrated id resolves
    // to Deepgram at read time with no error.
    //
    // Since #288 the canonicalisation happens inside the shared core, on the
    // NormalizeCloudRouting hop every imported mode already takes — not in a
    // private helper on this path. These assertions are what pins that the port
    // kept the behaviour, so they are written against the observable restore.
    foreach (var legacyTier in new[]
    {
        "googleChirp3", "googlechirp3", "GOOGLECHIRP3",
        "googlechirp", "google-chirp", "chirp", "chirp_3", "googlespeech",
    })
    {
        var legacyBackup = JsonNode.Parse(await service.ExportAsync(
            BackupExportSelection.SelectedModes([second.Id])))!.AsObject();
        legacyBackup["modes"]!.AsArray()[0]!["cloudAccuracyTier"] = legacyTier;
        Assert((await service.ImportAsync(legacyBackup.ToJsonString())).IsSuccess,
            $"a backup carrying the retired tier '{legacyTier}' failed to import");

        var restored = (await modes.ListAsync()).Single(item => item.Id == second.Id);
        Assert(restored.CloudAccuracyTier != "deepgramNova3",
            $"a backup carrying '{legacyTier}' restored onto Deepgram — the documented silent "
                + "failure: the user changes vendor, credits and X-STT-Provider with no error.");
        Assert(restored.CloudAccuracyTier == "geminiTranscribe",
            $"a backup carrying '{legacyTier}' restored as '{restored.CloudAccuracyTier}'; the "
                + "portable import path must canonicalise through the shared core.");
    }

    // An absent tier keeps this path's own documented default rather than the
    // core's empty-input answer (deepgramNova3).
    var noTierBackup = JsonNode.Parse(await service.ExportAsync(
        BackupExportSelection.SelectedModes([second.Id])))!.AsObject();
    noTierBackup["modes"]!.AsArray()[0]!.AsObject().Remove("cloudAccuracyTier");
    Assert((await service.ImportAsync(noTierBackup.ToJsonString())).IsSuccess, "tier-less backup failed to import");
    Assert((await modes.ListAsync()).Single(item => item.Id == second.Id).CloudAccuracyTier == "elevenLabsScribeV2",
        "a backup with no cloudAccuracyTier no longer falls back to elevenLabsScribeV2");

    // NATIVE CAPTURE (issue #277, phase 1a). Drives every
    // shared-conformance/backup-vectors.json modeNormalization row through the SHIPPING
    // Linux mode-import path (ApplicationBackupService.ImportAsync -> ParseMode) and pins
    // the answer this build produces. It changes no behavior; it records it, so the Rust
    // port can be diffed on the same inputs before the native copies go.
    //
    // A row carries "expected" when Windows and Linux already agree, and
    // "expectedWindows"/"expectedLinux" when they do not — Linux runs no cloud-routing
    // migration, no catalog provider normalization, no model-alias resolution and no
    // cloudTranscriptionDomain gate, so most rows differ today. That recorded
    // disagreement IS the drift #277 asked to be documented; 1b collapses it.
    // The same file is read by app/windows/HyperWhisper.SmokeTests.
    var vectorsPath = Path.Combine(AppContext.BaseDirectory, "backup-vectors.json");
    Assert(File.Exists(vectorsPath), $"backup-vectors.json not found at {vectorsPath}");
    var vectorRows = JsonNode.Parse(await File.ReadAllTextAsync(vectorsPath))!
        .AsObject()["modeNormalization"]!.AsArray();
    Assert(vectorRows.Count > 0, "backup-vectors.json has no modeNormalization rows");

    // A dedicated database so the vector modes cannot perturb the assertions above
    // (BackupImportSelection.All replaces every existing mode).
    var vectorRoot = Path.Combine(root, "mode-normalization-vectors");
    Directory.CreateDirectory(vectorRoot);
    var vectorPaths = new TestPaths(vectorRoot);
    var vectorSettings = new PortableSettingsService(new MemoryPrivateFileService(), vectorPaths);
    Assert(vectorSettings.Load().IsSuccess, "vector settings did not initialize");
    var vectorDatabase = new ApplicationDb(vectorPaths);
    await vectorDatabase.MigrateAsync();
    var vectorService = new ApplicationBackupService(vectorDatabase, vectorSettings);

    var vectorBackup = new JsonObject
    {
        ["schemaVersion"] = 2,
        ["exportDate"] = DateTimeOffset.UtcNow.ToString("O"),
        ["appVersion"] = "1.0.0",
        ["platform"] = "linux",
        ["modes"] = new JsonArray(vectorRows.Select(item => item!["mode"]!.DeepClone()).ToArray()),
    };
    var vectorImport = await vectorService.ImportAsync(vectorBackup.ToJsonString());
    Assert(vectorImport.IsSuccess, $"vector import failed: {vectorImport.Error?.Message}");

    var importedModes = (await new ModeRepository(vectorDatabase).ListAsync())
        .ToDictionary(item => item.Id);
    foreach (var vectorRow in vectorRows)
    {
        var vector = vectorRow!.AsObject();
        var label = vector["name"]!.GetValue<string>();
        var expected = (vector["expected"] ?? vector["expectedLinux"]) as JsonObject
            ?? throw new InvalidOperationException(
                $"vector '{label}' declares neither 'expected' nor 'expectedLinux'");
        var id = Guid.Parse(vector["mode"]!["id"]!.GetValue<string>());
        Assert(importedModes.TryGetValue(id, out var imported), $"vector '{label}' was not imported");

        AssertModeVectorField(label, "cloudProvider", expected, imported!.CloudProvider);
        AssertModeVectorField(label, "cloudTranscriptionModel", expected, imported.CloudTranscriptionModel);
        AssertModeVectorField(label, "cloudTranscriptionDomain", expected, imported.CloudTranscriptionDomain);
        AssertModeVectorField(label, "cloudAccuracyTier", expected, imported.CloudAccuracyTier);
        AssertModeVectorField(label, "cloudPostProcessingModel", expected, imported.CloudPostProcessingModel);
    }

    Console.WriteLine($"Backup mode-normalization vectors: {vectorRows.Count}/{vectorRows.Count} rows matched the Linux import.");

    var nameVectorRows = JsonNode.Parse(await File.ReadAllTextAsync(vectorsPath))!
        .AsObject()["modeNameNormalization"]!.AsArray();
    Assert(nameVectorRows.Count > 0, "backup-vectors.json has no modeNameNormalization rows");
    var nameVectorRoot = Path.Combine(root, "mode-name-normalization-vectors");
    Directory.CreateDirectory(nameVectorRoot);
    var nameVectorPaths = new TestPaths(nameVectorRoot);
    var nameVectorSettings = new PortableSettingsService(new MemoryPrivateFileService(), nameVectorPaths);
    Assert(nameVectorSettings.Load().IsSuccess, "name-vector settings did not initialize");
    var nameVectorDatabase = new ApplicationDb(nameVectorPaths);
    await nameVectorDatabase.MigrateAsync();
    var nameVectorService = new ApplicationBackupService(nameVectorDatabase, nameVectorSettings);
    foreach (var rowNode in nameVectorRows)
    {
        var row = rowNode!.AsObject();
        var label = row["name"]!.GetValue<string>();
        var id = Guid.Parse(row["mode"]!["id"]!.GetValue<string>());
        var nameVectorBackup = new JsonObject
        {
            ["schemaVersion"] = 2,
            ["exportDate"] = DateTimeOffset.UtcNow.ToString("O"),
            ["appVersion"] = "1.0.0",
            ["platform"] = "linux",
            ["modes"] = new JsonArray(row["mode"]!.DeepClone()),
        };
        var nameVectorImport = await nameVectorService.ImportAsync(nameVectorBackup.ToJsonString());
        Assert(nameVectorImport.IsSuccess,
            $"mode-name vector '{label}' import failed: {nameVectorImport.Error?.Message}");
        var imported = (await new ModeRepository(nameVectorDatabase).ListAsync())
            .SingleOrDefault(item => item.Id == id);
        Assert(imported is not null, $"mode-name vector '{label}' was not imported");
        Assert(imported!.Name == row["expectedName"]!.GetValue<string>(),
            $"mode-name vector '{label}' restored as '{imported.Name}'");
    }

    // NATIVE CAPTURE (issue #277, phase 2a) — the SETTINGS halves.
    //
    // linuxSettings rows run through the SHIPPING Linux settings adapters:
    // ApplicationBackupService.ExportAsync -> BuildSharedSettings for the export
    // direction, and ImportAsync -> ApplySharedSettings/CopyCategory for the
    // import direction. Both are PRIVATE, so the public service is the only way
    // in — which is also the honest capture, since it is what a user's backup
    // actually traverses. Native keys in the vectors are the dotted
    // PortableSettingsService storage keys, which on Linux ARE the universal
    // keys: this half of the map is near-identity and renames nothing.
    //
    // macosSettings rows run through the core adapter the macOS app already
    // uses (hw-backup mapping.rs macos_settings_to_universal /
    // universal_to_macos_settings, reached over the same UniFFI binding macOS
    // uses). Capturing it here means a 2b regression in the shared mapping is
    // visible on linux-ci, and phase 4's vectors already cover all three heads.
    //
    // Nothing in this block changes behavior; it records it.
    var settingsDocument = JsonNode.Parse(await File.ReadAllTextAsync(vectorsPath))!.AsObject();

    var linuxRows = settingsDocument["linuxSettings"]!.AsArray();
    Assert(linuxRows.Count > 0, "backup-vectors.json has no linuxSettings rows");
    var linuxCase = 0;
    foreach (var linuxRowNode in linuxRows)
    {
        var row = linuxRowNode!.AsObject();
        var label = row["name"]!.GetValue<string>();
        var direction = row["direction"]!.GetValue<string>();
        linuxCase++;

        // One profile per row so a row can never observe the previous row's state.
        var caseRoot = Path.Combine(root, $"linux-settings-{linuxCase:D2}");
        Directory.CreateDirectory(caseRoot);
        var casePaths = new TestPaths(caseRoot);
        var caseSettings = new PortableSettingsService(new MemoryPrivateFileService(), casePaths);
        Assert(caseSettings.Load().IsSuccess, $"linuxSettings '{label}': settings did not initialize");
        var caseDatabase = new ApplicationDb(casePaths);
        await caseDatabase.MigrateAsync();
        var caseService = new ApplicationBackupService(caseDatabase, caseSettings);

        var seed = row[direction == "export" ? "native" : "baselineNative"]!.AsObject();
        foreach (var entry in seed)
            caseSettings.Set(entry.Key, entry.Value!.DeepClone());
        Assert(caseSettings.Save().IsSuccess, $"linuxSettings '{label}': seed did not save");

        if (direction == "export")
        {
            var exported = JsonNode.Parse(await caseService.ExportAsync(new BackupExportSelection(
                IncludeSettings: true, IncludeModes: false, IncludeVocabulary: false)))!.AsObject();
            // Streaming mode was removed: the core still maps the block (its vectors are unchanged
            // until the core's live code goes), but the Linux head drops it from every export.
            var expectedUniversal = row["expectedUniversal"]?.DeepClone() as JsonObject;
            expectedUniversal?.Remove("streaming");
            Assert(exported["settings"]?["streaming"] is null,
                $"linuxSettings '{label}': a new export still wrote the removed streaming block");
            AssertVectorJson(label, "settings", expectedUniversal, exported["settings"]);
            continue;
        }

        Assert(direction == "import", $"linuxSettings '{label}': unknown direction '{direction}'");
        var importJsonForRow = new JsonObject
        {
            ["schemaVersion"] = 2,
            ["exportDate"] = DateTimeOffset.UtcNow.ToString("O"),
            ["appVersion"] = "1.0.0",
            ["platform"] = "linux",
            ["settings"] = row["universal"]!.DeepClone(),
        }.ToJsonString();
        var imported = await caseService.ImportAsync(importJsonForRow, new BackupImportSelection(
            ImportSettings: true, ImportModes: false, ImportVocabulary: false));
        Assert(imported.IsSuccess, $"linuxSettings '{label}': import failed: {imported.Error?.Message}");

        foreach (var expected in row["expectedNative"]!.AsObject())
        {
            // An old backup's streaming block is skipped on import: none of its keys is stored.
            if (expected.Key.StartsWith("streaming.", StringComparison.Ordinal))
            {
                if (!seed.ContainsKey(expected.Key))
                    Assert(caseSettings.Get<JsonElement?>(expected.Key) is null,
                        $"linuxSettings '{label}': the removed '{expected.Key}' reached storage from an old backup");
                continue;
            }
            var stored = caseSettings.Get<JsonElement?>(expected.Key);
            Assert(stored.HasValue, $"linuxSettings '{label}': storage key '{expected.Key}' is missing");
            AssertVectorJson(label, expected.Key, expected.Value,
                JsonNode.Parse(stored!.Value.GetRawText()));
        }
        foreach (var ignored in row["ignoredUniversalKeys"]?.AsArray() ?? [])
            Assert(caseSettings.Get<JsonElement?>(ignored!.GetValue<string>()) is null,
                $"linuxSettings '{label}': '{ignored}' reached storage — CopyCategory is supposed to drop it");
    }
    Console.WriteLine($"Backup linux-settings vectors: {linuxRows.Count}/{linuxRows.Count} rows matched the Linux adapters.");

    // PHASE 2b — the deep-merge on the Linux import half, asserted to be a NO-OP.
    //
    // ApplySharedSettings now converts in the shared core and then deep-merges the
    // core's answer over a baseline snapshot before _settings.Replace(). Two things
    // have to hold, and neither is covered by the vector rows above:
    //
    //   1. Replace() must not WIPE the store. The old code Set() one key at a time,
    //      so Linux-only keys, backup.platformExtensions and anything else outside
    //      the 23 shared keys were never at risk. They are now only safe because the
    //      baseline is the merge's floor.
    //   2. A universal block that carries ONE key must change exactly that key. The
    //      core is present-only today, so the merge is inert — but the day it returns
    //      a COMPLETE native blob, this is the assertion that stops an absent backup
    //      key arriving as a core default and clobbering a live setting.
    {
        var mergeRoot = Path.Combine(root, "linux-settings-deep-merge");
        Directory.CreateDirectory(mergeRoot);
        var mergePaths = new TestPaths(mergeRoot);
        var mergeSettings = new PortableSettingsService(new MemoryPrivateFileService(), mergePaths);
        Assert(mergeSettings.Load().IsSuccess, "deep-merge: settings did not initialize");

        // A shared key the import will touch, a shared key it will not, and three
        // keys with no pairs row at all — one of them device-local.
        mergeSettings.Set("general.launchMinimized", false);
        mergeSettings.Set("advanced.typingSpeedWPM", 95);
        mergeSettings.Set("localWhisperBackend", "cuda12");
        mergeSettings.Set("selectedModeId", "device-local-value");
        mergeSettings.Set("backup.platformExtensions",
            JsonSerializer.SerializeToElement(new JsonObject { ["macos"] = new JsonObject() }));
        Assert(mergeSettings.Save().IsSuccess, "deep-merge: seed did not save");

        var mergeDatabase = new ApplicationDb(mergePaths);
        await mergeDatabase.MigrateAsync();
        var mergeService = new ApplicationBackupService(mergeDatabase, mergeSettings);

        var oneKey = new JsonObject
        {
            ["schemaVersion"] = 2,
            ["exportDate"] = DateTimeOffset.UtcNow.ToString("O"),
            ["appVersion"] = "1.0.0",
            ["platform"] = "linux",
            ["settings"] = new JsonObject { ["general"] = new JsonObject { ["launchMinimized"] = true } },
        }.ToJsonString();
        var mergeImport = await mergeService.ImportAsync(oneKey, new BackupImportSelection(
            ImportSettings: true, ImportModes: false, ImportVocabulary: false));
        Assert(mergeImport.IsSuccess, $"deep-merge: import failed: {mergeImport.Error?.Message}");

        Assert(mergeSettings.Get<bool>("general.launchMinimized"),
            "deep-merge: the one key the backup carried should have been applied");
        Assert(mergeSettings.Get<int>("advanced.typingSpeedWPM") == 95,
            "deep-merge: a shared key the backup did NOT carry was clobbered — the "
            + "baseline is supposed to be the merge's floor, not a core default");
        Assert(mergeSettings.Get<string>("localWhisperBackend") == "cuda12",
            "deep-merge: Replace() wiped a Linux-only key that has no pairs row");
        Assert(mergeSettings.Get<string>("selectedModeId") == "device-local-value",
            "deep-merge: Replace() wiped a device-local key");
        Assert(mergeSettings.Get<JsonElement?>("backup.platformExtensions") is not null,
            "deep-merge: Replace() wiped the preserved foreign platformExtensions");

        // And the export half must never promote a key without a pairs row.
        var mergeExport = JsonNode.Parse(await mergeService.ExportAsync(new BackupExportSelection(
            IncludeSettings: true, IncludeModes: false, IncludeVocabulary: false)))!.AsObject();
        var sharedBlock = mergeExport["settings"]!.ToJsonString();
        foreach (var leaked in new[] { "localWhisperBackend", "cuda12", "selectedModeId", "device-local-value" })
            Assert(!sharedBlock.Contains(leaked, StringComparison.Ordinal),
                $"deep-merge: '{leaked}' reached the shared settings block; the whole store "
                + "is handed to the core, so only keys with a pairs row may come back out");
    }
    Console.WriteLine("Backup linux-settings deep-merge: baseline preserved, no key leaked.");

    // PHASE 3c — the Linux half of the unknownKeyRoundTrip vectors.
    //
    // Top-level foreign-slice retention already worked here before #288; Windows and
    // macOS were the broken heads. This block exists so the SAME rows are asserted on
    // all three, and so a future Linux refactor cannot quietly drop what Windows and
    // macOS were just fixed to keep.
    //
    // Linux's STORAGE STRATEGY differs on purpose and the vector records it: Linux
    // persists the WHOLE imported map in the backup.platformExtensions setting and
    // OVERWRITES its own "linux" slice at export time (ApplicationBackupExport), where
    // Windows and macOS store only the foreign slices and add their own on the way
    // out. The observable contract is identical either way, and that is what the
    // expectedReExportedKeysByHead / own-slice assertions check.
    {
        var extensionRows = settingsDocument["unknownKeyRoundTrip"]!.AsArray()
            .Select(node => node!.AsObject())
            .Where(row => row["kind"]!.GetValue<string>() == "topLevelPlatformExtensions"
                && row["heads"]!.AsArray().Any(head => head!.GetValue<string>() == "linux"))
            .ToList();
        Assert(extensionRows.Count > 0,
            "backup-vectors.json has no topLevelPlatformExtensions row naming the linux head");

        var caseIndex = 0;
        foreach (var row in extensionRows)
        {
            var label = row["name"]!.GetValue<string>();
            var caseRoot = Path.Combine(root, $"linux-foreign-extensions-{caseIndex++}");
            Directory.CreateDirectory(caseRoot);
            var casePaths = new TestPaths(caseRoot);
            var caseSettings = new PortableSettingsService(new MemoryPrivateFileService(), casePaths);
            Assert(caseSettings.Load().IsSuccess, $"'{label}': settings did not initialize");
            // A live Linux-only value the export must rebuild its own slice from, so a
            // stale preserved "linux" slice cannot win.
            caseSettings.Set("autostartEnabled", false);
            Assert(caseSettings.Save().IsSuccess, $"'{label}': seed did not save");

            var caseDatabase = new ApplicationDb(casePaths);
            await caseDatabase.MigrateAsync();
            var caseService = new ApplicationBackupService(caseDatabase, caseSettings);

            var file = new JsonObject
            {
                ["schemaVersion"] = 2,
                ["exportDate"] = DateTimeOffset.UtcNow.ToString("O"),
                ["appVersion"] = "1.0.0",
                ["platform"] = "linux",
                ["settings"] = new JsonObject(),
                ["platformExtensions"] = row["imported"]!.DeepClone(),
            }.ToJsonString();

            var import = await caseService.ImportAsync(file, new BackupImportSelection(
                ImportSettings: true, ImportModes: false, ImportVocabulary: false));
            Assert(import.IsSuccess, $"'{label}': import failed: {import.Error?.Message}");

            var stored = caseSettings.Get<JsonElement?>("backup.platformExtensions");
            Assert(stored is not null, $"'{label}': Linux did not persist the imported map at all");
            AssertVectorJson(label, "backup.platformExtensions",
                row["expectedStoredByHead"]!["linux"],
                JsonNode.Parse(stored!.Value.GetRawText()));

            // Flip a live Linux-only value AFTER the import (the import may legitimately
            // have applied the file's own "linux" slice). If the export still shows the
            // imported value, the own slice lost to a stale preserved copy.
            var flipped = !caseSettings.Get<bool>("autostartEnabled");
            caseSettings.Set("autostartEnabled", flipped);
            Assert(caseSettings.Save().IsSuccess, $"'{label}': flip did not save");

            var exported = JsonNode.Parse(await caseService.ExportAsync(new BackupExportSelection(
                IncludeSettings: true, IncludeModes: false, IncludeVocabulary: false)))!.AsObject();
            var reExported = exported["platformExtensions"]!.AsObject();

            var actualKeys = reExported.Select(entry => entry.Key)
                .OrderBy(key => key, StringComparer.Ordinal).ToArray();
            var wantKeys = row["expectedReExportedKeysByHead"]!["linux"]!.AsArray()
                .Select(key => key!.GetValue<string>())
                .OrderBy(key => key, StringComparer.Ordinal).ToArray();
            Assert(actualKeys.SequenceEqual(wantKeys, StringComparer.Ordinal),
                $"'{label}': re-exported top-level platformExtensions keys were "
                + $"[{string.Join(", ", actualKeys)}], expected [{string.Join(", ", wantKeys)}]");

            Assert(reExported["linux"]!["settings"]!["autostartEnabled"]!.GetValue<bool>() == flipped,
                $"'{label}': the \"linux\" slice must be rebuilt from live settings and "
                + "overwrite any preserved copy of itself");

            // Every foreign slice comes back verbatim.
            foreach (var expected in row["expectedStoredByHead"]!["linux"]!.AsObject())
            {
                if (expected.Key == "linux") continue;
                AssertVectorJson(label, $"re-emitted '{expected.Key}' slice",
                    expected.Value, reExported[expected.Key]);
            }
        }
        Console.WriteLine(
            $"Backup linux top-level platformExtensions: {extensionRows.Count} vector rows preserved.");
    }

    var macosRows = settingsDocument["macosSettings"]!.AsArray();
    Assert(macosRows.Count > 0, "backup-vectors.json has no macosSettings rows");
    foreach (var macosRowNode in macosRows)
    {
        var row = macosRowNode!.AsObject();
        var label = row["name"]!.GetValue<string>();
        var direction = row["direction"]!.GetValue<string>();
        if (direction == "toUniversal")
        {
            AssertVectorJson(label, "universal settings record", row["expectedUniversal"],
                JsonNode.Parse(HyperwhisperCoreMethods.MacosSettingsToUniversalSettingsJson(
                    row["macos"]!.ToJsonString(),
                    row["existingMacosExtension"]?.ToJsonString())));
            continue;
        }
        Assert(direction == "toMacos", $"macosSettings '{label}': unknown direction '{direction}'");
        AssertVectorJson(label, "macOS 7-category settings", row["expectedMacos"],
            JsonNode.Parse(HyperwhisperCoreMethods.UniversalSettingsToMacosSettingsJson(
                row["universal"]!.ToJsonString())));
    }
    Console.WriteLine($"Backup macos-settings vectors: {macosRows.Count}/{macosRows.Count} rows matched the shared core.");

    // Issue #1498: screen OCR is per-mode on every head, but each head writes it in
    // its OWN platformExtensions slice. A macOS backup restored on Linux must keep
    // OCR on, and an explicit linux value (true OR false) must win over a foreign one.
    var ocrRoot = Path.Combine(root, "foreign-slice-screen-ocr");
    Directory.CreateDirectory(ocrRoot);
    var ocrPaths = new TestPaths(ocrRoot);
    var ocrSettings = new PortableSettingsService(new MemoryPrivateFileService(), ocrPaths);
    Assert(ocrSettings.Load().IsSuccess, "OCR settings did not initialize");
    var ocrDatabase = new ApplicationDb(ocrPaths);
    await ocrDatabase.MigrateAsync();
    var ocrService = new ApplicationBackupService(ocrDatabase, ocrSettings);
    var macOnlyId = Guid.NewGuid();
    var linuxFalseId = Guid.NewGuid();
    var linuxSliceWithoutOcrId = Guid.NewGuid();
    var windowsOnlyId = Guid.NewGuid();
    var noSliceId = Guid.NewGuid();
    JsonObject OcrMode(Guid id, string name, int sortOrder, JsonObject? extensions)
    {
        var mode = new JsonObject
        {
            ["id"] = id.ToString("D"), ["name"] = name, ["preset"] = "custom", ["language"] = "en",
            ["model"] = "base", ["isDefault"] = sortOrder == 0, ["sortOrder"] = sortOrder,
        };
        if (extensions is not null) mode["platformExtensions"] = extensions;
        return mode;
    }
    var macosOcrBackup = new JsonObject
    {
        ["schemaVersion"] = 2,
        ["exportDate"] = DateTimeOffset.UtcNow.ToString("O"),
        ["appVersion"] = "1.0.0",
        ["platform"] = "macos",
        ["modes"] = new JsonArray(
            OcrMode(macOnlyId, "Mac OCR on", 0, new JsonObject
            {
                ["macos"] = new JsonObject { ["enableScreenOCR"] = true, ["useStreamingTranscription"] = false },
            }),
            OcrMode(linuxFalseId, "Linux says off", 1, new JsonObject
            {
                ["linux"] = new JsonObject { ["enableScreenOCR"] = false },
                ["macos"] = new JsonObject { ["enableScreenOCR"] = true },
            }),
            OcrMode(linuxSliceWithoutOcrId, "Linux slice without OCR", 2, new JsonObject
            {
                ["linux"] = new JsonObject { ["localEngine"] = "whisper" },
                ["macos"] = new JsonObject { ["enableScreenOCR"] = true },
            }),
            OcrMode(windowsOnlyId, "Windows OCR on", 3, new JsonObject
            {
                ["windows"] = new JsonObject { ["enableScreenOCR"] = true },
            }),
            OcrMode(noSliceId, "No slice", 4, null)),
    };
    var ocrImport = await ocrService.ImportAsync(macosOcrBackup.ToJsonString());
    Assert(ocrImport.IsSuccess, $"macOS OCR backup failed to import: {ocrImport.Error?.Message}");
    var ocrModes = (await new ModeRepository(ocrDatabase).ListAsync()).ToDictionary(item => item.Id);
    Assert(ocrModes[macOnlyId].EnableScreenOCR,
        "a macOS backup with platformExtensions.macos.enableScreenOCR: true restored with OCR OFF on Linux (#1498)");
    Assert(!ocrModes[linuxFalseId].EnableScreenOCR,
        "an explicit platformExtensions.linux.enableScreenOCR: false lost to the macos slice's true (#1498)");
    Assert(ocrModes[linuxSliceWithoutOcrId].EnableScreenOCR,
        "a linux slice with no enableScreenOCR hid the macos slice's true (#1498)");
    Assert(ocrModes[windowsOnlyId].EnableScreenOCR,
        "a Windows backup with platformExtensions.windows.enableScreenOCR: true restored with OCR OFF on Linux (#1498)");
    Assert(!ocrModes[noSliceId].EnableScreenOCR, "a mode with no slice at all restored with OCR ON");

    // Issue #1690: with no slice to say, a mode is Cloud when `model` is "cloud" OR a
    // cloudProvider is set. A restored Cloud mode with a blank provider stores
    // HyperWhisper Cloud, the meaning every head gives that blank.
    var cloudRoot = Path.Combine(root, "cloud-mode-without-provider");
    Directory.CreateDirectory(cloudRoot);
    var cloudPaths = new TestPaths(cloudRoot);
    var cloudSettings = new PortableSettingsService(new MemoryPrivateFileService(), cloudPaths);
    Assert(cloudSettings.Load().IsSuccess, "cloud-mode settings did not initialize");
    var cloudDatabase = new ApplicationDb(cloudPaths);
    await cloudDatabase.MigrateAsync();
    var cloudNoProviderId = Guid.NewGuid();
    var cloudBlankProviderId = Guid.NewGuid();
    var cloudOpenAiId = Guid.NewGuid();
    var localNoProviderId = Guid.NewGuid();
    var sliceCloudNoProviderId = Guid.NewGuid();
    JsonObject CloudMode(Guid id, string name, int sortOrder, string model, string? provider, JsonObject? extensions = null)
    {
        var mode = OcrMode(id, name, sortOrder, extensions);
        mode["model"] = model;
        if (provider is not null) mode["cloudProvider"] = provider;
        return mode;
    }
    var cloudBackup = new JsonObject
    {
        ["schemaVersion"] = 2,
        ["exportDate"] = DateTimeOffset.UtcNow.ToString("O"),
        ["appVersion"] = "1.0.0",
        ["platform"] = "macos",
        ["modes"] = new JsonArray(
            CloudMode(cloudNoProviderId, "Cloud, no provider", 0, "cloud", null),
            CloudMode(cloudBlankProviderId, "Cloud, blank provider", 1, "cloud", "  "),
            CloudMode(cloudOpenAiId, "Cloud, OpenAI", 2, "cloud", "openai"),
            CloudMode(localNoProviderId, "Local, no provider", 3, "base", null),
            CloudMode(sliceCloudNoProviderId, "Linux slice cloud, no provider", 4, "cloud", null, new JsonObject
            {
                ["linux"] = new JsonObject { ["providerType"] = "cloud" },
            })),
    };
    var cloudImport = await new ApplicationBackupService(cloudDatabase, cloudSettings).ImportAsync(cloudBackup.ToJsonString());
    Assert(cloudImport.IsSuccess, $"cloud-mode backup failed to import: {cloudImport.Error?.Message}");
    var cloudModes = (await new ModeRepository(cloudDatabase).ListAsync()).ToDictionary(item => item.Id);
    foreach (var id in new[] { cloudNoProviderId, cloudBlankProviderId, sliceCloudNoProviderId })
        Assert(cloudModes[id].ProviderType == "cloud" && cloudModes[id].CloudProvider == "hyperwhisper",
            $"a Cloud mode with no cloudProvider ('{cloudModes[id].Name}') restored as {cloudModes[id].ProviderType} / '{cloudModes[id].CloudProvider}', not cloud / hyperwhisper (#1690)");
    Assert(cloudModes[cloudOpenAiId].ProviderType == "cloud" && cloudModes[cloudOpenAiId].CloudProvider == "openai",
        $"a Cloud mode with cloudProvider openai restored as {cloudModes[cloudOpenAiId].ProviderType} / '{cloudModes[cloudOpenAiId].CloudProvider}' (#1690)");
    Assert(cloudModes[localNoProviderId].ProviderType == "local" && cloudModes[localNoProviderId].CloudProvider is null,
        $"a local mode with no cloudProvider restored as {cloudModes[localNoProviderId].ProviderType} / '{cloudModes[localNoProviderId].CloudProvider}' (#1690)");

    // Issue #1712: both .NET heads write a mode's vocabulary and local-engine fields
    // in their OWN slice under the same names. A Windows backup restored on Linux
    // must keep them; a present linux slice stays the whole record of them.
    var peerRoot = Path.Combine(root, "foreign-slice-windows-mode");
    Directory.CreateDirectory(peerRoot);
    var peerPaths = new TestPaths(peerRoot);
    var peerSettings = new PortableSettingsService(new MemoryPrivateFileService(), peerPaths);
    Assert(peerSettings.Load().IsSuccess, "peer-slice settings did not initialize");
    var peerDatabase = new ApplicationDb(peerPaths);
    await peerDatabase.MigrateAsync();
    var peerService = new ApplicationBackupService(peerDatabase, peerSettings);
    var windowsModeId = Guid.NewGuid();
    var bothSlicesId = Guid.NewGuid();
    var badPeerId = Guid.NewGuid();
    var windowsBackup = new JsonObject
    {
        ["schemaVersion"] = 2,
        ["exportDate"] = DateTimeOffset.UtcNow.ToString("O"),
        ["appVersion"] = "1.0.0",
        ["platform"] = "windows",
        ["modes"] = new JsonArray(
            OcrMode(windowsModeId, "Windows vocabulary", 0, new JsonObject
            {
                ["windows"] = new JsonObject
                {
                    ["customVocabulary"] = new JsonArray("Øresund"), ["localEngine"] = "parakeet",
                    ["localParakeetModel"] = "parakeet-tdt-0.6b-v3", ["providerType"] = "local",
                    ["modelType"] = "large-v3", ["isSystemProvided"] = true,
                    ["createdDate"] = "2025-01-02T03:04:05Z", ["modifiedDate"] = "2025-06-07T08:09:10Z",
                    ["cloudAccuracyTier"] = "deepgramNova3", ["cloudPostProcessingModel"] = "grok:grok-4.3",
                    ["localPostProcessingModel"] = "windows-local-pp",
                },
            }),
            OcrMode(bothSlicesId, "Linux slice wins", 1, new JsonObject
            {
                ["linux"] = new JsonObject { ["customVocabulary"] = null, ["localEngine"] = "whisper" },
                ["windows"] = new JsonObject
                {
                    ["customVocabulary"] = new JsonArray("Stale"), ["localEngine"] = "parakeet",
                    ["localParakeetModel"] = "parakeet-tdt-0.6b-v3",
                },
            }),
            // A wrong-typed value in the peer slice: Linux drops that slice and keeps
            // the defaults, as Windows does, instead of rejecting the whole backup.
            OcrMode(badPeerId, "Bad windows slice", 2, new JsonObject
            {
                ["windows"] = new JsonObject
                {
                    ["customVocabulary"] = new JsonArray("Dropped"), ["localEngine"] = "parakeet",
                    ["isSystemProvided"] = "true",
                },
            })),
    };
    var peerImport = await peerService.ImportAsync(windowsBackup.ToJsonString());
    Assert(peerImport.IsSuccess, $"Windows mode backup failed to import: {peerImport.Error?.Message}");
    var peerModes = (await new ModeRepository(peerDatabase).ListAsync()).ToDictionary(item => item.Id);
    var fromWindows = peerModes[windowsModeId];
    Assert(fromWindows.CustomVocabulary is ["Øresund"],
        "a Windows backup's platformExtensions.windows.customVocabulary was lost on a Linux restore (#1712)");
    Assert(fromWindows.LocalEngine == "parakeet" && fromWindows.LocalParakeetModel == "parakeet-tdt-0.6b-v3",
        "a Windows backup's local engine / Parakeet model was lost on a Linux restore (#1712)");
    Assert(fromWindows.ProviderType == "local" && fromWindows.ModelType == "large-v3" && fromWindows.IsSystemProvided,
        "a Windows backup's providerType / modelType / isSystemProvided was lost on a Linux restore (#1712)");
    Assert(fromWindows.CreatedDate == new DateTime(2025, 1, 2, 3, 4, 5, DateTimeKind.Utc)
        && fromWindows.ModifiedDate == new DateTime(2025, 6, 7, 8, 9, 10, DateTimeKind.Utc),
        "a Windows backup's createdDate / modifiedDate was lost on a Linux restore (#1712)");
    var linuxWins = peerModes[bothSlicesId];
    Assert(linuxWins.CustomVocabulary is null && linuxWins.LocalEngine == "whisper" && linuxWins.LocalParakeetModel is null,
        "a stale preserved windows slice overrode the mode's own linux slice (#1712)");
    var badPeer = peerModes[badPeerId];
    Assert(badPeer.CustomVocabulary is null && badPeer.LocalEngine == "whisper" && !badPeer.IsSystemProvided,
        "an unreadable windows slice was used instead of the defaults (#1712)");

    // Issue #1716: a mode edited on the other .NET head must survive a round trip.
    // When a mode holds both a windows and a linux slice, the one with the NEWER
    // modifiedDate is the record of the fields both heads share.
    // Windows → Linux (edit) → Windows: the Linux edit lands in the linux slice with
    // a newer date than the preserved windows slice, which is what Windows reads
    // (the Windows half is HyperWhisper.SmokeTests "backup import (#1716)").
    var linuxEdited = fromWindows;
    linuxEdited.CustomVocabulary = ["Kattegat"];
    linuxEdited.LocalEngine = "whisper";
    linuxEdited.CloudAccuracyTier = "groqWhisper";
    linuxEdited.CloudPostProcessingModel = "cerebras:gpt-oss-120b";
    linuxEdited.LocalPostProcessingModel = "linux-local-pp";
    linuxEdited.ModifiedDate = new DateTime(2026, 10, 11, 9, 0, 0, DateTimeKind.Utc);
    await new ModeRepository(peerDatabase).UpsertAsync(linuxEdited);
    var tripExport = JsonNode.Parse(await peerService.ExportAsync())!.AsObject();
    var trippedMode = tripExport["modes"]!.AsArray()
        .Single(node => node!["id"]!.GetValue<string>() == windowsModeId.ToString("D"))!.AsObject();
    var trippedLinux = trippedMode["platformExtensions"]!["linux"]!.AsObject();
    var trippedWindows = trippedMode["platformExtensions"]!["windows"]!.AsObject();
    Assert(trippedLinux["customVocabulary"]!.AsArray().Select(term => term!.GetValue<string>()).SequenceEqual(["Kattegat"])
        && trippedLinux["modifiedDate"]!.GetValue<string>() == "2026-10-11T09:00:00.0000000Z",
        "a Linux export did not write the Linux-edited vocabulary and its modifiedDate in the linux slice (#1716)");
    Assert(trippedWindows["modifiedDate"]!.GetValue<string>() == "2025-06-07T08:09:10Z",
        "a Linux export rewrote the preserved windows slice instead of carrying it (#1716)");

    // Issue #1747: Linux writes the cloud tier and the cloud / local post-processing
    // models only at the top level, so the preserved windows slice still holds the
    // OLD ones. The newer linux slice wins, so the top-level values must restore.
    Assert(trippedMode["cloudAccuracyTier"]!.GetValue<string>() == "groqWhisper"
        && trippedWindows["cloudAccuracyTier"]!.GetValue<string>() == "deepgramNova3",
        "a Linux export did not write the edited cloud tier at the top level beside the preserved windows slice (#1747)");
    var selfRoot = Path.Combine(root, "linux-edit-self-restore");
    Directory.CreateDirectory(selfRoot);
    var selfPaths = new TestPaths(selfRoot);
    var selfSettings = new PortableSettingsService(new MemoryPrivateFileService(), selfPaths);
    Assert(selfSettings.Load().IsSuccess, "self-restore settings did not initialize");
    var selfDatabase = new ApplicationDb(selfPaths);
    await selfDatabase.MigrateAsync();
    var selfImport = await new ApplicationBackupService(selfDatabase, selfSettings).ImportAsync(tripExport.ToJsonString());
    Assert(selfImport.IsSuccess, $"Linux-edited backup failed to import: {selfImport.Error?.Message}");
    var selfRestored = (await new ModeRepository(selfDatabase).ListAsync()).Single(item => item.Id == windowsModeId);
    Assert(selfRestored.CloudAccuracyTier == "groqWhisper" && selfRestored.CloudPostProcessingModel == "cerebras:gpt-oss-120b",
        $"a Linux-edited cloud tier / post-processing model lost to the stale preserved windows slice: {selfRestored.CloudAccuracyTier} / {selfRestored.CloudPostProcessingModel} (#1747)");
    Assert(trippedWindows["localPostProcessingModel"]!.GetValue<string>() == "windows-local-pp"
        && selfRestored.LocalPostProcessingModel == "linux-local-pp",
        $"a Linux-edited local post-processing model lost to the stale preserved windows slice: {selfRestored.LocalPostProcessingModel} (#1747)");

    // Linux → Windows (edit) → Linux: the Windows edit lands in the windows slice
    // with a newer date than the preserved linux slice. A tie keeps the linux slice.
    var windowsEditedBackup = tripExport.DeepClone().AsObject();
    var windowsEditedModes = windowsEditedBackup["modes"]!.AsArray();
    var newerWindowsId = Guid.NewGuid();
    var tiedSlicesId = Guid.NewGuid();
    windowsEditedModes.Clear();
    windowsEditedModes.Add(OcrMode(windowsModeId, "Windows vocabulary", 0, new JsonObject
    {
        ["linux"] = trippedLinux.DeepClone(),
        ["windows"] = new JsonObject
        {
            ["customVocabulary"] = new JsonArray("Skagerrak"), ["localEngine"] = "parakeet",
            ["localParakeetModel"] = "parakeet-tdt-0.6b-v3", ["providerType"] = "local",
            ["modelType"] = "large-v3", ["isSystemProvided"] = true, ["enableScreenOCR"] = true,
            ["createdDate"] = "2025-01-02T03:04:05", ["modifiedDate"] = "2026-10-11T10:30:00",
            ["cloudAccuracyTier"] = "soniox", ["cloudPostProcessingModel"] = "groq:openai/gpt-oss-120b",
            ["localPostProcessingModel"] = "windows-edit-local-pp",
        },
    }));
    windowsEditedModes.Add(OcrMode(newerWindowsId, "Older Windows slice", 1, new JsonObject
    {
        ["linux"] = new JsonObject
        {
            ["customVocabulary"] = new JsonArray("Linux newer"), ["localEngine"] = "whisper",
            ["enableScreenOCR"] = false, ["modifiedDate"] = "2026-10-11T10:30:00.0000000Z",
        },
        ["windows"] = new JsonObject
        {
            ["customVocabulary"] = new JsonArray("Windows older"), ["localEngine"] = "parakeet",
            ["enableScreenOCR"] = true, ["modifiedDate"] = "2026-10-11T09:00:00",
        },
    }));
    windowsEditedModes.Add(OcrMode(tiedSlicesId, "Tied slices", 2, new JsonObject
    {
        ["linux"] = new JsonObject { ["customVocabulary"] = new JsonArray("Linux tie"), ["modifiedDate"] = "2026-10-11T09:00:00Z" },
        ["windows"] = new JsonObject { ["customVocabulary"] = new JsonArray("Windows tie"), ["modifiedDate"] = "2026-10-11T09:00:00" },
    }));
    var tripRoot = Path.Combine(root, "foreign-slice-round-trip");
    Directory.CreateDirectory(tripRoot);
    var tripPaths = new TestPaths(tripRoot);
    var tripSettings = new PortableSettingsService(new MemoryPrivateFileService(), tripPaths);
    Assert(tripSettings.Load().IsSuccess, "round-trip settings did not initialize");
    var tripDatabase = new ApplicationDb(tripPaths);
    await tripDatabase.MigrateAsync();
    var tripImport = await new ApplicationBackupService(tripDatabase, tripSettings).ImportAsync(windowsEditedBackup.ToJsonString());
    Assert(tripImport.IsSuccess, $"Windows-edited backup failed to import: {tripImport.Error?.Message}");
    var tripModes = (await new ModeRepository(tripDatabase).ListAsync()).ToDictionary(item => item.Id);
    var windowsEdit = tripModes[windowsModeId];
    Assert(windowsEdit.CustomVocabulary is ["Skagerrak"] && windowsEdit.LocalEngine == "parakeet"
        && windowsEdit.LocalParakeetModel == "parakeet-tdt-0.6b-v3" && windowsEdit.EnableScreenOCR,
        "a newer windows slice lost to the stale preserved linux slice on a Linux restore (#1716)");
    Assert(windowsEdit.ModifiedDate == new DateTime(2026, 10, 11, 10, 30, 0, DateTimeKind.Utc),
        "a newer windows slice's modifiedDate was not restored on Linux (#1716)");
    Assert(windowsEdit.CloudAccuracyTier == "soniox" && windowsEdit.CloudPostProcessingModel == "groq:openai/gpt-oss-120b",
        "a newer windows slice's cloud tier / post-processing model was not restored on Linux (#1747)");
    Assert(windowsEdit.LocalPostProcessingModel == "windows-edit-local-pp",
        $"a newer windows slice's local post-processing model lost to the top-level one on Linux: {windowsEdit.LocalPostProcessingModel} (#1747)");
    var linuxNewer = tripModes[newerWindowsId];
    Assert(linuxNewer.CustomVocabulary is ["Linux newer"] && linuxNewer.LocalEngine == "whisper" && !linuxNewer.EnableScreenOCR,
        "an older windows slice overrode a newer linux slice (#1716)");
    Assert(tripModes[tiedSlicesId].CustomVocabulary is ["Linux tie"],
        "a windows slice with the SAME modifiedDate overrode the linux slice (#1716)");

    // #1777: a backup made before #1475 can carry a word with line breaks inside it. It imports
    // as one word per non-empty line, like the add field: no stored word holds a line break, a
    // split line that repeats another backup word is dropped rather than failing the import, and
    // the snippet replacement keeps its own line break.
    var splitRoot = Path.Combine(root, "multi-line-vocabulary-word");
    Directory.CreateDirectory(splitRoot);
    var splitPaths = new TestPaths(splitRoot);
    var splitSettings = new PortableSettingsService(new MemoryPrivateFileService(), splitPaths);
    Assert(splitSettings.Load().IsSuccess, "multi-line vocabulary settings did not initialize");
    var splitDatabase = new ApplicationDb(splitPaths);
    await splitDatabase.MigrateAsync();
    var splitBackup = JsonNode.Parse(await new ApplicationBackupService(splitDatabase, splitSettings).ExportAsync())!.AsObject();
    var splitWordId = Guid.NewGuid();
    splitBackup["vocabulary"] = new JsonArray(
        new JsonObject { ["id"] = splitWordId.ToString("D"), ["word"] = " x \r\ny\n\nZ", ["replacement"] = "Best,\nRay", ["sortOrder"] = 0, ["source"] = "manual" },
        new JsonObject { ["id"] = Guid.NewGuid().ToString("D"), ["word"] = "z", ["sortOrder"] = 1, ["source"] = "manual" });
    var splitSelection = new BackupImportSelection(
        ImportSettings: false, ImportModes: false, ImportVocabulary: true,
        VocabularyConflictPolicy: VocabularyConflictPolicy.Skip);
    var splitImport = await new ApplicationBackupService(splitDatabase, splitSettings).ImportAsync(splitBackup.ToJsonString(), splitSelection);
    Assert(splitImport.IsSuccess && splitImport.Value is { VocabularyAdded: 3, VocabularySkipped: 0 },
        $"a multi-line backup word did not import as one word per line (#1777): {splitImport.Error?.Message}");
    var splitWords = await new VocabularyRepository(splitDatabase).ListAsync();
    Assert(splitWords.OrderBy(item => item.SortOrder).Select(item => (item.Word, item.SortOrder))
        .SequenceEqual([("x", 0), ("y", 1), ("z", 2)]), "split words lost backup order (#1784)");
    Assert(splitWords.Select(item => item.Word).Order(StringComparer.Ordinal).SequenceEqual(["x", "y", "z"])
        && splitWords.All(item => !VocabularyWords.HasLineBreak(item.Word)),
        $"a backup import saved a word with a line break inside it (#1777): {string.Join(" | ", splitWords.Select(item => item.Word))}");
    Assert(splitWords.Single(item => item.Word == "x") is { Replacement: "Best,\nRay" } splitFirst && splitFirst.Id == splitWordId
        && splitWords.Single(item => item.Word == "y").Replacement == "Best,\nRay",
        "a split backup word lost its id or its multi-line replacement (#1777)");

    // Keys the Mac app protected with a password: everything else still comes in, the page says
    // the keys are protected, and an export never repeats them.
    var protectedPath = Path.Combine(root, "protected-keys.hwbackup.json");
    await File.WriteAllTextAsync(protectedPath, """
        {"schemaVersion":2,"exportDate":"2027-01-02T00:00:00Z","appVersion":"1.0","platform":"macos",
         "settings":{"advanced":{"typingSpeedWPM":83}},
         "modes":[{"id":"6f0a3a52-6c0e-4c0b-9a55-0c2f1b8f7a11","name":"Protected file mode"}],
         "vocabulary":[{"id":"6f0a3a52-6c0e-4c0b-9a55-0c2f1b8f7a10","word":"ProtectedFileWord","sortOrder":0}],
         "protectedKeys":{"formatVersion":1,"contents":["apiKeys","licenseKey"]}}
        """);
    var protectedViewModel = new BackupViewModel(service) { Path = protectedPath, ReplaceAllModes = false };
    await protectedViewModel.InspectAsync();
    Assert(protectedViewModel is { ContainsProtectedKeys: true, ContainsImportableCredentials: false },
        "the view model did not report the password-protected keys");
    await protectedViewModel.PreviewAsync();
    protectedViewModel.ImportConfirmed = true;
    await protectedViewModel.ImportAsync();
    Assert(!protectedViewModel.Status.HasError && settings.Get<int>("advanced.typingSpeedWPM") == 83
        && (await modes.ListAsync()).Any(item => item.Name == "Protected file mode")
        && (await vocabulary.ListAsync()).Any(item => item.Word == "ProtectedFileWord"),
        $"a file with protected keys did not restore the rest: {protectedViewModel.Status.Message}");
    Assert(!JsonNode.Parse(await service.ExportAsync())!.AsObject().ContainsKey("protectedKeys"),
        "an export repeated the protected keys of an imported file");

    await VocabularyRenamedRestoreTests.RunAsync();
    await VocabularyTrimMatchTests.RunAsync();
    await CustomEndpointKeyImportTests.RunAsync();

    Console.WriteLine("Backup application tests passed (54/54).");
}
finally
{
    // Every assertion has already run by here, so this is cleanup and not a
    // test. It still has to work on BOTH hosts: this harness runs on Windows CI
    // as well as Linux CI since the backup vectors were wired into all three
    // stacks.
    //
    // Windows holds each SQLite file open in Microsoft.Data.Sqlite's CONNECTION
    // POOL after the last DbContext is disposed, so a recursive delete of the
    // temp root fails with "the process cannot access the file
    // 'hyperwhisper.db'". Linux lets the unlink through regardless. Draining the
    // pool releases the handles; the retry covers a handle the OS has not
    // finished closing yet, which is timing and not a leak.
    SqliteConnection.ClearAllPools();
    for (var attempt = 1; ; attempt++)
    {
        try
        {
            Directory.Delete(root, recursive: true);
            break;
        }
        catch (IOException) when (attempt < 5)
        {
            Thread.Sleep(200);
        }
        catch (IOException error)
        {
            // A temp directory left on a CI runner is noise; the exit code of
            // this harness means "the vectors matched", so do not overwrite a
            // pass with a cleanup failure. Say what was left behind instead.
            Console.Error.WriteLine($"warning: could not remove {root}: {error.Message}");
            break;
        }
    }
}

static async Task CheckUpdatePreferenceExportAsync(ApplicationDb database, TestPaths paths)
{
    var settings = new PortableSettingsService(new MemoryPrivateFileService(), paths);
    var service = new ApplicationBackupService(database, settings);
    async Task<bool> Exported()
    {
        var json = await service.ExportAsync(new BackupExportSelection(true, false, false));
        Assert(!json.Contains("autoUpdateEnabled", StringComparison.Ordinal), "export included the local updates key");
        return JsonNode.Parse(json)!["settings"]!["general"]!["checkForUpdatesAutomatically"]!.GetValue<bool>();
    }

    Assert(await Exported(), "the untouched profile lost its update default");
    settings.Set("autoUpdateEnabled", false);
    Assert(!await Exported(), "export turned on automatic updates for a legacy opt-out");
    Assert(!settings.Snapshot().ContainsKey("general.checkForUpdatesAutomatically"), "export changed local settings");
    settings.Set("general.checkForUpdatesAutomatically", true);
    Assert(await Exported(), "the old Linux switch overrode an imported preference");
}

static void Assert(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

// Compares one field of a backup-vectors.json expectation against the value the native
// importer produced. JSON null means the field must come out null — the
// absent-stays-absent rule the vectors exist to pin.
static void AssertModeVectorField(string label, string field, JsonObject expected, string? actual)
{
    Assert(expected.ContainsKey(field), $"vector '{label}' is missing the expected field '{field}'");
    var want = expected[field]?.GetValue<string>();
    Assert(want == actual,
        $"vector '{label}': {field} expected {Quote(want)}, got {Quote(actual)}");

    static string Quote(string? value) => value is null ? "null" : $"'{value}'";
}

// Compares a backup-vectors.json settings expectation against what the native
// adapter produced. JsonNode.DeepEquals is order-insensitive over object keys and
// number-representation-insensitive, so a row pins VALUES, never formatting.
static void AssertVectorJson(string label, string what, JsonNode? expected, JsonNode? actual)
{
    Assert(JsonNode.DeepEquals(expected, actual),
        $"vector '{label}': {what} mismatch{Environment.NewLine}  expected {Render(expected)}{Environment.NewLine}  actual   {Render(actual)}");

    static string Render(JsonNode? node) => node?.ToJsonString() ?? "null";
}

static async Task AssertThrowsAsync<TException>(Func<Task> action, string message) where TException : Exception
{
    try { await action(); }
    catch (TException) { return; }
    throw new InvalidOperationException(message);
}

file sealed class TestPaths(string root) : IAppPaths
{
    public string DataDirectory => root;
    public string ConfigDirectory => root;
    public string CacheDirectory => root;
    public string StateDirectory => root;
    public string LogsDirectory => root;
    public string ModelsDirectory => root;
    public string RecordingsDirectory => root;
    public string RuntimeDirectory => root;
    public string TemporaryDirectory => root;
}

file sealed class MemoryPrivateFileService : IPrivateFileService
{
    private readonly Dictionary<string, byte[]> _files = new(StringComparer.Ordinal);
    public bool FailWrites { get; set; }
    public PlatformResult WriteAllBytesAtomically(string path, ReadOnlySpan<byte> contents)
    {
        if (FailWrites) return PlatformResult.Failure("private_file_write_failed", "Simulated write failure.");
        _files[path] = contents.ToArray();
        return PlatformResult.Success();
    }
    public PlatformResult WriteAllTextAtomically(string path, string contents)
        => WriteAllBytesAtomically(path, Encoding.UTF8.GetBytes(contents));
    public PlatformResult<byte[]?> ReadAllBytes(string path)
        => PlatformResult<byte[]?>.Success(_files.TryGetValue(path, out var bytes) ? bytes.ToArray() : null);
    public PlatformResult<string?> ReadAllText(string path)
        => PlatformResult<string?>.Success(_files.TryGetValue(path, out var bytes) ? Encoding.UTF8.GetString(bytes) : null);
    public PlatformResult Delete(string path) { _files.Remove(path); return PlatformResult.Success(); }
    public PlatformResult<bool> IsRestrictedToCurrentUser(string path) => PlatformResult<bool>.Success(true);
}

file sealed class MemoryCredentialStore : ICredentialStore
{
    private readonly Dictionary<string, byte[]> _values = new(StringComparer.Ordinal);
    public string? FailWriteAccount { get; set; }

    public void Seed(string account, string value) => _values[account] = Encoding.UTF8.GetBytes(value);
    public bool Contains(string account) => _values.ContainsKey(account);
    public string? Text(string account) => _values.TryGetValue(account, out var value) ? Encoding.UTF8.GetString(value) : null;

    public PlatformResult<byte[]?> Read(string resource, string account)
        => PlatformResult<byte[]?>.Success(_values.TryGetValue(account, out var value) ? value.ToArray() : null);

    public PlatformResult Write(string resource, string account, ReadOnlySpan<byte> value)
    {
        if (string.Equals(account, FailWriteAccount, StringComparison.Ordinal))
            return PlatformResult.Failure("test.write_failed", "Simulated secure-store failure.");
        _values[account] = value.ToArray();
        return PlatformResult.Success();
    }

    public PlatformResult Delete(string resource, string account)
    {
        _values.Remove(account);
        return PlatformResult.Success();
    }
}
