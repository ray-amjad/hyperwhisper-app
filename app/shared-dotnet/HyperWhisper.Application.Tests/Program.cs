using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json;
using HyperWhisper.PortableApplication.Persistence;
using HyperWhisper.Data.Entities;
using HyperWhisper.Platform.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
// Aliased, not imported: the Migrations namespace also declares a
// `HistoryRepository`, which would collide with the app's own.
using IMigrator = Microsoft.EntityFrameworkCore.Migrations.IMigrator;
using HyperWhisper.PortableApplication.Transcription;
using HyperWhisper.AudioNormalization;
using HyperWhisper.SpeechOutput;
using HyperWhisper.SharedCore;
using HyperWhisper.PortableApplication.ViewModels;
using HyperWhisper.CloudAccount;
using HyperWhisper.Statistics;
using HyperWhisper.Diagnostics;
using System.IO.Compression;
using HyperWhisper.PortableApplication.Audio;
using HyperWhisper.Platform.Abstractions.Audio;
using HyperWhisper.TranscriptionRouting;
using HyperWhisper.ModelManagement;

var root = Path.Combine(Path.GetTempPath(), "HyperWhisper.Application.Tests", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    var paths = new TestPaths(root);
    var database = new ApplicationDb(paths);
    await database.MigrateAsync();
    await RunTranscriptionWorkflowTestsAsync(root);
    MicrophoneSelectionTests.Run();
    await MicrophonePickerTests.RunAsync(Path.Combine(root, "microphone-picker"));
    await CompletionSignalTests.RunAsync(Path.Combine(root, "completion-signal"));
    MicSilenceWatcherTests.Run();
    MaxRecordingDurationSettingsTests.Run();
    SmallPolicyVectorTests.Run();
    await TranscriptionLabelTests.RunAsync(path => new ApplicationDb(new TestPaths(path)), Path.Combine(root, "transcription-label"));
    ModelRatingsTests.Run();
    await ModeKeyNoticeTests.RunAsync(new ModeRepository(database));
    var pickerDatabase = new ApplicationDb(new TestPaths(Path.Combine(root, "mode-picker-modes")));
    await pickerDatabase.MigrateAsync();
    await ModeEditorPickerTests.RunAsync(new ModeRepository(pickerDatabase), Path.Combine(root, "mode-pickers"), path => new TestPaths(path));
    await LocalModelListTests.RunAsync();
    await CustomEndpointTestTests.RunAsync();
    await HomeAccountTests.RunAsync(path => new TestPaths(path), Path.Combine(root, "home-account"));
    await RecordingIdTests.RunAsync(path => new TestPaths(path), Path.Combine(root, "recording-id"));
    await HistoryEditTests.RunAsync(path => new TestPaths(path), Path.Combine(root, "history-edit"));
    TrimmedPlaybackTests.Run(new HistoryRepository(database), new FakeHistoryPlayback(), Path.Combine(root, "trimmed-playback"));
    await RunHistoryRetryTestsAsync(root);
    await RunParakeetRetryConversionTestsAsync(root);
    await RunHistoryExperienceTestsAsync(root);
    await RunHistoryBulkLoadTestsAsync(root);
    await RunHistorySaveGroupingTestsAsync(root);
    await RunHistoryRevisitTestsAsync(root);
    RunCanonicalPcmWaveTests(Path.Combine(root, "pcm-wave"));
    await RunCrashAudioRecoveryTestsAsync(Path.Combine(root, "crash-recovery"));
    await RunVoiceActivityTrimTestsAsync(Path.Combine(root, "vad"));
    await RunSilenceTrimBeforeTranscriptionTestsAsync(Path.Combine(root, "vad-before-transcription"));
    await CompletedAudioRetentionTests.RunAsync(Path.Combine(root, "completed-audio"));
    await FullDiskTests.RunAsync(Path.Combine(root, "full-disk"));
    RunRetiredStreamingSettingsTests(Path.Combine(root, "retired-streaming"));
    RunInvalidShortcutSaveTests(Path.Combine(root, "invalid-shortcut-save"));

    var freshDatabase = new ApplicationDb(new TestPaths(Path.Combine(root, "fresh-defaults")));
    await freshDatabase.InitializeAsync();
    await freshDatabase.InitializeAsync();
    var freshModes = await new ModeRepository(freshDatabase).ListAsync();
    // One mode, not six (#285). The count is the point: InitializeAsync runs
    // twice above, so a seeder that appended rather than guarded would show up
    // here as two.
    Assert(freshModes.Count == 1 && freshModes.Single(item => item.IsDefault).Id == PortableModeDefaults.HyperModeId,
        "fresh database initialization did not idempotently seed the one portable default");

    var existingDatabase = new ApplicationDb(new TestPaths(Path.Combine(root, "existing-defaults")));
    await existingDatabase.MigrateAsync();
    var existingMode = new Mode { Name = "Existing", IsDefault = true };
    await new ModeRepository(existingDatabase).UpsertAsync(existingMode);
    await existingDatabase.InitializeAsync();
    Assert((await new ModeRepository(existingDatabase).ListAsync()).Single().Id == existingMode.Id,
        "database initialization replaced or supplemented an existing mode library");

    await using (var context = database.CreateContext())
    {
        var applied = await context.Database.GetAppliedMigrationsAsync();
        Assert(applied.Count() == 18, $"expected all 18 EF migrations, got {applied.Count()}");
        Assert(await context.Database.CanConnectAsync(), "SQLite database is not connectable");
    }

    await RunDefaultModeInvariantTestsAsync(Path.Combine(root, "default-mode-invariant"));
    await RunStaleMigrationLockTestsAsync(Path.Combine(root, "stale-migration-lock"));

    await RunChirp3TierMigrationTestsAsync(Path.Combine(root, "chirp3-tier-migration"));
    await RunDictationModeTestsAsync(Path.Combine(root, "dictation-modes"));
    await RunModeNameTakenTestsAsync(Path.Combine(root, "mode-name-taken"));
    await RunModeDeleteFailureCodeTestsAsync(Path.Combine(root, "mode-delete-failure-code"));
    await RunModeDeleteRaceTestsAsync(Path.Combine(root, "mode-delete-race"));
    await RunModeSaveRaceTestsAsync(Path.Combine(root, "mode-save-race"));
    await RunModeDeleteStaleCardTestsAsync(Path.Combine(root, "mode-delete-stale-card"));
    await RunModeEditorSelectionTestsAsync(Path.Combine(root, "mode-editor-selection"));
    await RunPersistentInstructionsUntickTestsAsync(Path.Combine(root, "persistent-instructions-untick"));
    await RunCloudVendorPickerTestsAsync(Path.Combine(root, "cloud-vendor-picker"));
    await RunBlankCloudProviderEditorLoadTestsAsync(Path.Combine(root, "blank-cloud-provider"));
    await RunLegacyCloudProviderFoldTestsAsync(Path.Combine(root, "legacy-cloud-provider-fold"));
    await RunLegacyCloudProviderEditorTestsAsync(Path.Combine(root, "legacy-cloud-provider-editor"));
    await RunCloudPostProcessingModelLoadTestsAsync(Path.Combine(root, "cloud-pp-model-load"));
    await RunShellLanguageRoutingTestsAsync(Path.Combine(root, "shell-language"));
    await RunShellMissingLocalModelStatusTestsAsync(Path.Combine(root, "shell-missing-model"));
    await RunShellCloudBalanceOnLaunchTestsAsync(Path.Combine(root, "shell-cloud-balance"));
    await RunCloudLowCreditTestsAsync();
    RunShellDatabaseOffUiThreadTests(Path.Combine(root, "shell-db-off-ui"));
    await RunLocalEngineVocabularyOnceTestsAsync(Path.Combine(root, "local-vocabulary-once"));
    await RunFileTranscriptionDurationTestsAsync(Path.Combine(root, "file-duration"));
    await RunVocabularyDuplicateTestsAsync(Path.Combine(root, "vocabulary-duplicate"));
    RunUiStatusFailureEventTests();
    await RunVocabularyDeleteEditedRowTestsAsync(Path.Combine(root, "vocabulary-delete-edited"));
    await VocabularyTransferTests.RunAsync(Path.Combine(root, "vocabulary-transfer"));

    var history = new HistoryRepository(database);
    var transcript = new Transcript
    {
        Text = "portable history",
        TranscribedText = "portable history",
        Status = TranscriptStatus.Completed,
        Duration = 1.25,
        Date = new DateTime(2026, 8, 23, 12, 0, 0, DateTimeKind.Utc)
    };
    transcript.WordTimestampsJson = new TranscriptionTimestamps(
        [new(0, 0, 0.5, "portable")],
        [new("portable", 0, 0.5, 0.9)],
        "portable history").ToPersistedJson();
    await history.AddAsync(transcript);
    var persistedTranscript = await history.GetAsync(transcript.Id);
    Assert(persistedTranscript?.Text == "portable history"
        && persistedTranscript.WordTimestampsJson?.Contains("\"basis\":\"raw_text\"", StringComparison.Ordinal) == true,
        "history create/read did not preserve raw-text word timestamps");
    transcript.Text = "updated history";
    Assert(await history.UpdateAsync(transcript), "history update failed");
    Assert((await history.GetAsync(transcript.Id))?.Text == "updated history", "history update did not persist");
    var previousDay = new Transcript
    {
        Text = "previous day",
        Status = TranscriptStatus.Completed,
        Date = new DateTime(2026, 8, 22, 23, 59, 59, DateTimeKind.Utc),
    };
    var nextDay = new Transcript
    {
        Text = "next day",
        Status = TranscriptStatus.Completed,
        Date = new DateTime(2026, 8, 24, 0, 0, 0, DateTimeKind.Utc),
    };
    await history.AddAsync(previousDay);
    await history.AddAsync(nextDay);
    var dateMatches = await history.SearchAsync(
        null,
        new DateTime(2026, 8, 23, 0, 0, 0, DateTimeKind.Utc),
        new DateTime(2026, 8, 24, 0, 0, 0, DateTimeKind.Utc));
    Assert(dateMatches.Count == 1 && dateMatches[0].Id == transcript.Id,
        "history date range did not use inclusive start and exclusive next-day boundaries");
    Assert(await history.DeleteAsync(previousDay.Id) && await history.DeleteAsync(nextDay.Id),
        "history date-filter fixtures were not cleaned up");

    var historyDetails = new HistoryViewModel(history)
    {
        Selected = new Transcript
        {
            Text = "final canonical text",
            TranscribedText = "raw provider text",
            PostProcessedText = "post-processed text",
            Status = TranscriptStatus.Completed,
        },
    };
    Assert(historyDetails.DetailText == "post-processed text"
        && historyDetails.DetailLabel == "Post-processed transcript"
        && historyDetails.HasRawTranscript,
        "history detail did not prefer the explicit final post-processed value");
    historyDetails.ShowRawTranscript = true;
    Assert(historyDetails.DetailText == "raw provider text"
        && historyDetails.DetailLabel == "Raw transcription",
        "history raw transcript toggle did not use TranscribedText");
    historyDetails.Selected = new Transcript
    {
        Text = "legacy final fallback",
        TranscribedText = " ",
        Status = TranscriptStatus.Completed,
    };
    Assert(!historyDetails.ShowRawTranscript && !historyDetails.HasRawTranscript
        && historyDetails.DetailText == "legacy final fallback"
        && historyDetails.DetailLabel == "Final transcript",
        "history detail did not safely fall back when raw/post-processed text was unavailable");
    historyDetails.StartDate = new DateTimeOffset(2026, 8, 24, 0, 0, 0, TimeSpan.Zero);
    historyDetails.EndDate = new DateTimeOffset(2026, 8, 23, 0, 0, 0, TimeSpan.Zero);
    await historyDetails.SearchAsync();
    Assert(historyDetails.Status.ErrorCode == "history.date_range_invalid",
        "history accepted an inverted date range");

    var vocabulary = new VocabularyRepository(database);
    var vocabularyItem = new VocabularyItem { Word = "HyperWhisper", Replacement = "HyperWhisper", SortOrder = 2 };
    await vocabulary.AddAsync(vocabularyItem);
    Assert((await vocabulary.ListAsync()).Single().Id == vocabularyItem.Id, "vocabulary CRUD failed");

    var modes = new ModeRepository(database);
    var mode = new Mode { Name = "Portable", SortOrder = 3, IsDefault = true };
    await modes.UpsertAsync(mode);
    Assert((await modes.ListAsync()).Single().Id == mode.Id, "mode create failed");
    mode.Name = "Portable Updated";
    await modes.UpsertAsync(mode);
    Assert((await modes.ListAsync()).Single().Name == "Portable Updated", "mode update failed");

    var files = new MemoryPrivateFileService();
    var settings = new PortableSettingsService(files, Path.Combine(root, "settings.json"));
    settings.Set("language", "en");
    settings.Set("enabled", true);
    settings.Set("localWhisperBackend", "vulkan");
    settings.Set("allowLocalWhisperCpuFallback", false);
    settings.Set("toggleShortcutModifiers", "Control, Alt");
    settings.Set("toggleShortcutKey", "F9");
    settings.Set("pushToTalkMode", "Modifier");
    settings.Set("pushToTalkModifier", "LeftAlt");
    settings.Set("pushToTalkShortcutModifiers", "None");
    settings.Set("pushToTalkShortcutKey", "");
    settings.Set("pushToTalkDoublePressLock", true);
    settings.Set("autoIncreaseMicVolume", true);
    settings.Set("keepMicrophoneWarm", true);
    settings.Set("audioEnvironmentPolicy", "duck");
    settings.Set("textOutput.pasteResultText", false);
    settings.Set("textOutput.removeFillerWords", true);
    settings.Set("textOutput.autocapitalizeInsert", false);
    settings.Set("textOutput.restoreClipboardAfterPaste", false);
    settings.Set("textOutput.hideFromClipboardHistory", false);
    settings.Set("textOutput.clipboardRestoreDelaySeconds", 2.5d);
    settings.Set("textOutput.storeWordTimestamps", false);
    settings.Set("general.showRecordingWindow", false);
    settings.Set("soundEffectsVolume", 0.375d);
    settings.Set("themeMode", "dark");
    settings.Set("general.launchMinimized", true);
    settings.Set("minimizeToTray", false);
    Assert(settings.Save().IsSuccess, "settings save failed");
    var reloadedSettings = new PortableSettingsService(files, Path.Combine(root, "settings.json"));
    Assert(reloadedSettings.Load().IsSuccess, "settings load failed");
    Assert(reloadedSettings.Get<string>("language") == "en", "settings value did not round-trip");
    var outputSettings = new SettingsViewModel(reloadedSettings);
    outputSettings.Load();
    Assert(!outputSettings.PasteResultText && outputSettings.RemoveFillerWords
        && !outputSettings.AutocapitalizeInsert && !outputSettings.RestoreClipboardAfterPaste
        && !outputSettings.HideFromClipboardHistory
        && !outputSettings.ShowRecordingWindow && outputSettings.ThemeMode == "dark"
        && outputSettings.LaunchMinimized && !outputSettings.MinimizeToTray
        && outputSettings.SoundEffectsVolume == 0.375d
        && !outputSettings.StoreWordTimestamps
        && outputSettings.ClipboardRestoreDelaySeconds == 2.5d,
        "text-output settings did not load from their canonical shared keys");
    outputSettings.CancelShortcutModifiers = outputSettings.ToggleShortcutModifiers;
    outputSettings.CancelShortcutKey = outputSettings.ToggleShortcutKey;
    outputSettings.Save();
    Assert(outputSettings.Status.ErrorCode == "settings.shortcut_conflict"
        && reloadedSettings.Get<string>("cancelShortcutKey") is null,
        "conflicting shortcuts were persisted before validation");
    outputSettings.ResetShortcuts();
    Assert(outputSettings.ToggleShortcutModifiers == "Control, Alt"
        && outputSettings.ToggleShortcutKey == string.Empty
        && outputSettings.CancelShortcutKey == "Escape"
        && outputSettings.ChangeModeShortcutKey == "Period",
        "shortcut reset did not restore Linux parity defaults");
    outputSettings.Save();
    Assert(!outputSettings.Status.HasError
        && reloadedSettings.Get<string>("toggleShortcutKey") == string.Empty,
        "modifier-only default toggle shortcut could not be validated and saved");
    outputSettings.ToggleShortcutModifiers = "Control, Alt";
    outputSettings.ToggleShortcutKey = "F9";
    outputSettings.CancelShortcutModifiers = "None";
    outputSettings.CancelShortcutKey = "Escape";
    outputSettings.PushToTalkMode = "Modifier";
    outputSettings.PushToTalkModifier = "LeftAlt";
    outputSettings.PushToTalkDoublePressLock = true;
    outputSettings.PasteResultText = true;
    outputSettings.RemoveFillerWords = false;
    outputSettings.AutocapitalizeInsert = true;
    outputSettings.RestoreClipboardAfterPaste = true;
    outputSettings.ClipboardRestoreDelaySeconds = 4.5d;
    outputSettings.StoreWordTimestamps = true;
    outputSettings.Save();
    Assert(reloadedSettings.Get("textOutput.pasteResultText", false)
        && !reloadedSettings.Get("textOutput.removeFillerWords", true)
        && reloadedSettings.Get("textOutput.autocapitalizeInsert", false)
        && reloadedSettings.Get("textOutput.restoreClipboardAfterPaste", false)
        && reloadedSettings.Get("textOutput.storeWordTimestamps", false)
        && reloadedSettings.Get("textOutput.clipboardRestoreDelaySeconds", 0d) == 4.5d,
        "text-output settings did not save to their canonical shared keys");
    var restartedOutputSettings = new SettingsViewModel(
        new PortableSettingsService(files, Path.Combine(root, "settings.json")));
    restartedOutputSettings.Load();
    Assert(restartedOutputSettings.StoreWordTimestamps,
        "word-timestamp preference did not survive a settings-service restart");

    var alternateMode = new Mode { Name = "Remembered mode", SortOrder = -1 };
    await modes.UpsertAsync(alternateMode);
    reloadedSettings.Set("selectedModeId", Guid.NewGuid().ToString("D"));
    Assert(reloadedSettings.Save().IsSuccess, "stale selected-mode test setting did not save");
    var modeSelection = new ModesViewModel(modes, reloadedSettings);
    // The Linux tray skips publishing while IsRefreshing, so every list change a reload makes
    // (the Clear and each Add) must happen with it raised, and its drop must be announced.
    var refreshingAtEachChange = new List<bool>();
    var refreshingNotices = new List<bool>();
    modeSelection.Items.CollectionChanged += (_, _) => refreshingAtEachChange.Add(modeSelection.IsRefreshing);
    modeSelection.PropertyChanged += (_, e) =>
    {
        if (e.PropertyName == nameof(ModesViewModel.IsRefreshing)) refreshingNotices.Add(modeSelection.IsRefreshing);
    };
    await modeSelection.RefreshAsync();
    Assert(refreshingAtEachChange.Count > 1 && refreshingAtEachChange.All(value => value),
        "a mode reload changed the list while IsRefreshing was false");
    Assert(refreshingNotices.SequenceEqual(new[] { true, false }) && !modeSelection.IsRefreshing,
        "a mode reload did not announce IsRefreshing rising and then dropping");
    Assert(modeSelection.CloudProviders.Contains("meta", StringComparer.Ordinal),
        "the portable mode editor does not offer the enabled Meta BYOK provider");
    Assert(modeSelection.Selected?.Id == mode.Id,
        "missing selected mode did not prefer the default over sort order");
    modeSelection.Selected = modeSelection.Items.Single(item => item.Id == alternateMode.Id);

    // #494. Linux binds both the Name field's IsEnabled and the sentence beside it to
    // this one property, so a wrong answer here either locks a renameable mode or
    // offers to rename the default. Keyed on the FLAG: `alternateMode` is an ordinary
    // mode and `mode` is the default, and neither is called "Default".
    Assert(!modeSelection.IsDefaultModeSelected,
        "an ordinary mode reports as the default, so Linux would lock a renameable mode");
    modeSelection.Selected = modeSelection.Items.Single(item => item.Id == mode.Id);
    Assert(modeSelection.IsDefaultModeSelected,
        "the default mode does not report as default, so Linux would offer to rename it");
    // Restored: the assertion below reads the selection this persisted.
    modeSelection.Selected = modeSelection.Items.Single(item => item.Id == alternateMode.Id);

    var reloadedModeSelection = new ModesViewModel(modes, reloadedSettings);
    await reloadedModeSelection.RefreshAsync();
    Assert(reloadedModeSelection.Selected?.Id == alternateMode.Id,
        "selected mode did not persist device-locally");
    await modes.DeleteAsync(alternateMode.Id);
    var fallbackModeSelection = new ModesViewModel(modes, reloadedSettings);
    await fallbackModeSelection.RefreshAsync();
    Assert(fallbackModeSelection.Selected?.Id == mode.Id
        && reloadedSettings.Get<string>("selectedModeId") == mode.Id.ToString("D"),
        "missing selected mode did not fall back and repair device-local state");
    // #630: status lines say "1 mode" / "2 modes", not the developer shorthand.
    Assert(Plural.Count(1, "mode", "modes") == "1 mode"
        && Plural.Count(2, "mode", "modes") == "2 modes"
        && Plural.Count(0, "mode", "modes") == "0 modes",
        "Plural.Count did not pick the singular for exactly one and the plural otherwise");
    Assert(fallbackModeSelection.Items.Count == 1 && fallbackModeSelection.Status.Message == "1 mode",
        $"the Modes status after loading one mode read '{fallbackModeSelection.Status.Message}' (#630)");

    var backupService = new ApplicationBackupService(database, reloadedSettings);
    var exported = await backupService.ExportAsync();
    Assert(exported.Contains("Portable Updated", StringComparison.Ordinal), "backup omitted modes");
    Assert(exported.Contains("HyperWhisper", StringComparison.Ordinal), "backup omitted vocabulary");
    var exportedSettings = JsonNode.Parse(exported)!["settings"]!["textOutput"]!;
    Assert(exportedSettings["pasteResultText"]!.GetValue<bool>()
        && !exportedSettings["removeFillerWords"]!.GetValue<bool>()
        && exportedSettings["autocapitalizeInsert"]!.GetValue<bool>()
        && exportedSettings["restoreClipboardAfterPaste"]!.GetValue<bool>()
        && exportedSettings["storeWordTimestamps"]!.GetValue<bool>()
        && exportedSettings["clipboardRestoreDelaySeconds"]!.GetValue<double>() == 4.5d,
        "universal backup omitted canonical text-output settings");
    var exportedLinuxSettings = JsonNode.Parse(exported)!["platformExtensions"]!["linux"]!["settings"]!;
    Assert(exportedLinuxSettings["cancelShortcutKey"]!.GetValue<string>() == "Escape"
        && exportedLinuxSettings["changeModeShortcutKey"]!.GetValue<string>() == "Period"
        && exportedLinuxSettings["soundEffectsVolume"]!.GetValue<double>() == 0.375d
        && !exported.Contains("selectedModeId", StringComparison.Ordinal),
        "Linux backup did not map shortcut settings or exported device-local mode selection");
    // Streaming mode was removed: a new export carries no streaming block and no streaming shortcut.
    Assert(JsonNode.Parse(exported)!["settings"]!["streaming"] is null
        && exportedLinuxSettings["streamingShortcutKey"] is null
        && exportedLinuxSettings["streamingShortcutModifiers"] is null,
        "a new Linux backup still exported the removed streaming settings");
    Assert(!exported.Contains("apiKeys", StringComparison.Ordinal), "backup exported an API-key container without explicit opt-in");
    // #2153: an export with plaintext API keys is owner-only (0600), new file or overwrite.
    if (!OperatingSystem.IsWindows())
    {
        var keyStore = new MemoryCredentialStore();
        keyStore.Write("HyperWhisper", "OpenAIApiKey", "sk-test-backup-mode"u8);
        var keyBackup = new BackupViewModel(new ApplicationBackupService(database, reloadedSettings, keyStore))
        {
            ExportCredentials = true,
            PlaintextCredentialExportAcknowledged = true
        };
        const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var newBackupPath = Path.Combine(root, "keys-new.hwbackup");
        keyBackup.Path = newBackupPath;
        await keyBackup.ExportAsync();
        Assert(!keyBackup.Status.HasError && File.ReadAllText(newBackupPath).Contains("sk-test-backup-mode", StringComparison.Ordinal),
            $"API-key backup export to a new file failed: {keyBackup.Status.ErrorCode}");
        Assert(File.GetUnixFileMode(newBackupPath) == ownerOnly,
            $"new API-key backup was written {File.GetUnixFileMode(newBackupPath)}, not owner-only");
        var existingBackupPath = Path.Combine(root, "keys-existing.hwbackup");
        await File.WriteAllTextAsync(existingBackupPath, new string('x', 64 * 1024));
        File.SetUnixFileMode(existingBackupPath, ownerOnly | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        keyBackup.Path = existingBackupPath;
        await keyBackup.ExportAsync();
        Assert(File.GetUnixFileMode(existingBackupPath) == ownerOnly,
            $"overwritten API-key backup stayed {File.GetUnixFileMode(existingBackupPath)}, not owner-only");
        var overwritten = File.ReadAllText(existingBackupPath);
        Assert(!overwritten.Contains("xxxx", StringComparison.Ordinal)
            && JsonNode.Parse(overwritten)?["apiKeys"]?["openai"]?.GetValue<string>() == "sk-test-backup-mode",
            "overwriting a longer existing backup left stale bytes behind");
    }
    var nonIntegerVersion = JsonNode.Parse(exported)!.AsObject();
    nonIntegerVersion["schemaVersion"] = "2";
    Assert((await backupService.ImportAsync(nonIntegerVersion.ToJsonString())).Error?.Code == "backup.unsupported_version",
        "non-integer schemaVersion escaped structured validation");
    // #2115: `2.0` is schemaVersion 2 by value (the core's `integral_i64`); `2.5` and `3.0` are not.
    string WithRawSchemaVersion(string raw)
    {
        var document = JsonNode.Parse(exported)!.AsObject();
        document["schemaVersion"] = JsonNode.Parse(raw);
        return document.ToJsonString();
    }
    var wholeFloatVersion = WithRawSchemaVersion("2.0");
    Assert(wholeFloatVersion.Contains("\"schemaVersion\":2.0", StringComparison.Ordinal),
        "the #2115 fixture lost its 2.0 literal");
    var wholeFloatInspect = backupService.Inspect(wholeFloatVersion);
    Assert(wholeFloatInspect.IsSuccess && wholeFloatInspect.Value!.SchemaVersion == 2,
        $"a backup with schemaVersion 2.0 was refused by Inspect: {wholeFloatInspect.Error?.Code} {wholeFloatInspect.Error?.Message}");
    var wholeFloatImport = await backupService.ImportAsync(wholeFloatVersion);
    Assert(wholeFloatImport.IsSuccess,
        $"a backup with schemaVersion 2.0 was refused by import: {wholeFloatImport.Error?.Code} {wholeFloatImport.Error?.Message}");
    Assert(backupService.Inspect(WithRawSchemaVersion("2.5")).Error?.Code == "backup.unsupported_version",
        "a fractional schemaVersion 2.5 was accepted");
    Assert(backupService.Inspect(WithRawSchemaVersion("3.0")).Error?.Code == "backup.unsupported_version",
        "schemaVersion 3.0 was accepted");
    // The same by-value read covers every field the schema types "integer" (sortOrder, postProcessingMode).
    var wholeFloatFields = JsonNode.Parse(wholeFloatVersion)!.AsObject();
    var wholeFloatMode = wholeFloatFields["modes"]!.AsArray()[0]!.AsObject();
    wholeFloatMode["sortOrder"] = JsonNode.Parse("0.0");
    wholeFloatMode["postProcessingMode"] = JsonNode.Parse("0.0");
    wholeFloatFields["vocabulary"]!.AsArray()[0]!["sortOrder"] = JsonNode.Parse("1.0");
    wholeFloatFields["settings"]!["advanced"]!["typingSpeedWPM"] = JsonNode.Parse("61.0");
    var wholeFloatFieldsImport = await backupService.ImportAsync(wholeFloatFields.ToJsonString());
    Assert(wholeFloatFieldsImport.IsSuccess,
        $"a backup with whole-float sortOrder / postProcessingMode was refused: {wholeFloatFieldsImport.Error?.Code} {wholeFloatFieldsImport.Error?.Message}");
    Assert(reloadedSettings.Get<int>("advanced.typingSpeedWPM") == 61,
        "a whole-float typingSpeedWPM 61.0 was not stored as the integer 61");
    // #2616: a schema-valid integer no Int32 read accepts is dropped, so the live value stays readable.
    foreach (var outOfRange in new[] { "3000000000", "-3000000000" })
    {
        var outOfRangeSettings = JsonNode.Parse(wholeFloatFields.ToJsonString())!.AsObject();
        outOfRangeSettings["settings"]!["advanced"]!["typingSpeedWPM"] = JsonNode.Parse(outOfRange);
        var outOfRangeImport = await backupService.ImportAsync(outOfRangeSettings.ToJsonString());
        Assert(outOfRangeImport.IsSuccess,
            $"a backup with typingSpeedWPM {outOfRange} was refused: {outOfRangeImport.Error?.Code} {outOfRangeImport.Error?.Message}");
        Assert(reloadedSettings.Get<int>("advanced.typingSpeedWPM") == 61,
            $"typingSpeedWPM {outOfRange} replaced the live value 61 instead of being dropped");
    }
    // #2945: the integers of the Linux slice are read by value too; a fraction is still refused.
    foreach (var (key, raw, whole) in new[] { ("autoDeleteDaysOld", "14.0", 14), ("localApiPort", "51672.0", 51672) })
    {
        var wholeFloatSlice = JsonNode.Parse(exported)!.AsObject();
        wholeFloatSlice["platformExtensions"]!["linux"]!["settings"]![key] = JsonNode.Parse(raw);
        var wholeFloatSliceImport = await backupService.ImportAsync(wholeFloatSlice.ToJsonString());
        Assert(wholeFloatSliceImport.IsSuccess,
            $"a backup with Linux {key} {raw} was refused: {wholeFloatSliceImport.Error?.Code} {wholeFloatSliceImport.Error?.Message}");
        Assert(reloadedSettings.Get<int>(key) == whole, $"Linux {key} {raw} was not stored as the integer {whole}");
        wholeFloatSlice["platformExtensions"]!["linux"]!["settings"]![key] = JsonNode.Parse("14.5");
        Assert((await backupService.ImportAsync(wholeFloatSlice.ToJsonString())).Error?.Code == "backup.invalid_settings",
            $"a fractional Linux {key} 14.5 was accepted");
    }
    await AutoDeleteUnitTests.RunAsync(reloadedSettings, backupService);
    var fractionalSortOrder = JsonNode.Parse(exported)!.AsObject();
    fractionalSortOrder["vocabulary"]!.AsArray()[0]!["sortOrder"] = JsonNode.Parse("1.5");
    Assert(backupService.Inspect(fractionalSortOrder.ToJsonString()).IsFailure, "a fractional vocabulary sortOrder 1.5 was accepted");
    var extendedBackup = JsonNode.Parse(exported)!.AsObject();
    var extensionSlices = extendedBackup["platformExtensions"]!.AsObject();
    extensionSlices["windows"] = new JsonObject { ["futureWindows"] = 17 };
    extensionSlices["macos"] = new JsonObject { ["futureMac"] = "keep" };
    extensionSlices["linux"]!["futureLinux"] = true;
    exported = extendedBackup.ToJsonString();

    Assert(await history.DeleteAsync(transcript.Id), "history delete failed");
    Assert(await vocabulary.DeleteAsync(vocabularyItem.Id), "vocabulary delete failed");
    Assert(await modes.DeleteAsync(mode.Id), "mode delete failed");
    reloadedSettings.Set("language", "fr");
    files.FailWrites = true;
    Assert((await backupService.ImportAsync(exported)).IsFailure, "backup import ignored a settings write failure");
    Assert(await history.GetAsync(transcript.Id) is null, "failed backup import committed history");
    Assert((await vocabulary.ListAsync()).Count == 0, "failed backup import committed vocabulary");
    Assert((await modes.ListAsync()).Count == 0, "failed backup import committed modes");
    Assert(reloadedSettings.Get<string>("language") == "fr", "failed backup import changed in-memory settings");
    files.FailWrites = false;
    Assert((await backupService.ImportAsync(exported)).IsSuccess, "backup import failed");
    Assert(await history.GetAsync(transcript.Id) is null, "universal-v2 backup unexpectedly invented transcript history");
    Assert((await vocabulary.ListAsync()).Single().Word == "HyperWhisper", "backup did not restore vocabulary");
    Assert((await modes.ListAsync()).Single().Name == "Portable Updated", "backup did not restore modes");
    Assert(reloadedSettings.Get<string>("language") == "en", "backup did not restore settings");
    Assert(reloadedSettings.Get<string>("toggleShortcutKey") == "F9"
        && reloadedSettings.Get<string>("localWhisperBackend") == "vulkan"
        && !reloadedSettings.Get<bool>("allowLocalWhisperCpuFallback")
        && reloadedSettings.Get<string>("pushToTalkMode") == "Modifier"
        && reloadedSettings.Get<bool>("pushToTalkDoublePressLock")
        && reloadedSettings.Get<bool>("autoIncreaseMicVolume")
        && reloadedSettings.Get<bool>("keepMicrophoneWarm")
        && reloadedSettings.Get<string>("audioEnvironmentPolicy") == "duck"
        && reloadedSettings.Get<bool>("textOutput.pasteResultText")
        && !reloadedSettings.Get<bool>("textOutput.removeFillerWords")
        && reloadedSettings.Get<bool>("textOutput.autocapitalizeInsert")
        && reloadedSettings.Get<bool>("textOutput.restoreClipboardAfterPaste")
        && reloadedSettings.Get<bool>("textOutput.storeWordTimestamps")
        && reloadedSettings.Get<double>("textOutput.clipboardRestoreDelaySeconds") == 4.5d,
        "backup did not restore Linux interaction and audio settings");
    var reexported = JsonNode.Parse(await backupService.ExportAsync())!.AsObject()["platformExtensions"]!.AsObject();
    Assert(reexported["windows"]?["futureWindows"]?.GetValue<int>() == 17
        && reexported["macos"]?["futureMac"]?.GetValue<string>() == "keep"
        && reexported["linux"]?["futureLinux"]?.GetValue<bool>() == true,
        "backup did not preserve unknown Linux and foreign platform extensions");
    var malformedSettingsBackup = JsonNode.Parse(await backupService.ExportAsync())!.AsObject();
    malformedSettingsBackup["platformExtensions"]!["linux"]!["settings"]!["language"] = 42;
    var modesBeforeMalformedImport = (await modes.ListAsync()).Select(item => (item.Id, item.Name)).ToArray();
    var malformedResult = await backupService.ImportAsync(malformedSettingsBackup.ToJsonString());
    Assert(malformedResult.IsFailure && malformedResult.Error?.Code == "backup.invalid_settings",
        "malformed Linux setting did not produce a structured failure");
    Assert(reloadedSettings.Get<string>("language") == "en"
        && modesBeforeMalformedImport.SequenceEqual((await modes.ListAsync()).Select(item => (item.Id, item.Name))),
        "malformed Linux setting partially changed settings or database records");

    var externalAudio = Path.Combine(Path.GetDirectoryName(root)!, $"external-{Guid.NewGuid():N}.wav");
    await File.WriteAllBytesAsync(externalAudio, [7, 8, 9]);
    var externalTranscript = new Transcript { Text = "external", Status = TranscriptStatus.Completed, AudioFilePath = externalAudio };
    await history.AddAsync(externalTranscript);
    var safeDeletion = await new HistoryRepository(database, paths).DeleteAsync(externalTranscript.Id, deleteAudio: true);
    Assert(safeDeletion.TranscriptDeleted && !safeDeletion.AudioDeleted && File.Exists(externalAudio),
        "history deletion erased caller-owned external audio");
    File.Delete(externalAudio);

    var sourceAudio = Path.Combine(root, "source.mp3");
    await File.WriteAllBytesAsync(sourceAudio, [7, 8, 9]);
    var fakeNormalizer = new FakeAudioNormalizer();
    var importedAudio = await new DurableAudioImportService(
        new AcceptPrivateFileService(), paths, normalizer: fakeNormalizer).ImportAsync(sourceAudio);
    Assert(importedAudio.IsSuccess && Path.GetExtension(importedAudio.Value!) == ".wav" && fakeNormalizer.Calls == 1,
        "durable audio importer did not delegate to canonical audio normalization");
    var movingPaths = new MovingPaths(Path.Combine(root, "moving"));
    var importDuringChange = await new DurableAudioImportService(new AcceptPrivateFileService(), movingPaths,
        normalizer: new FakeAudioNormalizer(() => movingPaths.RecordingsDirectory = Path.Combine(root, "folder-two"))).ImportAsync(sourceAudio);
    Assert(importDuringChange.IsSuccess && File.Exists(importDuringChange.Value!),
        "choosing another recordings folder during an import lost the import");
    var movingHistory = new HistoryRepository(database, movingPaths);
    var absentPaths = new MovingPaths(root) { RecordingsDirectory = Path.Combine(root, "absent-drive", "recordings") };
    await new CrashAudioRecoveryService(absentPaths, movingHistory, () => null).RecoverAsync();
    Assert(!Directory.Exists(Path.Combine(root, "absent-drive")), "the start of the app made the folder of an absent drive");
    var recorder = new HistoryRepository(database, movingPaths);
    var folderThree = Path.Combine(root, "folder-three");
    foreach (var (recorded, next) in new[] { (movingPaths.RecordingsDirectory, folderThree), (folderThree, Path.Combine(root, "folder-four")) })
    {
        Directory.CreateDirectory(recorded);
        var ownAudio = Path.Combine(recorded, "own.wav");
        await File.WriteAllBytesAsync(ownAudio, [1]);
        var ownRow = new Transcript { Text = "own", Status = TranscriptStatus.Completed, AudioFilePath = ownAudio };
        await recorder.AddAsync(ownRow);
        movingPaths.RecordingsDirectory = next;
        Assert((await movingHistory.DeleteAsync(ownRow.Id, deleteAudio: true)).AudioDeleted && !File.Exists(ownAudio),
            "deleting a recording left its audio in the folder chosen before");
    }
    var externalNormalized = Path.Combine(Path.GetDirectoryName(root)!, $"external-normalized-{Guid.NewGuid():N}.wav");
    await File.WriteAllBytesAsync(externalNormalized, new byte[48]);
    var escapedImport = await new DurableAudioImportService(
        new AcceptPrivateFileService(), paths, normalizer: new EscapingAudioNormalizer(externalNormalized)).ImportAsync(sourceAudio);
    Assert(escapedImport.Error?.Code == "audio_import.invalid_output_path" && File.Exists(externalNormalized),
        "durable audio importer accepted or deleted a normalizer path outside app-owned storage");
    File.Delete(externalNormalized);

    // #1190: a sidebar click during a recording reset the status bar to "Ready" under a live overlay.
    var recordingActive = false;
    using (var recordingShell = new HyperWhisper.PortableApplication.ViewModels.ApplicationShellViewModel(
        database, reloadedSettings, isRecordingActive: () => recordingActive))
    {
        await recordingShell.InitializeAsync();
        recordingActive = true;
        recordingShell.Status.Success("Recording…");
        foreach (var page in new[] { "home", "history", "vocabulary", "modes", "settings", "backup" })
        {
            recordingShell.Navigate(page);
            Assert(recordingShell.Status.Message == "Recording…" && recordingShell.CurrentPage != null,
                $"navigating to {page} during a recording replaced the recording status with '{recordingShell.Status.Message}'");
        }
        recordingActive = false;
        recordingShell.Navigate("home");
        Assert(recordingShell.Status.Message == "Ready", "navigation while idle no longer resets the status to Ready");
    }

    using (var shell = new HyperWhisper.PortableApplication.ViewModels.ApplicationShellViewModel(
        database, reloadedSettings, localWhisperRuntimeStatus: "Local Whisper (Vulkan; no CPU fallback)"))
    {
        await shell.InitializeAsync();
        Assert(!shell.Status.HasError, $"shell initialization failed: {shell.Status.ErrorCode}");
        foreach (var page in new[] { "home", "history", "vocabulary", "modes", "settings", "backup" })
        {
            shell.Navigate(page);
            Assert(shell.CurrentPage != null && shell.PageTitle.Length > 0, $"navigation failed for {page}");
        }

        await shell.History.DeleteAsync(null);
        Assert(shell.History.Status.ErrorCode == "history.no_selection", "history did not expose a structured selection failure");
        shell.Vocabulary.Word = " ";
        await shell.Vocabulary.AddAsync();
        Assert(shell.Vocabulary.Status.ErrorCode == "vocabulary.word_required", "vocabulary accepted an empty term");
        // #634: loading a row into the pill clears the empty-term error, and so does typing.
        shell.Vocabulary.Selected = (await vocabulary.ListAsync()).First();
        Assert(!shell.Vocabulary.HasInputError && shell.Vocabulary.InputError.Length == 0,
            "the empty-term error survived editing a row (#634)");
        shell.Vocabulary.Selected = null;
        shell.Vocabulary.Word = string.Empty;
        shell.Vocabulary.Replacement = string.Empty;
        await shell.Vocabulary.AddAsync();
        shell.Vocabulary.Word = "a";
        Assert(!shell.Vocabulary.HasInputError, "the empty-term error survived typing a word (#634)");
        shell.Vocabulary.Word = string.Empty;
        // #634: a failed save of an edited row leaves it selected; loading that same row again
        // still clears the error and reloads its word.
        var editedRow = (await vocabulary.ListAsync()).First();
        shell.Vocabulary.Selected = editedRow;
        shell.Vocabulary.Word = string.Empty;
        await shell.Vocabulary.AddAsync();
        Assert(shell.Vocabulary.Status.ErrorCode == "vocabulary.word_required", "an emptied row was saved (#634)");
        // The Linux page stays in edit mode on a refused save because the row stays selected:
        // the next save is that row's update, never a silent rename from an "Add word" chip.
        Assert(ReferenceEquals(shell.Vocabulary.Selected, editedRow), "a refused save dropped the edited row (#634)");
        shell.Vocabulary.Selected = editedRow;
        Assert(!shell.Vocabulary.HasInputError && shell.Vocabulary.Word == editedRow.Word,
            "re-editing the same row kept the error or an empty pill (#634)");
        shell.Vocabulary.Selected = null;
        shell.Vocabulary.Word = string.Empty;
        shell.Vocabulary.Replacement = string.Empty;

        // #1777: a pasted multi-line text is one word per non-empty line, and a snippet's
        // replacement keeps its line break. Read back from the database, then removed so the
        // vocabulary checks below see the list they expect.
        var pastedBefore = (await vocabulary.ListAsync()).Select(item => item.Id).ToHashSet();
        shell.Vocabulary.Word = "alpha\nbeta\r\n\n  gamma ";
        shell.Vocabulary.Replacement = string.Empty;
        await shell.Vocabulary.AddAsync();
        shell.Vocabulary.Word = "sig";
        shell.Vocabulary.Replacement = "Best,\nRay";
        await shell.Vocabulary.AddAsync();
        var pasted = (await vocabulary.ListAsync()).Where(item => !pastedBefore.Contains(item.Id)).ToList();
        Assert(!shell.Vocabulary.Status.HasError
            && pasted.Select(item => item.Word).Order(StringComparer.Ordinal).SequenceEqual(["alpha", "beta", "gamma", "sig"])
            && pasted.All(item => !VocabularyWords.HasLineBreak(item.Word)),
            $"a pasted multi-line vocabulary text was not saved one word per line (#1777): {string.Join(" | ", pasted.Select(item => item.Word))}");
        Assert(pasted.Single(item => item.Word == "sig").Replacement == "Best,\nRay",
            "a snippet replacement lost its line break (#1777)");
        var multiLineRefused = false;
        try { _ = await vocabulary.UpsertAsync(new VocabularyItem { Word = "line1\nline2" }); }
        catch (ArgumentException) { multiLineRefused = true; }
        Assert(multiLineRefused, "the vocabulary store accepted a word with a line break inside it (#1777)");
        foreach (var item in pasted) Assert(await vocabulary.DeleteAsync(item.Id), $"could not remove the pasted test word {item.Word}");
        await shell.Vocabulary.RefreshAsync();
        shell.Modes.Selected = null;
        shell.Modes.Name = "";
        await shell.Modes.SaveAsync();
        Assert(shell.Modes.Status.ErrorCode == "modes.name_required", "modes accepted an empty name");
        shell.Modes.Selected = shell.Modes.Items.First();
        shell.Modes.LocalPostProcessingEnabled = true;
        shell.Modes.LocalPostProcessingModel = "../escape.gguf";
        await shell.Modes.SaveAsync();
        Assert(shell.Modes.Status.ErrorCode == "modes.local_llm_model_required",
            "modes accepted a local LLM path outside the models directory");
        shell.Modes.LocalPostProcessingModel = "local-test.gguf";
        Assert(shell.Modes.Status.ErrorCode == "modes.local_llm_model_required",
            "editing a field cleared the error the user is fixing");
        shell.Modes.UserPromptEnabled = true;
        shell.Modes.UserSystemPrompt = new string('p', 8001);
        await shell.Modes.SaveAsync();
        Assert(shell.Modes.Status.ErrorCode == "modes.prompt_too_long",
            "modes accepted a system prompt over the 8,000-character limit");
        shell.Modes.UserSystemPrompt = new string('p', 8000);
        await shell.Modes.SaveAsync();
        Assert((await new ModeRepository(database).ListAsync()).Single().UserSystemPrompt?.Length == 8000,
            "mode editor refused or cut a system prompt at the 8,000-character limit (#1488)");
        shell.Modes.UserSystemPrompt = "Keep the dictated wording.";
        await shell.Modes.SaveAsync();
        // #632: the editor footer binds Modes.Status. A `Mode saved` must not sit beside a
        // pending rename, nor greet the next dialog the editor opens.
        Assert(shell.Modes.Status.Message == "Mode saved" && !shell.Modes.Status.HasError,
            $"a valid save reported '{shell.Modes.Status.Message}'");
        var savedName = shell.Modes.Name;
        shell.Modes.Name = "Renamed Mode";
        Assert(shell.Modes.Status.Message.Length == 0,
            $"an unsaved rename still shows '{shell.Modes.Status.Message}' (#632)");
        shell.Modes.Name = savedName;
        await shell.Modes.SaveAsync();
        Assert(shell.Modes.Status.Message == "Mode saved", "the re-save did not report Mode saved");
        shell.Modes.ReloadSelected();
        Assert(shell.Modes.Status.Message == "Mode saved", "reloading the saved mode counted as an edit");
        shell.Modes.BeginEditorSession();
        Assert(shell.Modes.Status.Message.Length == 0 && !shell.Modes.Status.HasError,
            $"a freshly opened editor shows '{shell.Modes.Status.Message}' (#632)");
        // Opening the editor must keep an outstanding settings error.
        shell.Modes.Status.Failure("settings.write_failed", "The selected mode could not be remembered on this device.");
        shell.Modes.BeginEditorSession();
        Assert(shell.Modes.Status.ErrorCode == "settings.write_failed",
            "opening the editor hid the error from persisting the selected mode");
        shell.Modes.EndEditorSession();
        Assert(shell.Modes.Status.Message.Length == 0 && !shell.Modes.Status.HasError,
            $"a discarded editor left '{shell.Modes.Status.Message}' for the next dialog");
        var localMode = (await new ModeRepository(database).ListAsync()).Single();
        Assert(localMode.PostProcessingMode == 2
            && localMode.PostProcessingProvider == "local_llm"
            && localMode.LocalPostProcessingModel == "local-test.gguf"
            && localMode.UserSystemPrompt == "Keep the dictated wording.",
            "mode editor did not persist credential-free local LLM configuration");
        shell.Modes.Selected = null;
        shell.Modes.Name = "Cloud medical";
        shell.Modes.ProviderType = "cloud";
        shell.Modes.CloudProvider = "hyperwhisper";
        shell.Modes.CloudAccuracyTier = "azureMaiTranscribe";
        shell.Modes.CloudDomain = "medical";
        shell.Modes.TranscriptionModel = "mai-1.5";
        shell.Modes.GeminiPrompt = "Verbatim medical transcription";
        shell.Modes.CustomVocabulary = "HyperWhisper, Ray, ray";
        shell.Modes.EnableScreenOcr = true;
        await shell.Modes.SaveAsync();
        var cloudMode = (await new ModeRepository(database).ListAsync()).Single(item => item.Name == "Cloud medical");
        Assert(cloudMode.CloudProvider == "hyperwhisper" && cloudMode.CloudAccuracyTier == "azureMaiTranscribe"
            && cloudMode.CloudTranscriptionDomain == "medical" && cloudMode.CloudTranscriptionModel == "mai-1.5"
            && cloudMode.CustomVocabulary?.Count == 2 && cloudMode.EnableScreenOCR,
            "new cloud mode did not persist routing and context fields");

        // A cloud mode created straight from the HyperWhisper Cloud segment: the type never
        // changes, so the ProviderType setter's local-id guard never runs and TranscriptionModel
        // is still at its on-device default. That default used to be saved as the mode's cloud
        // model, putting a local Whisper id on a cloud mode.
        shell.Modes.Selected = null;
        shell.Modes.Name = "Cloud default model";
        shell.Modes.IsHwCloudSource = true;
        shell.Modes.TranscriptionModel = "base";
        await shell.Modes.SaveAsync();
        var defaultCloudMode = (await new ModeRepository(database).ListAsync())
            .Single(item => item.Name == "Cloud default model");
        Assert(defaultCloudMode.CloudTranscriptionModel is null,
            $"a cloud mode was saved with the local model id '{defaultCloudMode.CloudTranscriptionModel}'");

        // The model combo went blank on an engine switch because this rebuilt a new list on every
        // read and Avalonia clears SelectedItem whenever ItemsSource is a different instance.
        shell.Modes.Selected = null;
        shell.Modes.IsOnDeviceSource = true;
        shell.Modes.LocalEngine = "whisper";
        var whisperModels = shell.Modes.LocalModels;
        Assert(ReferenceEquals(whisperModels, shell.Modes.LocalModels),
            "LocalModels handed back a new list instance for an unchanged engine");
        shell.Modes.LocalEngine = "parakeet";
        Assert(!ReferenceEquals(whisperModels, shell.Modes.LocalModels),
            "LocalModels did not rebuild when the engine changed");

        // Issue #645: picking any entry in the Linux Cloud Model combo killed the process. A mode
        // saved with an id the vendor's catalog does not list keeps that id visible, appended after
        // the vendor's own models, exactly as Windows keeps the saved selection visible rather than
        // falling through to index 0 (ModeEditorWindow.Load.cs:199-215). Keying the cached list on
        // the CURRENT model id dropped that entry the instant the combo committed a selection, and
        // Avalonia's selection model then read the clicked index out of the now-shorter list.
        //
        // The dialog binds ItemsSource straight to CloudModels (ModeEditorWindow.axaml:147-148), so
        // every PropertyChanged for it is a re-read of the getter — including the ones raised while
        // LoadEditorFrom is still half-way through its fields. Nothing re-reads a property in a
        // headless harness, so stand in for the binding here: without this, a pin taken inside the
        // getter is invisible to the suite and the assertions below cannot see the fault at all.
        var cloudModelsReads = 0;
        void ReadCloudModelsLikeTheBinding(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (!string.Equals(args.PropertyName, nameof(shell.Modes.CloudModels), StringComparison.Ordinal)) return;
            cloudModelsReads++;
            _ = shell.Modes.CloudModels;
        }
        shell.Modes.PropertyChanged += ReadCloudModelsLikeTheBinding;

        // THE INVARIANT THE VENDOR PATH BREAKS, and the one nothing asserted in review round 1.
        // ModeEditorWindow.axaml:147-148 binds ItemsSource to CloudModels and SelectedItem to
        // CloudTranscriptionModel. A selection that is not an ELEMENT of the list is one Avalonia
        // clears; the CloudTranscriptionModel proxy then refuses the null write-back, so the combo
        // reads blank while the field underneath keeps the old vendor's id — and SaveAsync, which
        // strips only LOCAL ids, persists that id under the new vendor with a `Mode saved` status.
        //
        // Empty is the one legal exception, and only together: two vendor ids in CloudProviders
        // have no BYOK model in the shared catalog (microsoftazurespeech resolves to azure-mai,
        // which is not byokEligible; googlespeech has no catalog vendor). An empty combo beside an empty
        // selection saves null, which is what an implicit model means. An empty combo beside a
        // DANGLING selection is the state this asserts against.
        void AssertCloudSelectionIsListed(string where)
        {
            var list = shell.Modes.CloudModels;
            var selected = shell.Modes.CloudTranscriptionModel ?? string.Empty;
            var ok = list.Count == 0 ? selected.Length == 0 : list.Contains(selected, StringComparer.Ordinal);
            Assert(ok, $"after {where} the Cloud Model combo's selection '{selected}' is not an element "
                + $"of its own ItemsSource [{string.Join(", ", list)}] (issue #645)");
        }

        // Two BYOK modes on the SAME vendor, differing in language and in whether their model id is
        // in that vendor's catalog: one mode is the pin, the other proves the pin does not leak.
        shell.Modes.Selected = null;
        shell.Modes.Name = "Byok legacy model";
        shell.Modes.Language = "en";
        shell.Modes.CloudProvider = "openai";
        shell.Modes.ProviderType = "cloud";
        shell.Modes.TranscriptionModel = "whisper-1-legacy";
        await shell.Modes.SaveAsync();
        shell.Modes.Selected = null;
        shell.Modes.Name = "Byok catalog model";
        shell.Modes.Language = "fr";
        shell.Modes.CloudProvider = "openai";
        shell.Modes.ProviderType = "cloud";
        shell.Modes.TranscriptionModel = "gpt-4o-transcribe";
        await shell.Modes.SaveAsync();
        var legacyByokMode = shell.Modes.Items.Single(item => item.Name == "Byok legacy model");
        var catalogByokMode = shell.Modes.Items.Single(item => item.Name == "Byok catalog model");
        Assert(legacyByokMode.CloudTranscriptionModel == "whisper-1-legacy"
            && catalogByokMode.CloudTranscriptionModel == "gpt-4o-transcribe",
            "a BYOK mode did not persist its cloud model id");

        shell.Modes.Selected = legacyByokMode;
        var byokModels = shell.Modes.CloudModels;
        Assert(byokModels.Count > 1 && byokModels[^1] == "whisper-1-legacy"
            && byokModels.Take(byokModels.Count - 1).Contains("gpt-4o-transcribe", StringComparer.Ordinal),
            "CloudModels did not append the loaded mode's out-of-catalog model id after the vendor's own models");
        Assert(ReferenceEquals(byokModels, shell.Modes.CloudModels),
            "CloudModels handed back a new list instance for an unchanged vendor and model");
        shell.Modes.CloudTranscriptionModel = byokModels[0];
        Assert(ReferenceEquals(byokModels, shell.Modes.CloudModels),
            "CloudModels changed instance while the combo committed a selection; the shorter list "
            + "takes the Avalonia selection model out of range (issue #645)");
        shell.Modes.CloudTranscriptionModel = "whisper-1-legacy";
        Assert(ReferenceEquals(byokModels, shell.Modes.CloudModels),
            "CloudModels changed instance when the combo re-selected the pinned id (issue #645)");

        // Round 1 of this fix derived the pin inside the getter, from whatever TranscriptionModel
        // held at the instant of a read. Loading the next mode then re-pinned the OUTGOING mode's
        // id: the language assignment notifies, the notification re-reads CloudModels, and the
        // model field is still the previous mode's. The pin is derived once, after the fields.
        shell.Modes.Selected = catalogByokMode;
        var catalogModeModels = shell.Modes.CloudModels;
        Assert(!catalogModeModels.Contains("whisper-1-legacy", StringComparer.Ordinal)
            && catalogModeModels.Contains("gpt-4o-transcribe", StringComparer.Ordinal),
            "CloudModels offered the previously loaded mode's out-of-catalog id under the next mode");
        // An id the vendor DOES list is selected, never pinned. Without the membership test in
        // ApplyLoadedCloudModel every loaded mode pins its own model and the combo draws that model
        // twice — once from the catalog with its display name, once from the pin as a raw id.
        Assert(catalogModeModels.Distinct(StringComparer.Ordinal).Count() == catalogModeModels.Count,
            "CloudModels pinned a model the vendor already lists, so the combo offers it twice");
        AssertCloudSelectionIsListed("loading a BYOK mode whose model is in its vendor's catalog");

        // A vendor change releases the pin, and moves the SELECTION onto the new vendor's first
        // model — Windows refills its combo with no preferred id on a provider change
        // (ModeEditorWindow.xaml.cs:615-617 → :724) and ends at SelectedIndex = 0 (:532-534).
        // Keeping the old id selected leaves it outside ItemsSource and SaveAsync, which strips
        // only LOCAL ids, then writes one vendor's model under another.
        shell.Modes.Selected = legacyByokMode;
        Assert(shell.Modes.CloudModels.Contains("whisper-1-legacy", StringComparer.Ordinal),
            "CloudModels lost the loaded mode's out-of-catalog model id");
        shell.Modes.CloudProvider = "deepgram";
        var deepgramModels = shell.Modes.CloudModels;
        Assert(deepgramModels.Contains("nova-3-general", StringComparer.Ordinal)
            && !deepgramModels.Contains("whisper-1-legacy", StringComparer.Ordinal)
            && deepgramModels.Distinct(StringComparer.Ordinal).Count() == deepgramModels.Count,
            "CloudModels kept the previous vendor's pinned model id after the vendor changed");
        AssertCloudSelectionIsListed("changing the vendor from openai to deepgram");
        Assert(shell.Modes.CloudTranscriptionModel == deepgramModels[0],
            "a vendor change did not move the model selection to the new vendor's first model, as "
            + "Windows does with CloudModelCombo.SelectedIndex = 0");
        // Save it: the whole point of moving the selection is that the row cannot be written with
        // the previous vendor's model id and a `Mode saved` status.
        await shell.Modes.SaveAsync();
        Assert(legacyByokMode.CloudProvider == "deepgram"
            && legacyByokMode.CloudTranscriptionModel == "nova-3-general",
            "saving after a vendor change persisted the previous vendor's model id "
            + $"('{legacyByokMode.CloudProvider}' + '{legacyByokMode.CloudTranscriptionModel}')");
        shell.Modes.CloudTranscriptionModel = "nova-2-medical";
        Assert(ReferenceEquals(deepgramModels, shell.Modes.CloudModels),
            "CloudModels changed instance while the combo committed a selection on the new vendor (issue #645)");

        // Vendors whose BYOK catalog is EMPTY. `geminitranscribe` is a shipping vendor
        // (LinuxLiveStreamingAdapters.cs:76) that drew a blank combo until CloudVendorModelIds
        // reconciled the two spellings of its id.
        shell.Modes.CloudProvider = "geminitranscribe";
        Assert(shell.Modes.CloudModels.Contains("gemini-3.5-transcribe", StringComparer.Ordinal),
            "the geminitranscribe vendor drew an empty Cloud Model combo; its catalog is keyed "
            + "`gemini-transcribe` and CloudProviders spells it `geminitranscribe`");
        AssertCloudSelectionIsListed("changing the vendor to geminitranscribe");

        // `grok` drew an empty combo too until 2026-09-19, because its single catalog model carried
        // an empty id. Grok Voice Transcribe 2.0 gave xAI a real `model` parameter, so the vendor
        // now behaves like every other one: its id listed, and the default selected. xAI ended
        // 1.0 on 2026-10-02 (#1908), so 1.0 is no longer offered.
        shell.Modes.CloudProvider = "grok";
        Assert(shell.Modes.CloudModels.Contains("grok-voice-transcribe-2.0", StringComparer.Ordinal)
            && !shell.Modes.CloudModels.Contains("grok-voice-transcribe-1.0", StringComparer.Ordinal),
            "the grok vendor must list 2.0 and not the retired 1.0; it drew "
            + $"[{string.Join(", ", shell.Modes.CloudModels)}]");
        Assert(shell.Modes.CloudTranscriptionModel == "grok-voice-transcribe-2.0",
            "changing the vendor to grok did not select its default model");
        AssertCloudSelectionIsListed("changing the vendor to grok");

        foreach (var emptyVendor in new[] { "microsoftazurespeech", "googlespeech" })
        {
            shell.Modes.CloudProvider = emptyVendor;
            Assert(shell.Modes.CloudModels.Count == 0 && shell.Modes.CloudTranscriptionModel == string.Empty,
                $"vendor '{emptyVendor}' has no BYOK model in the catalog, so the combo and its "
                + "selection must be empty together; a dangling selection over an empty list saves "
                + "the previous vendor's model id");
            AssertCloudSelectionIsListed($"changing the vendor to {emptyVendor}");
        }
        await shell.Modes.SaveAsync();
        Assert(legacyByokMode.CloudTranscriptionModel is null,
            "a vendor with no selectable model saved a model id anyway "
            + $"('{legacyByokMode.CloudTranscriptionModel}')");

        // Restore the mode's persisted state before the rest of the block reads it back.
        legacyByokMode.CloudProvider = "openai";
        legacyByokMode.CloudTranscriptionModel = "whisper-1-legacy";
        await new ModeRepository(database).UpsertAsync(legacyByokMode);
        await shell.Modes.RefreshAsync();
        legacyByokMode = shell.Modes.Items.Single(item => item.Name == "Byok legacy model");
        catalogByokMode = shell.Modes.Items.Single(item => item.Name == "Byok catalog model");

        // Cancel (RestoreEditorState) must put the list AND the selection back, not just the list.
        // Clicking the On-device segment mid-edit assigns a local model id through
        // NormalizeLocalModel, and the still-bound combo re-reads CloudModels while it is assigned.
        //
        // Review round 2: the assertion that used to stand here compared CloudModels against its
        // own pre-detour contents, and it could not fail under any mutation — the vendor never
        // changes during the detour, so the getter hands back the cached instance whatever the pin
        // fields hold. What CAN break is the SELECTION: the detour overwrites the shared
        // TranscriptionModel field with a local id, and the restore has to put the BYOK id back.
        shell.Modes.Selected = catalogByokMode;
        var beforeDetourModels = shell.Modes.CloudModels;
        var editorState = shell.Modes.CaptureEditorState();
        shell.Modes.IsOnDeviceSource = true;
        var localDetourId = shell.Modes.TranscriptionModel;
        _ = shell.Modes.CloudModels;
        shell.Modes.RestoreEditorState(editorState);
        Assert(shell.Modes.CloudModels.SequenceEqual(beforeDetourModels, StringComparer.Ordinal)
            && shell.Modes.CloudTranscriptionModel == "gpt-4o-transcribe",
            $"the on-device model id '{localDetourId}' survived a cancelled detour into the "
            + "On-device segment as the BYOK model list or selection");
        AssertCloudSelectionIsListed("cancelling a detour into the On-device segment");

        // The same detour NOT cancelled — the user goes On-device and comes back. The segment is a
        // different control from the model combo, so the list may change wholesale, but the
        // selection may not be left dangling: the ProviderType guard drops the local id and the
        // BYOK picker re-selects the vendor's first model, exactly as Windows does when the
        // "your provider" segment is chosen (ModeEditorWindow.xaml.cs:1184-1186 → :532-534).
        shell.Modes.Selected = catalogByokMode;
        shell.Modes.IsOnDeviceSource = true;
        shell.Modes.IsYourProviderSource = true;
        AssertCloudSelectionIsListed("returning to the Your-provider segment from On-device");
        Assert(shell.Modes.CloudTranscriptionModel == shell.Modes.CloudModels[0],
            "returning to the BYOK segment left the on-device model id selected in the Cloud Model combo");

        // The HyperWhisper Cloud segment shares the same TranscriptionModel field but has no BYOK
        // list to fall back on, so the ProviderType guard is the only thing that stops an on-device
        // id being carried into a cloud mode's model column.
        shell.Modes.Selected = catalogByokMode;
        shell.Modes.IsOnDeviceSource = true;
        var carriedLocalId = shell.Modes.TranscriptionModel;
        shell.Modes.IsHwCloudSource = true;
        Assert(shell.Modes.TranscriptionModel.Length == 0,
            $"switching from On-device to HyperWhisper Cloud kept the local model id '{carriedLocalId}' "
            + "in the shared model field; SaveAsync would write it into the cloud column");

        // The same path the other way round: an abandoned edit that changed the VENDOR dropped the
        // pin, so Cancel has to re-derive it or the combo has no entry for the value it restored.
        shell.Modes.Selected = legacyByokMode;
        var legacyState = shell.Modes.CaptureEditorState();
        shell.Modes.CloudProvider = "deepgram";
        shell.Modes.CloudTranscriptionModel = "nova-3-general";
        shell.Modes.RestoreEditorState(legacyState);
        var restoredLegacyModels = shell.Modes.CloudModels;
        Assert(restoredLegacyModels[^1] == "whisper-1-legacy"
            && !restoredLegacyModels.Contains("nova-3-general", StringComparer.Ordinal),
            "CloudModels did not restore the cancelled mode's out-of-catalog model id");
        AssertCloudSelectionIsListed("cancelling an edit that changed the vendor");

        // A vendor round trip inside ONE dialog session, then Save — review round 2 found this left
        // the combo permanently blank. SaveAsync re-uses the same Mode instance and assigns
        // `Selected = mode`, which the setter rejects as unchanged, so LoadEditorFrom never runs
        // again. The selection must still be a listed model after the round trip.
        shell.Modes.Selected = legacyByokMode;
        shell.Modes.CloudProvider = "deepgram";
        shell.Modes.CloudProvider = "openai";
        AssertCloudSelectionIsListed("changing the vendor away from openai and back");
        await shell.Modes.SaveAsync();
        Assert(shell.Modes.Status.ErrorCode is null && legacyByokMode.CloudProvider == "openai"
            && legacyByokMode.CloudTranscriptionModel == shell.Modes.CloudModels[0],
            "a vendor round trip saved a model id the openai combo does not offer "
            + $"('{legacyByokMode.CloudTranscriptionModel}')");
        AssertCloudSelectionIsListed("saving after a vendor round trip");

        // Create Mode seeds the on-device default `base` into the shared TranscriptionModel field
        // before "Your provider" is ever clicked, and the create path never loads a mode. A local
        // model id must never be offered as a BYOK cloud model: re-selecting it saves the mode with
        // CloudTranscriptionModel=null and shows no error.
        shell.Modes.NewCommand.Execute(null);
        // Create Mode seeds the system region's English spelling variant, as Windows and macOS do
        // (#2382): a blank value would send no spelling instruction for every mode the user makes.
        var regionSpelling = PortableModeDefaults.EnglishSpellingForRegion(
            System.Globalization.RegionInfo.CurrentRegion.TwoLetterISORegionName);
        Assert(!string.IsNullOrEmpty(shell.Modes.EnglishSpelling)
            && shell.Modes.EnglishSpelling == regionSpelling,
            $"Create Mode seeded EnglishSpelling '{shell.Modes.EnglishSpelling}', expected the region's '{regionSpelling}'");
        shell.Modes.IsYourProviderSource = true;
        var createModeModels = shell.Modes.CloudModels;
        Assert(!createModeModels.Contains("base", StringComparer.Ordinal)
            && createModeModels.Contains("gpt-4o-transcribe", StringComparer.Ordinal),
            "CloudModels offered the on-device default model id 'base' as a BYOK cloud model");
        AssertCloudSelectionIsListed("Create Mode followed by the Your-provider segment");

        // The HyperWhisper Cloud segment edits the same TranscriptionModel field through its own
        // tier model control, and its ids are not BYOK ids at all.
        shell.Modes.Selected = shell.Modes.Items.Single(item => item.Name == "Cloud medical");
        Assert(!shell.Modes.CloudModels.Contains("mai-1.5", StringComparer.Ordinal),
            "CloudModels pinned a HyperWhisper Cloud tier model id into the BYOK list");

        // A mode persisted by an older build can hold a LOCAL id in its cloud column — the fault
        // the cloud-column guard in SaveAsync fixes. Loading it must not pin that id either.
        //
        // " base " is the same fault with two spaces round it, and it is reachable from outside the
        // app: POST /modes with {"providerType":"cloud","cloudProvider":"openai",
        // "cloudTranscriptionModel":" base "} persists the padded value verbatim — no write path
        // trims that column (ApplicationLocalApiBackend.Modes.cs, NormalizeMode, ValidateMode,
        // ModeRepository trims only Name, and hw-localapi/src/mode.rs has no value rule). Until the
        // three copies of this predicate became one that trims, the padded id escaped the pin guard
        // (which did not trim) but not SaveAsync's (which did), so the user picked a model that
        // rendered as `base` and saving it wrote CloudTranscriptionModel = null with no error.
        foreach (var localColumnValue in new[] { "base", " base " })
        {
            legacyByokMode.CloudProvider = "openai";
            legacyByokMode.CloudTranscriptionModel = localColumnValue;
            await new ModeRepository(database).UpsertAsync(legacyByokMode);
            await shell.Modes.RefreshAsync();
            shell.Modes.Selected = shell.Modes.Items.Single(item => item.Name == "Byok legacy model");
            Assert(!shell.Modes.CloudModels.Any(id => id.Trim() == "base"),
                $"CloudModels pinned the local model id '{localColumnValue}' from a mode's cloud "
                + "column into the BYOK list; selecting it saves CloudTranscriptionModel = null");
        }

        // Case. `Whisper-1` is what a mode POSTed to the Local API keeps — no write path folds that
        // column's case — and the vendor lookup is OrdinalIgnoreCase while the pin's membership
        // test used to be Ordinal. The id therefore missed the catalog row `whisper-1` and was
        // pinned AFTER it, so one model drew two rows: the catalog row under its display name (the
        // Label dictionary is Ordinal, so it matched only the catalog spelling) and the pinned row
        // as the raw id. Windows folds instead, through ResolveModelAlias and an OrdinalIgnoreCase
        // tag match (ModeEditorWindow.xaml.cs:473-475, :520-528), and so does this now.
        legacyByokMode.CloudProvider = "openai";
        legacyByokMode.CloudTranscriptionModel = "Whisper-1";
        await new ModeRepository(database).UpsertAsync(legacyByokMode);
        await shell.Modes.RefreshAsync();
        shell.Modes.Selected = shell.Modes.Items.Single(item => item.Name == "Byok legacy model");
        Assert(shell.Modes.CloudModels.Count(id => string.Equals(id, "whisper-1", StringComparison.OrdinalIgnoreCase)) == 1
            && !shell.Modes.CloudModels.Contains("Whisper-1", StringComparer.Ordinal),
            "a cloud model id that differs from the catalog's only in case was pinned beside the "
            + $"catalog row, so the combo offers one model twice [{string.Join(", ", shell.Modes.CloudModels)}]");
        AssertCloudSelectionIsListed("loading a mode whose model id differs from the catalog in case");

        // #1908. A Grok mode saved on 1.0, which xAI ended on 2026-10-02, loads as 2.0 through the
        // shared alias table: it is not pinned as an unknown id, and 1.0 is never offered.
        legacyByokMode.CloudProvider = "grok";
        legacyByokMode.CloudTranscriptionModel = "grok-voice-transcribe-1.0";
        await new ModeRepository(database).UpsertAsync(legacyByokMode);
        await shell.Modes.RefreshAsync();
        shell.Modes.Selected = shell.Modes.Items.Single(item => item.Name == "Byok legacy model");
        Assert(shell.Modes.CloudTranscriptionModel == "grok-voice-transcribe-2.0"
            && !shell.Modes.CloudModels.Contains("grok-voice-transcribe-1.0", StringComparer.OrdinalIgnoreCase),
            "a stored Grok 1.0 mode did not load as 2.0; it selected "
            + $"'{shell.Modes.CloudTranscriptionModel}' from [{string.Join(", ", shell.Modes.CloudModels)}]");
        AssertCloudSelectionIsListed("loading a mode saved on the retired Grok 1.0");

        // VERIFY ROUND. A field run on a real X screen drove this dialog and found the Cloud Model
        // combo BLANK after a vendor change, over a CloudTranscriptionModel that was correct and
        // saved correctly. AssertCloudSelectionIsListed above cannot see that: it asserts the view
        // model's invariant, and the view model's invariant held. The blank lives in the CONTROL,
        // so the control is what this block stands in for (see BoundCloudModelCombo).
        //
        // The walk order is the lever, not the vendor. Every vendor change made from a combo that
        // HAS a selection used to blank it, and every one made from an already-blank combo did not,
        // so a walk alternated PASS/FAIL and the field's five vendors split 3/2 purely by where
        // each landed. Both orders are walked here for that reason: a fix that only re-publishes
        // the selection on alternate transitions passes one and fails the other.
        legacyByokMode.CloudProvider = "openai";
        legacyByokMode.CloudTranscriptionModel = "gpt-4o-transcribe";
        await new ModeRepository(database).UpsertAsync(legacyByokMode);
        await shell.Modes.RefreshAsync();
        string[][] vendorWalks =
        [
            ["deepgram", "elevenlabs", "deepgram", "groq", "gemini", "meta", "geminitranscribe", "grok"],
            ["elevenlabs", "deepgram", "gemini", "grok", "meta", "groq", "deepgram", "geminitranscribe"],
        ];
        foreach (var walk in vendorWalks)
        {
            // Opening the gear builds a fresh dialog, so the combo starts from the mode's own value.
            shell.Modes.Selected = null;
            shell.Modes.Selected = shell.Modes.Items.Single(item => item.Name == "Byok legacy model");
            var combo = new BoundCloudModelCombo(shell.Modes);
            Assert(combo.SelectedItem == "gpt-4o-transcribe",
                $"the Cloud Model combo did not open on the mode's own model id ('{combo.SelectedItem ?? "<blank>"}')");
            foreach (var vendor in walk)
            {
                shell.Modes.CloudProvider = vendor;
                Assert(combo.SelectedItem is not null
                    && string.Equals(combo.SelectedItem, shell.Modes.CloudTranscriptionModel, StringComparison.Ordinal),
                    $"after changing the Cloud Provider to '{vendor}' (walk [{string.Join(" -> ", walk)}]) the "
                    + $"bound Cloud Model ComboBox reads '{combo.SelectedItem ?? "<blank>"}' while the mode holds "
                    + $"'{shell.Modes.CloudTranscriptionModel}'; the list is [{string.Join(", ", combo.ItemsSource)}] "
                    + "(issue #645, verify round)");
            }
            // The vendors with no BYOK model empty the combo AND the selection together, so the
            // control is blank because there is nothing to show — not because a notification was
            // swallowed. Asserted as a pair, exactly as AssertCloudSelectionIsListed does.
            foreach (var emptyVendor in new[] { "microsoftazurespeech", "googlespeech" })
            {
                shell.Modes.CloudProvider = emptyVendor;
                Assert(combo.ItemsSource.Count == 0 && combo.SelectedItem is null
                    && shell.Modes.CloudTranscriptionModel == string.Empty,
                    $"vendor '{emptyVendor}' left the Cloud Model combo showing "
                    + $"'{combo.SelectedItem ?? "<blank>"}' over an empty list");
            }
            // Back to a real vendor, then the #645 path itself: clicking an entry in the MODEL
            // combo must neither change the list instance nor lose the selection at the control.
            shell.Modes.CloudProvider = "openai";
            var listedAtTheControl = combo.ItemsSource;
            shell.Modes.CloudTranscriptionModel = listedAtTheControl[2];
            Assert(ReferenceEquals(listedAtTheControl, combo.ItemsSource)
                && combo.SelectedItem == listedAtTheControl[2],
                "committing a selection in the Cloud Model combo changed its own ItemsSource or "
                + $"dropped the selection ('{combo.SelectedItem ?? "<blank>"}') (issue #645)");
            // The On-device segment is the other NormalizeCloudModel call site, and it reaches the
            // same seam through the ProviderType setter.
            shell.Modes.IsOnDeviceSource = true;
            shell.Modes.IsYourProviderSource = true;
            Assert(combo.SelectedItem is not null
                && string.Equals(combo.SelectedItem, shell.Modes.CloudTranscriptionModel, StringComparison.Ordinal),
                "returning to the Your-provider segment from On-device left the bound Cloud Model "
                + $"ComboBox reading '{combo.SelectedItem ?? "<blank>"}' over '{shell.Modes.CloudTranscriptionModel}'");
            combo.Detach();
        }

        shell.Modes.PropertyChanged -= ReadCloudModelsLikeTheBinding;
        Assert(cloudModelsReads > 0, "the CloudModels binding stand-in never re-read the property");

        cloudMode.ModelType = "linux-model-type";
        cloudMode.IsSystemProvided = true;
        cloudMode.CreatedDate = new DateTime(2025, 2, 3, 4, 5, 6, DateTimeKind.Utc);
        cloudMode.ModifiedDate = new DateTime(2026, 7, 8, 9, 10, 11, DateTimeKind.Utc);
        await new ModeRepository(database).UpsertAsync(cloudMode);
        var linuxModeBackup = JsonNode.Parse(await backupService.ExportAsync())!.AsObject();
        var exportedCloudMode = linuxModeBackup["modes"]!.AsArray().Select(node => node!.AsObject())
            .Single(node => node["name"]!.GetValue<string>() == "Cloud medical");
        var linuxModeExtension = exportedCloudMode["platformExtensions"]!["linux"]!.AsObject();
        Assert(linuxModeExtension["modelType"]!.GetValue<string>() == "linux-model-type"
            && linuxModeExtension["enableScreenOCR"]!.GetValue<bool>()
            && linuxModeExtension["customVocabulary"]!.AsArray().Count == 2
            && linuxModeExtension["isSystemProvided"]!.GetValue<bool>()
            && linuxModeExtension["createdDate"]!.GetValue<string>().StartsWith("2025-02-03T04:05:06", StringComparison.Ordinal)
            && linuxModeExtension["modifiedDate"]!.GetValue<string>().StartsWith("2026-07-08T09:10:11", StringComparison.Ordinal),
            "Linux mode extension omitted Linux-owned fields");
        cloudMode.ModelType = "mutated"; cloudMode.EnableScreenOCR = false; cloudMode.CustomVocabulary = null;
        cloudMode.IsSystemProvided = false; cloudMode.CreatedDate = DateTime.UtcNow; cloudMode.ModifiedDate = DateTime.UtcNow;
        await new ModeRepository(database).UpsertAsync(cloudMode);
        Assert((await backupService.ImportAsync(linuxModeBackup.ToJsonString())).IsSuccess,
            "Linux mode extension round-trip import failed");
        var restoredLinuxMode = (await new ModeRepository(database).ListAsync()).Single(item => item.Name == "Cloud medical");
        Assert(restoredLinuxMode.ModelType == "linux-model-type" && restoredLinuxMode.EnableScreenOCR
            && restoredLinuxMode.CustomVocabulary?.SequenceEqual(["HyperWhisper", "Ray"]) == true
            && restoredLinuxMode.IsSystemProvided
            && restoredLinuxMode.CreatedDate == new DateTime(2025, 2, 3, 4, 5, 6, DateTimeKind.Utc)
            && restoredLinuxMode.ModifiedDate == new DateTime(2026, 7, 8, 9, 10, 11, DateTimeKind.Utc),
            "Linux mode extension fields did not import exactly");
        await shell.Modes.RefreshAsync();
        shell.Modes.Selected = shell.Modes.Items.Single(item => item.Name == "Cloud medical");
        Assert(shell.Modes.CloudProvider == "hyperwhisper" && shell.Modes.CloudDomain == "medical"
            && shell.Modes.CustomVocabulary.Contains("HyperWhisper", StringComparison.Ordinal),
            "cloud mode editor did not reload persisted provider fields");
        var outputRequest = shell.CreateTranscriptionRequest(
            shell.Modes.Selected, cursorContext: PortableCursorContext.MidSentence);
        Assert(outputRequest.VocabularyReplacements?.Count == 1
            && outputRequest.VocabularyReplacements[0].Word == "HyperWhisper"
            && outputRequest.ModeVocabularyReplacements?.Count == 0
            && outputRequest.SelectedMode?.CustomVocabulary?.Contains("Ray") == true
            && outputRequest.CursorContext == PortableCursorContext.MidSentence,
            "request composition confused prompt vocabulary with explicit replacement pairs or lost caret context");
        shell.Modes.ProviderType = "local";
        shell.Modes.LocalEngine = "whisper";
        shell.Modes.TranscriptionModel = "not-in-catalog";
        await shell.Modes.SaveAsync();
        Assert(shell.Modes.Status.ErrorCode == "modes.local_model_invalid", "mode editor accepted an unknown local model ID");
        shell.Settings.LocalLlmBackend = "vulkan";
        shell.Settings.AllowLocalLlmCpuFallback = false;
        Assert(shell.Settings.LocalWhisperBackend == "vulkan"
            && !shell.Settings.AllowLocalWhisperCpuFallback
            && !shell.Settings.WhisperRestartRequired
            && shell.Settings.LocalWhisperRuntimeStatus.Contains("Local Whisper (Vulkan; no CPU fallback)", StringComparison.Ordinal),
            "settings did not load the process-launch Whisper backend baseline");
        shell.Settings.LocalWhisperBackend = "cuda";
        shell.Settings.AllowLocalWhisperCpuFallback = true;
        Assert(shell.Settings.LocalWhisperBackend == "cuda12"
            && shell.Settings.WhisperRestartRequired
            && shell.Settings.LocalWhisperRuntimeStatus.Contains("Restart HyperWhisper", StringComparison.Ordinal),
            "settings did not normalize or report a restart-required Whisper backend change");
        // The Linux Model Library pickers write a null back as they leave the tree (#1967).
        shell.Settings.LocalWhisperBackend = null!;
        shell.Settings.LocalLlmBackend = null!;
        Assert(shell.Settings.LocalWhisperBackend == "cuda12" && shell.Settings.LocalLlmBackend == "vulkan"
            && shell.Settings.WhisperRestartRequired,
            "a null backend selection overwrote the chosen local Whisper or LLM backend");
        shell.Settings.Save();
        Assert(!shell.Settings.Status.HasError,
            "settings did not persist local inference backend configuration");
        Assert(reloadedSettings.Get<string>("localWhisperBackend") == "cuda12"
            && reloadedSettings.Get<bool>("allowLocalWhisperCpuFallback"),
            "settings did not persist local Whisper backend configuration");
    }

    var credentialStore = new MemoryCredentialStore();
    var credentialViewModel = new HyperWhisper.PortableApplication.ViewModels.CredentialManagementViewModel(credentialStore);
    credentialViewModel.Selected = credentialViewModel.Items.Single(item => item.Account == "OpenAIApiKey");
    credentialViewModel.Secret = "test-secret-never-export";
    await credentialViewModel.SaveAsync();
    Assert(credentialViewModel.Items.Single(item => item.Account == "OpenAIApiKey").IsPresent
        && credentialViewModel.Secret.Length == 0, "credential UI did not save securely or clear its input");
    credentialViewModel.SelectAccount("GroqApiKey");
    Assert(credentialViewModel.Status.Message.Length == 0, "the previous account's save message stayed visible");
    credentialViewModel.Secret = "groq-test-secret-never-export";
    await credentialViewModel.SaveAsync();
    Assert(credentialViewModel.Selected?.Account == "GroqApiKey"
        && credentialViewModel.Selected.IsPresent,
        "saving a credential moved the selection off the account it saved (#2324)");
    await credentialViewModel.DeleteAsync();
    Assert(credentialViewModel.Selected?.Account == "GroqApiKey"
        && !credentialViewModel.Selected.IsPresent
        && credentialStore.HasAccount("OpenAIApiKey"),
        "deleting a credential moved the selection off the account it deleted (#2324)");
    await credentialViewModel.DeleteAsync();
    Assert(credentialViewModel.Selected?.Account == "GroqApiKey"
        && credentialStore.HasAccount("OpenAIApiKey")
        && credentialViewModel.Items.Single(item => item.Account == "OpenAIApiKey").IsPresent,
        "a second Delete erased another provider's stored credential (#2324)");
    var failingCredentialViewModel = new HyperWhisper.PortableApplication.ViewModels.CredentialManagementViewModel(
        new FailWriteCredentialStore());
    failingCredentialViewModel.Selected = failingCredentialViewModel.Items.Single(item => item.Account == "OpenAIApiKey");
    failingCredentialViewModel.Secret = "typed-key-must-survive-a-failed-write";
    await failingCredentialViewModel.SaveAsync();
    Assert(failingCredentialViewModel.Secret == "typed-key-must-survive-a-failed-write"
        && failingCredentialViewModel.Status.ErrorCode == "credentials.write_failed",
        "credential UI emptied the typed secret after a failed secure-storage write");
    failingCredentialViewModel.SelectAccount("OpenAIApiKey");
    Assert(failingCredentialViewModel.Secret == "typed-key-must-survive-a-failed-write",
        "re-selecting the same credential emptied the typed secret");
    failingCredentialViewModel.SelectAccount("AnthropicApiKey");
    Assert(!failingCredentialViewModel.Status.HasError && failingCredentialViewModel.Status.Message.Length == 0,
        "the previous account's write failure stayed visible");
    Assert(failingCredentialViewModel.Secret.Length == 0,
        "a secret typed for one credential stayed in the field after selecting another");
    credentialViewModel.SelectAccount("OpenAIApiKey");
    await credentialViewModel.DeleteAsync();
    Assert(!credentialViewModel.Items.Single(item => item.Account == "OpenAIApiKey").IsPresent,
        "credential UI did not delete the stored credential");
    Assert(credentialViewModel.Items.Any(item => item.Account == "AnthropicApiKey")
        && credentialViewModel.Items.Any(item => item.Account == "CerebrasApiKey")
        && credentialViewModel.Items.Any(item => item.Account == "GrokApiKey" && item.DisplayName == "SpaceXAI/Grok API key")
        && credentialViewModel.Items.Any(item => item.Account == "MetaApiKey")
        && credentialViewModel.Items.All(item => item.Account != "LicenseKey"),
        "credential UI omitted cloud post-processing providers");

    const string accountKey = "account-key-must-never-remain-in-ui";
    var accountStore = new MemoryCredentialStore();
    var accountHttp = new CloudAccountHttpHandler();
    using (var accountService = new PortableCloudAccountService(
        accountStore,
        new PortableLicenseStateStore(accountStore, new MemoryPrivateFileService(), "/license-state.json"),
        new HttpClient(accountHttp) { Timeout = Timeout.InfiniteTimeSpan }))
    {
        var opened = new List<Uri>();
        var account = new CloudAccountViewModel(
            accountService,
            new StaticDeviceIdentity(),
            new string('R', 200) + "\nsecret host tail",
            uri => { opened.Add(uri); return PlatformResult.Success(); })
        {
            AccountKey = accountKey,
        };
        await account.ActivateAsync();
        Assert(account.HasAccount && account.AccountState == "Active"
            && account.CustomerEmail == "ray@example.test"
            && account.AccountKey.Length == 0
            && !account.Status.Message.Contains(accountKey, StringComparison.Ordinal),
            "account activation did not populate safe state or clear the submitted key");
        Assert(accountHttp.ValidateDeviceName is { Length: 128 }
            && !accountHttp.ValidateDeviceName.Any(char.IsControl),
            "account activation did not bound and sanitize the device name");
        // Activation returns the licence but no balance, and nothing else fetched one, so the
        // balance card stayed empty and "Cost per Minute" read ~0.0 until the user found Refresh.
        Assert(account.Credits == "42.5" && account.MinutesRemaining == "7",
            "activation did not fetch the credit balance");
        Assert(account.Status.Message.Contains("Account activated", StringComparison.Ordinal),
            "the credit fetch replaced the activation confirmation");
        await account.RefreshCreditsAsync();
        Assert(account.Credits == "42.5" && account.MinutesRemaining == "7",
            "account credit refresh did not update display state");
        await account.OpenPurchaseAsync();
        await account.OpenManageAsync();
        Assert(opened.SequenceEqual(new[] { CloudAccountLinks.Purchase, CloudAccountLinks.ManageAccount })
            && opened.All(uri => string.IsNullOrEmpty(uri.Query)),
            "account view exposed an identifier-bearing or unexpected external URL");
        await account.DeactivateAsync();
        Assert(!account.HasAccount && !accountStore.HasAccount("LicenseKey")
            && account.Status.Message.Contains("works offline", StringComparison.Ordinal)
            && account.Status.Message.Contains("does not support remote key revocation", StringComparison.Ordinal),
            "account deactivation did not disclose local-only semantics or remove the local key");
    }

    var blockingAccountHttp = new BlockingCloudAccountHttpHandler();
    var blockingAccountStore = new MemoryCredentialStore();
    using (var blockingAccountService = new PortableCloudAccountService(
        blockingAccountStore,
        new PortableLicenseStateStore(
            blockingAccountStore, new MemoryPrivateFileService(), "/blocking-license-state.json"),
        new HttpClient(blockingAccountHttp) { Timeout = Timeout.InfiniteTimeSpan }))
    {
        var gatedAccount = new CloudAccountViewModel(
            blockingAccountService,
            new StaticDeviceIdentity(),
            "Ray Linux",
            _ => PlatformResult.Success()) { AccountKey = "one-at-a-time" };
        var activation = gatedAccount.ActivateAsync();
        await blockingAccountHttp.Started.Task;
        gatedAccount.AccountKey = "typed-while-validating";
        Assert(!gatedAccount.ActivateCommand.CanExecute(null)
            && !gatedAccount.DeactivateCommand.CanExecute(null)
            && !gatedAccount.RefreshCreditsCommand.CanExecute(null),
            "account operation gate allowed overlapping activation, removal, or refresh");
        blockingAccountHttp.Release.TrySetResult();
        await activation;
        Assert(gatedAccount.HasAccount && gatedAccount.AccountKey.Length == 0,
            "a successful activation left a value typed during validation in the key field");
        // #1489: the cleared field holds no key, so Activate stays off until one is typed.
        Assert(gatedAccount.DeactivateCommand.CanExecute(null) && !gatedAccount.ActivateCommand.CanExecute(null),
            "account operation gate did not re-enable commands after completion");
        // #2931: the credit fetch at launch holds the gate. A confirmed removal waits for it and
        // then runs; it used to be dropped without a word.
        var heldFetch = new BlockingCloudAccountHttpHandler();
        var heldStore = new MemoryCredentialStore();
        using (var heldService = new PortableCloudAccountService(
            heldStore,
            new PortableLicenseStateStore(heldStore, new MemoryPrivateFileService(), "/held-license-state.json"),
            new HttpClient(heldFetch) { Timeout = Timeout.InfiniteTimeSpan }))
        {
            var held = new CloudAccountViewModel(
                heldService, new StaticDeviceIdentity(), "Ray Linux", _ => PlatformResult.Success())
            { AccountKey = "HW-0000-0000-0009" };
            var running = held.ActivateAsync();
            await heldFetch.Started.Task;
            var removal = held.DeactivateAsync();
            var again = held.DeactivateAsync();
            Assert(!removal.IsCompleted, "a removal ran beside another operation");
            heldFetch.Release.TrySetResult();
            await Task.WhenAll(running, removal, again).WaitAsync(TimeSpan.FromSeconds(20));
            Assert(!held.HasAccount && !heldStore.HasAccount("LicenseKey") && !held.Status.HasError,
                $"a confirmed removal was dropped: {held.AccountState}, '{held.Status.Message}'");
            Assert(held.CanRunOperation, "the operation gate stayed closed after the removal");
        }
        gatedAccount.AccountKey = "HW-0000-0000-0003";
        Assert(gatedAccount.ActivateCommand.CanExecute(null),
            "account operation gate did not re-enable Activate after completion");
    }

    // #670: a FAILED activation must leave the typed key in the field so the user can see and
    // correct it. Only a success clears it (asserted above). One fresh service per case.
    static PortableCloudAccountService NewAccountService(HttpMessageHandler handler, string statePath)
    {
        var store = new MemoryCredentialStore();
        return new PortableCloudAccountService(
            store,
            new PortableLicenseStateStore(store, new MemoryPrivateFileService(), statePath),
            new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan });
    }

    const string typedKey = "HW-0000-0000-0000";
    using (var rejectingService = NewAccountService(new RejectingCloudAccountHttpHandler(), "/rejected-license-state.json"))
    {
        var rejected = new CloudAccountViewModel(
            rejectingService, new StaticDeviceIdentity(), "Ray Linux", _ => PlatformResult.Success())
        { AccountKey = typedKey };
        await rejected.ActivateAsync();
        Assert(rejected.AccountKey == typedKey && rejected.ActivationError == "License key not found",
            $"a rejected activation did not keep the typed key (field: '{rejected.AccountKey}', error: '{rejected.ActivationError}')");
        Assert(!rejected.HasAccount && rejected.Status.HasError
            && !rejected.Status.Message.Contains(typedKey, StringComparison.Ordinal),
            "a rejected activation reported success or echoed the key into the status line");
        Assert(rejected.ActivateCommand.CanExecute(null),
            "a rejected activation did not re-enable Activate for the corrected key");
        // #1889: the error belongs to the key that failed. Re-assigning the same value is not an
        // edit and keeps it; editing the key or clearing the field removes it.
        rejected.AccountKey = typedKey;
        Assert(rejected.HasActivationError, "re-assigning the unchanged key cleared the activation error");
        rejected.AccountKey = "HW-0000-0000-0002";
        Assert(!rejected.HasActivationError && rejected.ActivationError is null,
            $"editing the key after a failed activation left the error on screen ('{rejected.ActivationError}')");
        await rejected.ActivateAsync();
        Assert(rejected.HasActivationError, "a second rejected activation did not show its error");
        rejected.AccountKey = string.Empty;
        Assert(!rejected.HasActivationError,
            $"clearing the key after a failed activation left the error on screen ('{rejected.ActivationError}')");
    }

    using (var identityService = NewAccountService(new CloudAccountHttpHandler(), "/identity-license-state.json"))
    {
        var noIdentity = new CloudAccountViewModel(
            identityService, new FailingDeviceIdentity(), "Ray Linux", _ => PlatformResult.Success())
        { AccountKey = typedKey };
        await noIdentity.ActivateAsync();
        Assert(noIdentity.AccountKey == typedKey && !noIdentity.HasAccount && noIdentity.Status.HasError,
            "a device-identity failure did not keep the typed key");
    }

    var cancelledHttp = new DelayedHttpHandler();
    using (var cancelledService = NewAccountService(cancelledHttp, "/cancelled-license-state.json"))
    {
        var cancelled = new CloudAccountViewModel(
            cancelledService, new StaticDeviceIdentity(), "Ray Linux", _ => PlatformResult.Success())
        { AccountKey = typedKey };
        using var cancel = new CancellationTokenSource();
        var cancelledActivation = cancelled.ActivateAsync(cancel.Token);
        await cancelledHttp.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancel.Cancel();
        await cancelledActivation;
        Assert(cancelled.AccountKey == typedKey && !cancelled.HasAccount
            // The service turns a cancelled request into a failure result, so the message is
            // the service's; what matters here is that it failed and the key survived.
            && cancelled.HasActivationError && cancelled.Status.HasError,
            $"a cancelled activation did not keep the typed key (field: '{cancelled.AccountKey}', error: '{cancelled.ActivationError}')");
    }

    var gatedRejectHttp = new RejectingCloudAccountHttpHandler { Gate = true };
    using (var gatedRejectService = NewAccountService(gatedRejectHttp, "/gated-rejected-license-state.json"))
    {
        var editedMidFlight = new CloudAccountViewModel(
            gatedRejectService, new StaticDeviceIdentity(), "Ray Linux", _ => PlatformResult.Success())
        { AccountKey = typedKey };
        var editedActivation = editedMidFlight.ActivateAsync();
        await gatedRejectHttp.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // The user corrects the key while the first one is still being validated. The failure
        // of the old key must not overwrite the newer value with the old one, or blank it.
        editedMidFlight.AccountKey = "HW-0000-0000-0001";
        gatedRejectHttp.Release.TrySetResult();
        await editedActivation;
        Assert(editedMidFlight.AccountKey == "HW-0000-0000-0001"
            && editedMidFlight.ActivationError == "License key not found",
            $"a rejected activation overwrote a key edited during validation (field: '{editedMidFlight.AccountKey}')");
    }

    // #1489: a loose format check. Text that cannot be any key turns Activate off, shows the
    // hint, and never reaches the network; a pasted key is trimmed and then sent.
    var formatHttp = new CloudAccountHttpHandler();
    using (var formatService = NewAccountService(formatHttp, "/format-license-state.json"))
    {
        var format = new CloudAccountViewModel(
            formatService, new StaticDeviceIdentity(), "Ray Linux", _ => PlatformResult.Success());
        var changed = new List<string?>();
        format.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        Assert(!format.ActivateCommand.CanExecute(null) && !format.ShowsAccountKeyFormatHint,
            "an empty account key field left Activate on or showed the format hint");

        format.AccountKey = "Thanks for your purchase!\nYour key is HW-ABCD-EFGH.";
        Assert(!format.ActivateCommand.CanExecute(null) && !format.CanActivate,
            "pasted prose left Activate on");
        Assert(format.ShowsAccountKeyFormatHint && !format.IsAccountKeyPlausible,
            "pasted prose did not show the format hint");
        Assert(changed.Contains(nameof(CloudAccountViewModel.ShowsAccountKeyFormatHint))
            && changed.Contains(nameof(CloudAccountViewModel.CanActivate)),
            "an edit did not notify the hint and Activate state");
        await format.ActivateAsync();
        Assert(formatHttp.ValidateCalls == 0 && format.HasActivationError && !format.HasAccount,
            "an implausible key was sent, or its refusal was silent");

        foreach (var refused in new[] { new string('A', 65), "HW-ABCD EFGH", "HW-ÄBCD-EFGH", "HW-ABCD-\U0001F511" })
        {
            format.AccountKey = refused;
            Assert(!format.ActivateCommand.CanExecute(null) && format.ShowsAccountKeyFormatHint,
                $"'{refused}' left Activate on or showed no hint");
        }

        format.AccountKey = "  \t\n";
        Assert(!format.ActivateCommand.CanExecute(null) && !format.ShowsAccountKeyFormatHint,
            "a whitespace-only field left Activate on or showed the format hint");

        format.AccountKey = new string('A', 64);
        Assert(format.ActivateCommand.CanExecute(null) && !format.ShowsAccountKeyFormatHint,
            "a 64-character key was refused");
        var legacyShaped = Guid.NewGuid().ToString(); // a UUID-shaped legacy key
        format.AccountKey = legacyShaped;
        Assert(format.ActivateCommand.CanExecute(null) && !format.ShowsAccountKeyFormatHint,
            "a legacy-looking key was refused");

        format.AccountKey = "  HW-ABCD-EFGH-JKLM-NPQR\r\n";
        Assert(format.ActivateCommand.CanExecute(null) && !format.ShowsAccountKeyFormatHint,
            "a key pasted with a trailing newline was refused");
        await format.ActivateAsync();
        Assert(formatHttp.ValidateCalls == 1 && formatHttp.ValidateLicenseKey == "HW-ABCD-EFGH-JKLM-NPQR"
            && format.HasAccount,
            $"the pasted key was not trimmed before it was sent ('{formatHttp.ValidateLicenseKey}')");
    }

    var customModes = new HyperWhisper.PortableApplication.ViewModels.ModesViewModel(
        new ModeRepository(database), reloadedSettings, credentialStore)
    {
        Name = "Custom endpoint",
        ProviderType = "local",
        LocalEngine = "whisper",
        TranscriptionModel = "base",
        PostProcessingMode = "cloud",
        PostProcessingProvider = "custom",
        CustomEndpointName = "Local compatible endpoint",
        CustomEndpointUrl = "http://127.0.0.1:11434/v1/chat/completions",
        CustomEndpointModel = "llama3.2",
        CustomEndpointApiKey = "custom-secret-never-export",
    };
    await customModes.SaveAsync();
    Assert(!customModes.Status.HasError, "custom post-processing endpoint was not saved");
    var customMode = (await new ModeRepository(database).ListAsync())
        .Single(item => item.Name == "Custom endpoint");
    Assert(customMode.PostProcessingMode == 1
        && customMode.PostProcessingProvider?.StartsWith("custom:", StringComparison.Ordinal) == true,
        "mode editor did not persist cloud/custom routing");
    var customEndpoint = reloadedSettings.Get<PortableCustomPostProcessingEndpoint[]>("customEndpoints", [])!.Single();
    Assert(customEndpoint.EndpointUrl == "http://127.0.0.1:11434/v1/chat/completions"
        && credentialStore.HasAccount($"CustomEndpoint_{customEndpoint.Id:D}"),
        "custom endpoint configuration or secure credential was not persisted");
    var endpointCountBeforeFailure = reloadedSettings.Get<PortableCustomPostProcessingEndpoint[]>("customEndpoints", [])!.Length;
    var failingCustomModes = new HyperWhisper.PortableApplication.ViewModels.ModesViewModel(
        new ModeRepository(database), reloadedSettings, new FailWriteCredentialStore())
    {
        Name = "Rejected custom endpoint",
        ProviderType = "local",
        LocalEngine = "whisper",
        TranscriptionModel = "base",
        PostProcessingMode = "cloud",
        PostProcessingProvider = "custom",
        CustomEndpointName = "Rejected endpoint",
        CustomEndpointUrl = "http://127.0.0.1:11435/v1/chat/completions",
        CustomEndpointModel = "test-model",
        CustomEndpointApiKey = "must-not-partially-persist",
    };
    await failingCustomModes.SaveAsync();
    Assert(failingCustomModes.Status.ErrorCode == "modes.save_failed"
        && failingCustomModes.CustomEndpointApiKey == "must-not-partially-persist",
        "secure custom endpoint failure escaped or cleared the retryable UI value");
    Assert(reloadedSettings.Get<PortableCustomPostProcessingEndpoint[]>("customEndpoints", [])!.Length == endpointCountBeforeFailure
        && !(await new ModeRepository(database).ListAsync()).Any(item => item.Name == "Rejected custom endpoint"),
        "failed custom endpoint save left partial settings or mode persistence");

    // Issue #2236: when the stored key cannot be read, the save fails and the rollback must leave
    // that key alone. It used to take "nothing read" for "nothing stored" and delete it.
    var storedAccount = $"CustomEndpoint_{customEndpoint.Id:D}";
    foreach (var throws in new[] { false, true })
    {
        var readFailingModes = new HyperWhisper.PortableApplication.ViewModels.ModesViewModel(
            new ModeRepository(database), reloadedSettings, new FailReadCredentialStore(credentialStore, throws));
        await readFailingModes.RefreshAsync();
        readFailingModes.Selected = readFailingModes.Items.Single(item => item.Name == "Custom endpoint");
        readFailingModes.CustomEndpointApiKey = "custom-secret-replacement";
        await readFailingModes.SaveAsync();
        var kept = credentialStore.Read("HyperWhisper", storedAccount);
        Assert(readFailingModes.Status.ErrorCode == "modes.save_failed"
            && kept.IsSuccess && kept.Value is { } keptBytes
            && Encoding.UTF8.GetString(keptBytes) == "custom-secret-never-export",
            $"a failed credential read (throws={throws}) deleted or replaced the stored custom endpoint key");
    }

    var delayedModels = new DelayedHttpHandler();
    using (var modelHttp = new HttpClient(delayedModels))
    {
        var modelViewModel = new HyperWhisper.PortableApplication.ViewModels.ModelLibraryViewModel(
            new HyperWhisper.ModelManagement.PortableModelManager(paths, modelHttp));
        // Not Items[0], and not simply "the next row": the recommended order ties cloud rows
        // ahead of local ones, the way Windows falls back to its own cloud-first input order,
        // so both ends of this test have to ask for a row that actually has a model to
        // download. Taking whatever sorted first left the download waiting forever.
        modelViewModel.Selected ??= modelViewModel.Items.First(item => item.CanDownload);
        var downloadTarget = modelViewModel.Selected!;
        var downloadTask = modelViewModel.DownloadAsync();
        await delayedModels.Started.Task;
        var otherModel = modelViewModel.Items.First(
            item => item.Id != downloadTarget.Id && item.Model is not null);
        modelViewModel.Selected = otherModel;
        modelViewModel.Dispose();
        await downloadTask;
        Assert(downloadTarget.Status.Contains("cancel", StringComparison.OrdinalIgnoreCase)
            && otherModel.Status == "Not installed" && !otherModel.Installed,
            "changing model selection redirected an in-flight download result to the wrong model");
    }

    var requestTranscriber = new FakeTranscriber((_, _, _) => Task.FromResult(PortableTranscriptionResult.Success("vocabulary routed", "test")));
    var requestAudio = Path.Combine(root, "request-vocabulary.wav");
    await File.WriteAllBytesAsync(requestAudio, [1]);
    using (var requestDevices = new FakeDevices())
    using (var requestRecorder = new FakeRecorder(requestAudio))
    using (var requestWorkflow = new TranscriptionWorkflow(requestRecorder, requestDevices, requestTranscriber, new HistoryRepository(database, paths)))
    using (var requestShell = new HyperWhisper.PortableApplication.ViewModels.ApplicationShellViewModel(database, reloadedSettings, requestWorkflow))
    {
        await requestShell.InitializeAsync();
        var retryTargetMode = requestShell.Modes.Items.Single(item => item.Name == "Cloud medical");
        requestShell.Modes.Selected = requestShell.Modes.Items.First(item => item.Id != retryTargetMode.Id);
        var retryTranscript = new Transcript
        {
            Text = "Transcription failed: old failure", FailedReason = "old failure",
            Status = TranscriptStatus.Failed, AudioFilePath = requestAudio,
            ModeId = retryTargetMode.Id, Mode = retryTargetMode.Name
        };
        await new HistoryRepository(database, paths).AddAsync(retryTranscript);
        await requestShell.History.RefreshAsync();
        requestShell.History.Selected = requestShell.History.Items.Single(item => item.Id == retryTranscript.Id);
        await requestShell.History.RetryAsync();
        Assert(requestTranscriber.LastRequest?.SelectedMode?.Id == retryTargetMode.Id,
            "history retry used the currently selected mode instead of the transcript's persisted mode");
        var retried = await new HistoryRepository(database, paths).GetAsync(retryTranscript.Id);
        Assert(retried is { Status: TranscriptStatus.Completed, RetryCount: 1 }
            && retried.FailedReason is null
            && (await new HistoryRepository(database, paths).ListAsync()).Count(item => item.Id == retryTranscript.Id) == 1,
            "history retry did not update the failed row exactly once");
        requestShell.Recording!.FilePath = requestAudio;
        await requestShell.Recording.TranscribeFileAsync();
        Assert(requestTranscriber.LastRequest?.Vocabulary?.Contains("HyperWhisper") == true,
            "transcription routing request omitted persisted global vocabulary");
    }

    var cancellationSource = Path.Combine(root, "import-cancellation.mp3");
    await File.WriteAllBytesAsync(cancellationSource, [1, 2, 3]);
    var blockingNormalizer = new BlockingAudioNormalizer();
    using (var cancellationDevices = new FakeDevices())
    using (var cancellationRecorder = new FakeRecorder(requestAudio))
    using (var cancellationWorkflow = new TranscriptionWorkflow(
        cancellationRecorder, cancellationDevices, requestTranscriber, new HistoryRepository(database, paths)))
    using (var cancellationViewModel = new HyperWhisper.PortableApplication.ViewModels.TranscriptionWorkflowViewModel(
        cancellationWorkflow,
        () => new TranscriptionWorkflowRequest("en", "Import cancellation"),
        new DurableAudioImportService(new AcceptPrivateFileService(), paths, normalizer: blockingNormalizer)))
    {
        cancellationViewModel.FilePath = cancellationSource;
        var importing = cancellationViewModel.TranscribeFileAsync();
        await blockingNormalizer.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert(cancellationViewModel.IsImporting && cancellationViewModel.CanCancel && !cancellationViewModel.CanTranscribeFile,
            "file normalization did not expose a cancellable busy UI state");
        await cancellationViewModel.CancelAsync();
        await importing;
        Assert(!cancellationViewModel.IsImporting && cancellationViewModel.ErrorCode == "audio_import.cancelled",
            "file normalization cancellation did not restore a terminal UI state");
    }

    var failingHome = new HyperWhisper.PortableApplication.ViewModels.HomeViewModel(
        new HistoryRepository(new ApplicationDb(() => throw new IOException("expected test failure"))),
        new VocabularyRepository(database),
        new ModeRepository(database),
        new HomeStatisticsService(new StatisticsTranscriptProvider(database)),
        settings);
    await failingHome.RefreshAsync();
    Assert(failingHome.Status.ErrorCode == "home.refresh_failed", "repository failure was reported as success");
    await failingHome.RefreshGettingStartedAsync();
    Assert(!failingHome.ShowGettingStarted, "a failed first read showed every Getting Started step as undone (#638)");

    var statisticsRoot = Path.Combine(root, "home-statistics");
    var statisticsPaths = new TestPaths(statisticsRoot);
    var statisticsDatabase = new ApplicationDb(statisticsPaths);
    await statisticsDatabase.InitializeAsync();
    var statisticsHistory = new HistoryRepository(statisticsDatabase);
    await statisticsHistory.AddAsync(new Transcript
    {
        Text = "one two three four",
        Duration = 60,
        Date = DateTime.UtcNow,
        Status = TranscriptStatus.Completed,
    });
    await statisticsHistory.AddAsync(new Transcript
    {
        Text = "failed words are excluded",
        Duration = 60,
        Date = DateTime.UtcNow,
        Status = TranscriptStatus.Failed,
    });
    var statisticsFiles = new MemoryPrivateFileService();
    var statisticsSettings = new PortableSettingsService(
        statisticsFiles, Path.Combine(statisticsRoot, "settings.json"));
    var statisticsHome = new HyperWhisper.PortableApplication.ViewModels.HomeViewModel(
        statisticsHistory,
        new VocabularyRepository(statisticsDatabase),
        new ModeRepository(statisticsDatabase),
        new HomeStatisticsService(new StatisticsTranscriptProvider(statisticsDatabase)),
        statisticsSettings);
    await statisticsHome.RefreshAsync();
    Assert(statisticsHome.AllTime.WordCount == 4 && statisticsHome.AllTime.DictatedDurationSeconds == 60,
        "home statistics projection did not filter status and preserve duration");
    // The history count is a COUNT over every stored row, failed ones included, as the full list was (#1353).
    Assert(statisticsHome.HistoryCount == 2 && await statisticsHistory.CountAsync() == (await statisticsHistory.ListAsync()).Count,
        $"home history count was {statisticsHome.HistoryCount}, not the 2 stored rows");
    statisticsHome.TypingSpeedWordsPerMinute = 80;
    await statisticsHome.RefreshAsync();
    var reloadedStatisticsSettings = new PortableSettingsService(
        statisticsFiles, Path.Combine(statisticsRoot, "settings.json"));
    Assert(reloadedStatisticsSettings.Load().IsSuccess
        && reloadedStatisticsSettings.Get("advanced.typingSpeedWPM", 0) == 80,
        "home typing speed did not persist");

    // #638: every Getting Started tick follows real state, and the section goes once all four are done.
    // The settings click record of an older version says "all done" and must count for nothing.
    var stepsPaths = new TestPaths(Path.Combine(root, "getting-started"));
    var stepsDatabase = new ApplicationDb(stepsPaths);
    await stepsDatabase.InitializeAsync();
    var stepsSettings = new PortableSettingsService(new MemoryPrivateFileService(), Path.Combine(root, "getting-started", "settings.json"));
    stepsSettings.Set("GettingStartedCompletedSteps", "mode,recording,shortcuts,vocabulary");
    var stepsHistory = new HistoryRepository(stepsDatabase);
    var stepsVocabulary = new VocabularyRepository(stepsDatabase);
    var stepsModes = new ModeRepository(stepsDatabase);
    var customShortcut = false;
    var stepsHome = new HyperWhisper.PortableApplication.ViewModels.HomeViewModel(
        stepsHistory, stepsVocabulary, stepsModes,
        new HomeStatisticsService(new StatisticsTranscriptProvider(stepsDatabase)), stepsSettings,
        hasCustomShortcut: () => customShortcut);
    async Task ExpectSteps(string when, bool recording, bool shortcuts, bool mode, bool vocabulary)
    {
        await stepsHome.RefreshGettingStartedAsync();
        var actual = (stepsHome.IsRecordingStepComplete, stepsHome.IsShortcutsStepComplete, stepsHome.IsModeStepComplete,
            stepsHome.IsVocabularyStepComplete, stepsHome.ShowGettingStarted);
        var expected = (recording, shortcuts, mode, vocabulary, !(recording && shortcuts && mode && vocabulary));
        Assert(actual == expected, $"getting started, {when}: {actual}, expected {expected}");
    }
    Assert((await stepsModes.ListAsync()).Any(mode => mode.Id == PortableModeDefaults.HyperModeId), "the new profile has no seeded mode");
    var failedTranscript = new Transcript { Text = "failed", Status = TranscriptStatus.Failed, Date = DateTime.UtcNow };
    await stepsHistory.AddAsync(failedTranscript);
    await ExpectSteps("only the seeded mode and a failed recording", false, false, false, false);
    await stepsHistory.AddAsync(new Transcript { Text = "one", Status = TranscriptStatus.Completed, Date = DateTime.UtcNow });
    await ExpectSteps("a finished recording", true, false, false, false);
    customShortcut = true;
    await ExpectSteps("a changed shortcut", true, true, false, false);
    await stepsModes.CreateSafelyAsync(new Mode { Name = "Mine" });
    await ExpectSteps("a mode of the user's own", true, true, true, false);
    var stepsWord = new VocabularyItem { Word = "HyperWhisper" };
    await stepsVocabulary.AddAsync(stepsWord);
    await ExpectSteps("a word", true, true, true, true);
    await stepsVocabulary.DeleteAsync(stepsWord.Id);
    await ExpectSteps("the word deleted", true, true, true, false);

    var shortcutSettings = new SettingsViewModel(new PortableSettingsService(new MemoryPrivateFileService(), Path.Combine(root, "getting-started", "shortcuts.json")));
    Assert(!shortcutSettings.HasCustomShortcut, "the default shortcuts counted as the user's own");
    foreach (var change in new Action[]
    {
        () => shortcutSettings.ToggleShortcutKey = "F9",
        () => shortcutSettings.CancelShortcutKey = "F10",
        () => shortcutSettings.ChangeModeShortcutModifiers = "Control, Alt",
        () => shortcutSettings.PushToTalkMode = "Hold",
    })
    {
        change();
        Assert(shortcutSettings.HasCustomShortcut, "a changed shortcut did not count as the user's own");
        shortcutSettings.ResetShortcuts();
        Assert(!shortcutSettings.HasCustomShortcut, "reset shortcuts still counted as the user's own");
    }

    var diagnosticsDirectory = Path.Combine(root, "about-diagnostics");
    var about = new AboutViewModel(
        "1.2.3", "1.2.3-1",
        new DiagnosticArchiveExporter(diagnosticsDirectory),
        DiagnosticSystemInfo.Create("1.2.3", "Linux", "Test Linux", "kernel", "X64", "GNOME", "wayland"),
        new DiagnosticCapabilities(true, true, true, true, true, true, false));
    var diagnosticsArchive = Path.Combine(root, "about.zip");
    await about.ExportDiagnosticsAsync(diagnosticsArchive);
    using (var archive = ZipFile.OpenRead(diagnosticsArchive))
        Assert(about.Status.Message.Contains("exported", StringComparison.OrdinalIgnoreCase)
            && archive.Entries.Select(entry => entry.FullName).Order().SequenceEqual(
                new[] { "capabilities.json", "logs/events.jsonl", "logs/hyperwhisper.log", "system.json" }),
            "about diagnostics did not enforce the exact archive allowlist");

    // #2391: the shell hands the head's real version (the one About shows) to backup export,
    // so a Linux backup no longer claims the old hard-coded "1.0.0".
    using (var versionShell = new ApplicationShellViewModel(database, reloadedSettings, about: about))
    {
        var versionBackupPath = Path.Combine(root, "version.hwbackup");
        versionShell.Backup.Path = versionBackupPath;
        await versionShell.Backup.ExportAsync();
        Assert(!versionShell.Backup.Status.HasError
            && JsonNode.Parse(File.ReadAllText(versionBackupPath))!["appVersion"]!.GetValue<string>() == "1.2.3",
            $"shell backup export did not stamp the About app version: {versionShell.Backup.Status.ErrorCode}");
    }

    Console.WriteLine("HyperWhisper.Application persistence tests passed.");
    return 0;
}
finally
{
    try { Directory.Delete(root, recursive: true); }
    catch (IOException) { }
}

/// <summary>
/// Catalog v8 migration proof for the EF path: a database written by a pre-v8
/// build carries <c>CloudAccuracyTier = 'googleChirp3'</c>, and
/// <c>20260827090000_MigrateGoogleChirp3TierToGeminiTranscribe</c> has to converge
/// it. This runs the migrator for real — up to the migration BEFORE it, writes
/// the legacy rows, then migrates the rest of the way — so it proves the SQL,
/// not a restatement of the alias table.
///
/// One EF migration covers Windows AND Linux: both heads compile
/// <c>app/windows/HyperWhisper/Migrations/*.cs</c> through
/// <c>HyperWhisper.Application.csproj</c>'s source glob, which is also why this
/// assertion lives in the portable suite rather than a Windows-only one.
/// </summary>
// Issue #536: exactly one mode carries IsDefault, and that mode's name is fixed.
// The decision is the shared core's (hw-modes); these are the portable head's
// write paths applying it — the repository the Linux GUI saves through, the
// startup repair, and the backup import that is the realistic way a broken set
// arrives on a machine at all.
// Issue #1622 (the Linux side of Windows #1596): a local engine applied every
// Vocabulary swap twice, and the first pass matched inside words. The router
// ran the phonetic pass and the unanchored substring pass over the engine's
// text, TranscriptionWorkflow kept THAT as the raw transcript, and
// SpeechOutputProcessor's \b pass then ran every replacement row again:
// "fox" -> "fox terrier" gave "fox terrier terrier", "art" -> "ART" gave
// "quARTerly", and History's TranscribedText held the swaps. This drives the
// real workflow, the real router, the real \b pass and the real native core
// (phonetic pass) with a fake engine, and reads the History row back.
static async Task RunLocalEngineVocabularyOnceTestsAsync(string root)
{
    Directory.CreateDirectory(root);
    var paths = new TestPaths(root);
    var database = new ApplicationDb(paths);
    await database.MigrateAsync();
    var history = new HistoryRepository(database);
    var audio = Path.Combine(root, "vocabulary.wav");
    await File.WriteAllBytesAsync(audio, [1]);

    var engines = new[]
    {
        new Mode { Name = "Parakeet", ProviderType = "local", LocalEngine = "parakeet", LocalParakeetModel = "parakeet-v3" },
        new Mode { Name = "Whisper", ProviderType = "local", LocalEngine = "whisper", Model = "base" },
    };

    async Task<(PortableTranscriptionResult Result, Transcript Saved)> Run(
        Mode mode, string engineText, IReadOnlyList<string> vocabulary, IReadOnlyList<PortableVocabularyReplacement> replacements)
    {
        var engine = new FakeTranscriber((_, _, _) => Task.FromResult(
            PortableTranscriptionResult.Success(engineText, mode.Name!)));
        using var router = new ModeAwareTranscriptionRouter(engine, engine, new LanguageRecordingCloud());
        using var recorder = new FakeRecorder(audio);
        using var devices = new FakeDevices();
        using var workflow = new TranscriptionWorkflow(recorder, devices, router, history);
        var result = await workflow.TranscribeFileAsync(audio, new TranscriptionWorkflowRequest(
            "en", mode.Name, mode.Id, mode, vocabulary, VocabularyReplacements: replacements));
        Assert(result.IsSuccess, $"{mode.Name}: the local transcription failed");
        var saved = (await history.ListAsync()).OrderByDescending(item => item.Date).First();
        return (result, saved);
    }

    foreach (var mode in engines)
    {
        var fox = await Run(mode, "the quick brown fox jumps", ["fox"],
            [new PortableVocabularyReplacement("fox", "fox terrier")]);
        Assert(fox.Result.Text == "the quick brown fox terrier jumps",
            $"{mode.Name}: a swap whose output contains its word was not applied exactly once: '{fox.Result.Text}'");
        Assert(fox.Result.RawText == "the quick brown fox jumps"
            && fox.Saved.TranscribedText == "the quick brown fox jumps"
            && fox.Saved.Text == "the quick brown fox terrier jumps",
            $"{mode.Name}: History's raw transcript held a vocabulary swap: '{fox.Saved.TranscribedText}'");

        var art = await Run(mode, "the quarterly art report", ["art"],
            [new PortableVocabularyReplacement("art", "ART")]);
        Assert(art.Result.Text == "the quarterly ART report",
            $"{mode.Name}: a swap matched inside a word, or missed the whole word: '{art.Result.Text}'");
        Assert(art.Saved.TranscribedText == "the quarterly art report",
            $"{mode.Name}: History's raw transcript held a vocabulary swap: '{art.Saved.TranscribedText}'");

        // The phonetic pass is kept, for parakeet only, and runs after the raw
        // text is kept.
        var hint = await Run(mode, "hyper wisper", ["Whisper"], []);
        var expected = mode.LocalEngine == "parakeet" ? "hyper Whisper" : "hyper wisper";
        Assert(hint.Result.Text == expected,
            $"{mode.Name}: the phonetic pass changed: '{hint.Result.Text}'");
        Assert(hint.Saved.TranscribedText == "hyper wisper",
            $"{mode.Name}: History's raw transcript held a phonetic correction");
    }
}

// #1573: a Transcribe File History row recorded a duration of 0 s whatever the
// file's length. It must record the WAV's real length, as a recording does.
static async Task RunFileTranscriptionDurationTestsAsync(string root)
{
    Directory.CreateDirectory(root);
    var paths = new TestPaths(root);
    var database = new ApplicationDb(paths);
    await database.MigrateAsync();
    var history = new HistoryRepository(database);

    // 20 s of 16 kHz mono 16-bit silence: the shape the import normalizer writes.
    var canonical = Path.Combine(root, "twenty-seconds.wav");
    await using (var stream = File.Create(canonical))
    {
        PcmWaveHeader.Write(stream, 16_000, 1, 16, 20 * 16_000 * 2);
        stream.Write(new byte[20 * 16_000 * 2]);
    }

    // ffmpeg's own WAV output puts a LIST chunk between `fmt ` and `data`.
    var withList = Path.Combine(root, "with-list-chunk.wav");
    await using (var stream = File.Create(withList))
    {
        var listPayload = "INFOISFT\u000e\0\0\0Lavf61.7.100\0\0"u8.ToArray();
        var data = 12 * 24_000 * 2 * 2;
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8);
        writer.Write(4 + 24 + 8 + listPayload.Length + 8 + data);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)2);
        writer.Write(24_000);
        writer.Write(24_000 * 2 * 2);
        writer.Write((short)4);
        writer.Write((short)16);
        writer.Write("LIST"u8);
        writer.Write(listPayload.Length);
        writer.Write(listPayload);
        writer.Write("data"u8);
        writer.Write(data);
        writer.Write(new byte[data]);
    }

    // A container the RIFF reader cannot measure keeps the old zero.
    var notWave = Path.Combine(root, "clip.mp3");
    await File.WriteAllBytesAsync(notWave, [0xFF, 0xFB, 0x90, 0x00, 1, 2, 3, 4, 5, 6, 7, 8]);
    // A `.wav` that is not RIFF at all must not fail the transcription.
    var brokenWave = Path.Combine(root, "broken.wav");
    await File.WriteAllBytesAsync(brokenWave, [1, 2, 3]);

    async Task<Transcript> Run(string audio)
    {
        var engine = new FakeTranscriber((_, _, _) => Task.FromResult(
            PortableTranscriptionResult.Success("file text", "Test Whisper")));
        using var recorder = new FakeRecorder(audio);
        using var devices = new FakeDevices();
        using var workflow = new TranscriptionWorkflow(recorder, devices, engine, history);
        var result = await workflow.TranscribeFileAsync(audio, new TranscriptionWorkflowRequest());
        Assert(result.IsSuccess, $"{Path.GetFileName(audio)}: the file transcription failed");
        var saved = (await history.ListAsync()).Single(item => item.AudioFilePath == Path.GetFullPath(audio));
        Assert(saved.Status == TranscriptStatus.Completed, $"{Path.GetFileName(audio)}: the History row did not complete");
        return saved;
    }

    var twenty = await Run(canonical);
    Assert(Math.Abs(twenty.Duration - 20.0) < 0.001,
        $"a 20 s WAV wrote a History duration of {twenty.Duration} s");
    var twelve = await Run(withList);
    Assert(Math.Abs(twelve.Duration - 12.0) < 0.001,
        $"a 12 s WAV with a LIST chunk wrote a History duration of {twelve.Duration} s");
    var mp3 = await Run(notWave);
    Assert(mp3.Duration == 0, $"an unmeasurable file wrote a History duration of {mp3.Duration} s");
    var broken = await Run(brokenWave);
    Assert(broken.Duration == 0, $"a truncated WAV wrote a History duration of {broken.Duration} s");
}

// #633: adding a word another row already holds (any case) was merged into that row by the
// store: the row moved to the bottom, lost its replacement or took the new spelling. It is now
// refused with an error, the list unchanged and the input kept.
static async Task RunVocabularyDuplicateTestsAsync(string root)
{
    Directory.CreateDirectory(root);
    var database = new ApplicationDb(new TestPaths(root));
    await database.InitializeAsync();
    var repository = new VocabularyRepository(database);
    var page = new HyperWhisper.PortableApplication.ViewModels.VocabularyViewModel(repository);
    await page.RefreshAsync();
    async Task Add(string word, string replacement)
    {
        page.Selected = null;
        page.Word = word;
        page.Replacement = replacement;
        await page.AddAsync();
    }
    async Task<string> Rows() =>
        string.Join(", ", (await repository.ListAsync()).Select(item => item.Replacement is null ? item.Word : $"{item.Word} -> {item.Replacement}"));
    async Task Clear()
    {
        foreach (var item in await repository.ListAsync()) await repository.DeleteAsync(item.Id);
        page.Selected = null; page.Word = string.Empty; page.Replacement = string.Empty;
        await page.RefreshAsync();
    }

    // 1. Zulu, Alpha, Zulu: the order stays Zulu, Alpha, and the second Zulu is refused.
    await Add("Zulu", ""); await Add("Alpha", ""); await Add("Zulu", "");
    Assert(await Rows() == "Zulu, Alpha" && page.Status.ErrorCode == "vocabulary.duplicate",
        $"a duplicate add moved the row or said nothing (#633): {await Rows()} / {page.Status.ErrorCode}");
    Assert(page.HasInputError && page.InputError == "\"Zulu\" is already in your vocabulary." && page.Word == "Zulu",
        $"the duplicate error was not shown under the pill, or the input was cleared (#633): '{page.InputError}' / '{page.Word}'");
    page.Word = "Zulus";
    Assert(!page.HasInputError, "the duplicate error survived editing the word (#633)");

    // 2. A plain re-add in another case keeps the row's spelling and its replacement.
    await Clear();
    await Add("OpenAI", "X"); await Add("openai", "");
    Assert(await Rows() == "OpenAI -> X" && page.Status.ErrorCode == "vocabulary.duplicate",
        $"a case-variant re-add rewrote the row or wiped its replacement (#633): {await Rows()}");

    // 3. The same word with a new replacement is refused too (Ray, inbox ask #220).
    await Add("OpenAI", "Y");
    Assert(await Rows() == "OpenAI -> X" && page.Status.ErrorCode == "vocabulary.duplicate",
        $"a duplicate with a new replacement overwrote the row (#633): {await Rows()}");

    // 4. Editing a selected row's own replacement still saves in place, and so does re-casing it.
    await Add("Beta", "");
    page.Selected = page.Items.Single(item => item.Word == "OpenAI");
    page.Replacement = "Z";
    await page.AddAsync();
    Assert(await Rows() == "OpenAI -> Z, Beta" && !page.Status.HasError,
        $"editing a row's replacement was refused or moved the row (#633): {await Rows()} / {page.Status.ErrorCode}");
    page.Selected = page.Items.Single(item => item.Word == "OpenAI");
    page.Word = "openai";
    await page.AddAsync();
    Assert(await Rows() == "openai -> Z, Beta" && !page.Status.HasError, $"re-casing a row's own word was refused (#633): {await Rows()}");

    // Renaming a row onto another row's word is refused, and the edited row stays selected.
    var edited = page.Items.Single(item => item.Word == "Beta");
    page.Selected = edited;
    page.Word = "OPENAI";
    await page.AddAsync();
    Assert(await Rows() == "openai -> Z, Beta" && page.Status.ErrorCode == "vocabulary.duplicate" && ReferenceEquals(page.Selected, edited),
        $"renaming a row onto another row's word merged them (#633): {await Rows()}");

    // A multi-line paste (#1777) writes nothing when one line is taken, or repeats an earlier line.
    await Add("gamma\nOpenAI\ndelta", "");
    Assert(await Rows() == "openai -> Z, Beta" && page.InputError == "\"OpenAI\" is already in your vocabulary.",
        $"a paste with a taken word wrote some lines (#633): {await Rows()} / {page.InputError}");
    await Add("gamma\ndelta\nGamma", "");
    Assert(await Rows() == "openai -> Z, Beta" && page.Status.ErrorCode == "vocabulary.duplicate",
        $"a paste that repeats a word wrote some lines (#633): {await Rows()}");
    await Add("gamma\ndelta", "");
    Assert(await Rows() == "openai -> Z, Beta, gamma, delta" && !page.Status.HasError, $"a clean paste was refused (#633): {await Rows()}");

    // Import still merges a duplicate into the existing row; since #2409 the row keeps its
    // spelling and position and takes the file's replacement.
    var import = Path.Combine(root, "import.txt");
    await File.WriteAllLinesAsync(import, ["BETA\tb"]);
    page.TransferPath = import;
    await page.ImportAsync();
    Assert(await Rows() == "openai -> Z, Beta -> b, gamma, delta", $"import stopped merging a duplicate into its row (#633 non-goal, #2409): {await Rows()}");
}

// #1272: an equal failure changes no property, so a toast that must show per failure needs its own event.
static void RunUiStatusFailureEventTests()
{
    var status = new HyperWhisper.PortableApplication.ViewModels.UiStatus();
    var seen = new List<string>();
    var changes = 0;
    status.FailureWritten += (_, _) => seen.Add($"{status.ErrorCode}: {status.Message}");
    status.Failure("a", "one");
    status.PropertyChanged += (_, _) => changes++;
    status.Failure("a", "one");
    Assert(changes == 0 && seen.SequenceEqual(["a: one", "a: one"]),
        $"a repeated failure did not raise FailureWritten each time (#1272): {string.Join(", ", seen)}");
    status.Busy("busy"); status.Success("done"); status.Clear();
    Assert(seen.Count == 2, "a write that is not a failure raised FailureWritten (#1272)");
}

// #3066: deleting the row being edited left it selected, so the next save wrote its id back.
static async Task RunVocabularyDeleteEditedRowTestsAsync(string root)
{
    Directory.CreateDirectory(root);
    var database = new ApplicationDb(new TestPaths(root));
    await database.InitializeAsync();
    var repository = new VocabularyRepository(database);
    var page = new HyperWhisper.PortableApplication.ViewModels.VocabularyViewModel(repository);
    await repository.AddAsync(new VocabularyItem { Word = "Alpha", SortOrder = 0 });
    await repository.AddAsync(new VocabularyItem { Word = "Beta", SortOrder = 1 });
    await page.RefreshAsync();
    var edited = page.Items.Single(item => item.Word == "Alpha");
    var other = page.Items.Single(item => item.Word == "Beta");

    page.Selected = edited;
    page.Word = "Gamma";
    await page.DeleteAsync(edited);
    Assert(page.Selected is null && page.Word == "Gamma", $"deleting the edited row kept it selected or dropped the typed word (#3066): '{page.Word}'");
    await page.SaveAsync();
    var saved = await repository.ListAsync();
    Assert(saved.Select(item => item.Word).Order().SequenceEqual(["Beta", "Gamma"]) && saved.All(item => item.Id != edited.Id),
        $"the save after deleting the edited row brought its id back (#3066): {string.Join(", ", saved.Select(item => item.Word))}");

    // Deleting another row leaves the edit alone.
    page.Selected = page.Items.Single(item => item.Word == "Gamma");
    await page.DeleteAsync(page.Items.Single(item => item.Id == other.Id));
    Assert(page.Selected?.Word == "Gamma", "deleting another row ended the edit (#3066)");
}

// Streaming mode was removed. A profile that still stores its settings (the Ctrl+Shift+Space
// hotkey, the provider, the language...) is cleaned once, on the first load, and saved, so the
// hotkey is freed and the keys never reach an export. A profile without them is not rewritten.
static void RunRetiredStreamingSettingsTests(string root)
{
    var files = new MemoryPrivateFileService();
    var path = Path.Combine(root, "settings.json");
    var seeded = new PortableSettingsService(files, path);
    seeded.Set("language", "de");
    seeded.Set("streamingShortcutModifiers", "Control, Shift");
    seeded.Set("streamingShortcutKey", "Space");
    seeded.Set("streaming.enabled", true);
    seeded.Set("streaming.provider", "hyperwhisper");
    seeded.Set("streaming.cloudTier", "deepgramNova3");
    seeded.Set("streaming.language", "en");
    seeded.Set("streaming.deepgramModel", "nova-3-general");
    seeded.Set("streaming.fastFormatting", true);
    seeded.Set("streaming.shortcut", "Ctrl+Shift+Space");
    Assert(seeded.Save().IsSuccess, "the legacy streaming profile could not be seeded");

    var settings = new SettingsViewModel(new PortableSettingsService(files, path));
    settings.Load();
    Assert(!settings.Status.HasError, $"loading a legacy streaming profile failed: {settings.Status.Message}");
    var onDisk = new PortableSettingsService(files, path);
    Assert(onDisk.Load().IsSuccess, "the cleaned profile did not load back");
    var leftover = onDisk.Snapshot().Keys
        .Where(key => key.StartsWith("streaming", StringComparison.Ordinal)).ToArray();
    Assert(leftover.Length == 0, $"retired streaming settings survived the first load: {string.Join(", ", leftover)}");
    Assert(onDisk.Get("language", "") == "de", "the cleanup dropped a setting that is still in use");

    var cleanPath = Path.Combine(root, "clean-settings.json");
    var clean = new PortableSettingsService(files, cleanPath);
    clean.Set("language", "fr");
    Assert(clean.Save().IsSuccess, "the clean profile could not be seeded");
    var before = files.ReadAllBytes(cleanPath).Value!;
    new SettingsViewModel(new PortableSettingsService(files, cleanPath)).Load();
    Assert(files.ReadAllBytes(cleanPath).Value!.AsSpan().SequenceEqual(before),
        "loading a profile with no streaming settings rewrote it");
}

// #2934: every settings change is autosaved through one Save(). A shortcut set it refuses must not
// take the rest of the page down with it.
static void RunInvalidShortcutSaveTests(string root)
{
    var invalidSets = new (string Name, string Code, Action<SettingsViewModel> Apply)[]
    {
        ("push-to-talk on the toggle chord", "settings.shortcut_conflict", settings =>
        {
            settings.PushToTalkMode = "CustomShortcut";
            settings.PushToTalkShortcutModifiers = "Control, Alt";
        }),
        ("custom push-to-talk with no chord recorded yet", "settings.shortcut_invalid",
            settings => settings.PushToTalkMode = "CustomShortcut"),
        ("cancel on the toggle chord", "settings.shortcut_conflict", settings =>
        {
            settings.CancelShortcutModifiers = "Control, Alt";
            settings.CancelShortcutKey = string.Empty;
        }),
    };
    foreach (var (name, code, apply) in invalidSets)
    {
        var files = new MemoryPrivateFileService();
        var path = Path.Combine(root, "settings.json");
        var settings = new SettingsViewModel(new PortableSettingsService(files, path));
        settings.Load();
        apply(settings);
        settings.Save();
        settings.ThemeMode = "dark";
        settings.Save();
        Assert(settings.Status.ErrorCode == code, $"{name}: the refused shortcut was not reported ({settings.Status.ErrorCode})");
        var restarted = new SettingsViewModel(new PortableSettingsService(files, path));
        restarted.Load();
        Assert(restarted.ThemeMode == "dark", $"{name}: the theme change was lost on restart (actual {restarted.ThemeMode})");
        restarted.Save();
        Assert(!restarted.Status.HasError, $"{name}: a refused shortcut set reached the disk ({restarted.Status.ErrorCode})");
    }
}

// #1632: the status bar must not say Ready while the selected mode's local model is missing or
// truncated, and a download that lands makes it Ready again.
static async Task RunShellMissingLocalModelStatusTestsAsync(string root)
{
    Directory.CreateDirectory(root);
    var paths = new TestPaths(root);
    var database = new ApplicationDb(paths);
    await database.InitializeAsync();
    var settings = new PortableSettingsService(new MemoryPrivateFileService(), Path.Combine(root, "settings.json"));
    using var http = new HttpClient();
    var manager = new PortableModelManager(paths, http);
    var baseModel = PortableModelCatalog.Whisper.Single(model => model.Id == "base");
    var file = manager.GetInstalledPath(baseModel);
    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
    // The #1598 repro: Base cut to 96%.
    using (var stream = File.Create(file)) { stream.Write("lmgg"u8); stream.SetLength(142_033_406); }
    var mode = new Mode { Name = "Local Base", ProviderType = "local", Model = "base", Language = "en", PostProcessingMode = 0 };
    await new ModeRepository(database).UpsertAsync(mode);
    using var shell = new ApplicationShellViewModel(database, settings, modelManager: manager);
    await shell.InitializeAsync();
    shell.Modes.Selected = shell.Modes.Items.Single(item => item.Id == mode.Id);
    Assert(shell.Status.Message == "Model 'Base' not downloaded",
        $"a truncated selected model left the status bar on '{shell.Status.Message}'");
    shell.Navigate("home");
    Assert(shell.Status.Message == "Model 'Base' not downloaded", "a page change said Ready over a truncated model");
    Assert(shell.IsSelectedModelMissing, "the status bar offers no download for a missing model");
    var linkUpdates = 0;
    shell.PropertyChanged += (_, args) => { if (args.PropertyName == nameof(shell.IsSelectedModelMissing)) linkUpdates++; };

    using (var stream = File.OpenWrite(file)) stream.SetLength(baseModel.ApproximateSizeBytes);
    var row = shell.Models!.Items.Single(item => item.Model?.Id == "base");
    row.Installed = true;
    Assert(shell.Status.Message == "Ready", $"a finished download left the status bar on '{shell.Status.Message}'");
    Assert(!shell.IsSelectedModelMissing && linkUpdates > 0, "the download link stayed after the download");

    shell.Modes.Selected = shell.Modes.Items.First(item => item.Id != mode.Id);
    var other = shell.Status.Message;
    shell.Status.Failure("test.error", "Something failed");
    shell.Modes.Selected = shell.Modes.Items.Single(item => item.Id == mode.Id);
    Assert(shell.Status.Message == "Something failed", $"a mode change overwrote an error with '{shell.Status.Message}' (was '{other}')");
}

// #2405: startup loaded only the account status, which answers from the validation cache and
// brings no balance, so after a relaunch the balance card was empty until Refresh was clicked.
static async Task RunShellCloudBalanceOnLaunchTestsAsync(string root)
{
    Directory.CreateDirectory(root);
    var settings = new PortableSettingsService(new MemoryPrivateFileService(), Path.Combine(root, "settings.json"));
    var store = new MemoryCredentialStore();
    var files = new MemoryPrivateFileService();
    var http = new CloudAccountHttpHandler();
    PortableCloudAccountService NewService() => new(
        store,
        new PortableLicenseStateStore(store, files, "/license-state.json"),
        new HttpClient(http) { Timeout = Timeout.InfiniteTimeSpan });

    // No account yet: the launch fetches no balance.
    using (var service = NewService())
    {
        var database = new ApplicationDb(new TestPaths(Path.Combine(root, "no-account")));
        using var shell = new ApplicationShellViewModel(database, settings, cloudAccount: service,
            deviceIdentity: new StaticDeviceIdentity(), openAccountUri: _ => PlatformResult.Success());
        await shell.InitializeAsync();
        await shell.AccountBalanceLoad!;
        Assert(!shell.Account!.HasAccount && http.UsageCalls == 0 && shell.Account.Credits is null,
            $"a launch with no account fetched a balance ({http.UsageCalls} /usage calls)");
    }

    // First launch: activation stores the key and the validation cache.
    using (var service = NewService())
    {
        var account = new CloudAccountViewModel(service, new StaticDeviceIdentity(), "Ray Linux",
            _ => PlatformResult.Success()) { AccountKey = "HW-0000-0000-2405" };
        await account.ActivateAsync();
        Assert(account.IsActiveAccount, "the test account did not activate");
    }

    // Relaunch: a new service and shell over the same stored key.
    using (var service = NewService())
    {
        var usageBefore = http.UsageCalls;
        var validateBefore = http.ValidateCalls;
        var database = new ApplicationDb(new TestPaths(Path.Combine(root, "relaunch")));
        using var shell = new ApplicationShellViewModel(database, settings, cloudAccount: service,
            deviceIdentity: new StaticDeviceIdentity(), openAccountUri: _ => PlatformResult.Success());
        await shell.InitializeAsync();
        await shell.AccountBalanceLoad!;
        var relaunched = shell.Account!;
        Assert(relaunched.IsActiveAccount && http.ValidateCalls == validateBefore,
            "the relaunch did not answer the status from the validation cache");
        Assert(http.UsageCalls == usageBefore + 1
            && relaunched.Credits == "42.5" && relaunched.MinutesRemaining == "7"
            && relaunched.CostPerMinute == "~5.5" && relaunched.HasCredits,
            $"after a relaunch the balance was not fetched (credits '{relaunched.Credits}', cost '{relaunched.CostPerMinute}', {http.UsageCalls - usageBefore} /usage calls)");
    }
}

// Issue #2656: the server floors minutes_remaining (credits / 1.67), so a balance under one minute
// arrives as 0 minutes with credits still above 0. IsCreditsLow wanted minutes > 0 and
// IsCreditsExhausted wants credits <= 0, so neither banner showed in the most urgent case. The rule
// is now the one macOS and Windows use since #2618: under 10 minutes while any credit is left.
static async Task RunCloudLowCreditTestsAsync()
{
    var store = new MemoryCredentialStore();
    var http = new CloudAccountHttpHandler();
    using var service = new PortableCloudAccountService(
        store,
        new PortableLicenseStateStore(store, new MemoryPrivateFileService(), "/low-credit-license-state.json"),
        new HttpClient(http) { Timeout = Timeout.InfiniteTimeSpan });
    var account = new CloudAccountViewModel(service, new StaticDeviceIdentity(), "Ray Linux",
        _ => PlatformResult.Success()) { AccountKey = "HW-0000-0000-2656" };
    await account.ActivateAsync();
    Assert(account.IsActiveAccount, "the test account did not activate");
    var notified = new List<string?>();
    account.PropertyChanged += (_, e) => notified.Add(e.PropertyName);

    foreach (var (credits, minutes, low, exhausted) in new[]
    {
        ("1.5", 0, true, false),    // under a minute: the case the old rule missed
        ("0", 0, false, true),      // nothing left: the exhausted banner, not the low one
        ("18.4", 11, false, false), // eleven minutes: neither
        ("11.7", 7, true, false),   // a few minutes: low, as before
    })
    {
        http.UsageBody = $"{{\"credits_remaining\":{credits},\"minutes_remaining\":{minutes},\"credits_per_minute\":1.67,\"is_licensed\":true,\"is_anonymous\":false}}";
        notified.Clear();
        await account.RefreshCreditsAsync();
        Assert(account.MinutesRemaining == minutes.ToString(System.Globalization.CultureInfo.InvariantCulture),
            $"{credits} credits / {minutes} minutes: the balance did not refresh ({account.Status.Message})");
        Assert(account.IsCreditsLow == low && account.IsCreditsExhausted == exhausted,
            $"{credits} credits / {minutes} minutes: IsCreditsLow {account.IsCreditsLow} (expected {low}), " +
            $"IsCreditsExhausted {account.IsCreditsExhausted} (expected {exhausted})");
        Assert(notified.Contains(nameof(CloudAccountViewModel.IsCreditsLow)),
            $"{credits} credits / {minutes} minutes: a refresh did not notify IsCreditsLow, so the banner binding never re-reads it");
    }
}

// #1000: EF Core's SQLite provider runs its "async" migration synchronously, so a shell that awaits
// it on the UI thread froze the window that had just opened. The first database context is held
// until a callback posted to the UI thread runs; that only happens if the UI thread is free.
static void RunShellDatabaseOffUiThreadTests(string root)
{
    Directory.CreateDirectory(root);
    var paths = new TestPaths(root);
    using var uiResponded = new ManualResetEventSlim();
    var uiThreadId = 0;
    var firstContextThreadId = 0;
    var uiWasFree = false;
    var first = 1;
    var database = new ApplicationDb(() =>
    {
        if (Interlocked.Exchange(ref first, 0) == 1)
        {
            firstContextThreadId = Environment.CurrentManagedThreadId;
            uiWasFree = uiResponded.Wait(TimeSpan.FromSeconds(5));
        }
        return new HyperWhisper.Data.HyperWhisperDbContext(paths);
    });
    var settings = new PortableSettingsService(new MemoryPrivateFileService(), Path.Combine(root, "settings.json"));
    using var shell = new ApplicationShellViewModel(database, settings);
    var statusThreadIds = new List<int>();
    shell.Status.PropertyChanged += (_, _) => statusThreadIds.Add(Environment.CurrentManagedThreadId);

    var ui = new SingleThreadUiContext();
    var thread = new Thread(() =>
    {
        uiThreadId = Environment.CurrentManagedThreadId;
        ui.Run(async () =>
        {
            var init = shell.InitializeAsync();
            ui.Post(_ => uiResponded.Set(), null);
            await init;
        });
    });
    thread.Start();
    Assert(thread.Join(TimeSpan.FromSeconds(60)), "the shell's initialization never finished");

    Assert(uiWasFree && firstContextThreadId != uiThreadId,
        "the database migration ran on the UI thread, so the UI could not answer until it finished");
    Assert(!shell.Status.HasError && shell.Status.Message == "Ready", $"the shell did not reach Ready: '{shell.Status.Message}'");
    Assert(shell.Modes.Items.Count > 0, "the default modes were not seeded");
    Assert(statusThreadIds.Count > 0 && statusThreadIds.All(id => id == uiThreadId),
        "the status bar was updated off the UI thread");
}

static async Task RunShellLanguageRoutingTestsAsync(string root)
{
    Directory.CreateDirectory(root);
    var paths = new TestPaths(root);
    var database = new ApplicationDb(paths);
    await database.InitializeAsync();
    var settings = new PortableSettingsService(new MemoryPrivateFileService(), Path.Combine(root, "settings.json"));
    settings.Set("language", "auto");
    var audio = Path.Combine(root, "language.wav");
    await File.WriteAllBytesAsync(audio, [1]);
    var local = new FakeTranscriber((_, _, _) => Task.FromResult(PortableTranscriptionResult.Success("local", "test")));
    var cloud = new LanguageRecordingCloud();
    using var router = new ModeAwareTranscriptionRouter(local, local, cloud);
    using var devices = new FakeDevices();
    using var recorder = new FakeRecorder(audio);
    var history = new HistoryRepository(database, paths);
    using var workflow = new TranscriptionWorkflow(recorder, devices, router, history);
    using var shell = new ApplicationShellViewModel(database, settings, workflow);
    await shell.InitializeAsync();
    foreach (var provider in new[] { "assemblyai", "hyperwhisper" })
    {
        var mode = new Mode
        {
            Name = "Dictation " + provider, ProviderType = "cloud", CloudProvider = provider,
            CloudAccuracyTier = "assemblyAI", CloudTranscriptionModel = "dictation", Language = "en",
            PostProcessingMode = 0
        };
        await new ModeRepository(database).UpsertAsync(mode);
        await shell.Modes.RefreshAsync();
        shell.Modes.Selected = shell.Modes.Items.Single(item => item.Id == mode.Id);
        Assert(shell.Settings.Language == "auto", "mode selection changed global Auto setting");
        var request = shell.CreateTranscriptionRequest(shell.Modes.Selected);
        await router.TranscribeAsync(audio, request);
        Assert(cloud.LastRequest?.Language == "en", "shell request lost mode language at router boundary");

        shell.Recording!.FilePath = audio;
        await shell.Recording.TranscribeFileAsync();
        Assert(cloud.LastRequest?.Language == "en" && workflow.Snapshot.State == TranscriptionWorkflowState.Completed,
            "file transcription ignored mode language");
        await shell.Recording.StartAsync();
        await shell.Recording.StopAsync();
        Assert(cloud.LastRequest?.Language == "en" && workflow.Snapshot.State == TranscriptionWorkflowState.Completed,
            "recording transcription ignored mode language");

        var failed = new Transcript
        {
            Status = TranscriptStatus.Failed, FailedReason = "test failure", AudioFilePath = audio,
            ModeId = mode.Id, Mode = mode.Name
        };
        await history.AddAsync(failed);
        shell.Modes.Selected = shell.Modes.Items.First(item => item.Id != mode.Id);
        await shell.History.RefreshAsync();
        shell.History.Selected = shell.History.Items.Single(item => item.Id == failed.Id);
        await shell.History.RetryAsync();
        Assert(cloud.LastRequest?.Language == "en" && (await history.GetAsync(failed.Id))?.Status == TranscriptStatus.Completed,
            "retry ignored persisted mode language with global Auto");

        await router.TranscribeAsync(audio, request with { Language = "ja" });
        Assert(cloud.LastRequest?.Language == "ja", "explicit request language no longer overrides mode");
        await router.TranscribeAsync(audio, request with { Language = "auto" });
        Assert(cloud.LastRequest?.Language is null, "explicit Auto request no longer overrides mode");
        mode.Language = "auto";
        shell.Settings.Language = "fr";
        await router.TranscribeAsync(audio, shell.CreateTranscriptionRequest(mode));
        Assert(cloud.LastRequest?.Language is null, "mode Auto inherited global explicit language");
        Assert(shell.CreateTranscriptionRequest(null).Language == "fr", "no-mode request lost global language fallback");
        shell.Settings.Language = "auto";
    }
}

static async Task RunDefaultModeInvariantTestsAsync(string root)
{
    Directory.CreateDirectory(root);

    // 1. A store that already has two defaults is repaired the next time the app
    //    starts. InitializeAsync used to return early whenever ANY mode existed,
    //    which is precisely why a restored backup's broken flags survived.
    var twoDefaults = new ApplicationDb(new TestPaths(Path.Combine(root, "two-defaults")));
    await twoDefaults.MigrateAsync();
    var repository = new ModeRepository(twoDefaults);
    var local = new Mode { Name = "Local", IsDefault = true, SortOrder = 0 };
    var imported = new Mode { Name = "Imported", IsDefault = true, SortOrder = 1 };
    await repository.UpsertAsync(local);
    await repository.UpsertAsync(imported);
    await twoDefaults.InitializeAsync();
    var repaired = await repository.ListAsync();
    Assert(repaired.Count(item => item.IsDefault) == 1 && repaired.Single(item => item.IsDefault).Id == local.Id,
        "startup left two modes claiming to be the default, so neither could be renamed");

    // 2. And a store with NO default, which is what a backup written before the
    //    field existed restores to. Windows and Linux both merely ACTED as if the
    //    lowest-SortOrder mode were the default; nothing said so on disk.
    var noDefault = new ApplicationDb(new TestPaths(Path.Combine(root, "no-default")));
    await noDefault.MigrateAsync();
    var orphanRepository = new ModeRepository(noDefault);
    await orphanRepository.UpsertAsync(new Mode { Name = "Late", IsDefault = false, SortOrder = 7 });
    await orphanRepository.UpsertAsync(new Mode { Name = "Early", IsDefault = false, SortOrder = 2 });
    await noDefault.InitializeAsync();
    var promoted = await orphanRepository.ListAsync();
    Assert(promoted.Count(item => item.IsDefault) == 1 && promoted.Single(item => item.IsDefault).Name == "Early",
        "a store with no default was left with none, or promoted a mode other than the first one shown");

    // 3. The repository refuses to rename the default. The Linux editor disables
    //    the field (PR #535); this is what makes that true for every other caller.
    var theDefault = promoted.Single(item => item.IsDefault);
    theDefault.Name = "Zebra";
    var renameRefused = false;
    try { await orphanRepository.UpdateSafelyAsync(theDefault); }
    catch (InvalidOperationException) { renameRefused = true; }
    Assert(renameRefused, "the default mode was renamed, which makes the editor's own caption a lie");
    Assert((await orphanRepository.ListAsync()).Any(item => item.Name == "Early"),
        "the refused rename was written anyway");

    // 4. Every other mode still renames. A lock that caught them all would be as
    //    wrong as no lock.
    var ordinary = (await orphanRepository.ListAsync()).Single(item => !item.IsDefault);
    ordinary.Name = "Renamed";
    await orphanRepository.UpdateSafelyAsync(ordinary);
    Assert((await orphanRepository.ListAsync()).Any(item => item.Name == "Renamed"),
        "an ordinary mode could not be renamed");

    // 5. Making another mode the default moves the flag rather than adding one.
    ordinary = (await orphanRepository.ListAsync()).Single(item => item.Name == "Renamed");
    ordinary.IsDefault = true;
    await orphanRepository.UpdateSafelyAsync(ordinary);
    var moved = await orphanRepository.ListAsync();
    Assert(moved.Count(item => item.IsDefault) == 1 && moved.Single(item => item.IsDefault).Id == ordinary.Id,
        "setting the flag on a second mode did not clear it on the first");

    // 6. Clearing the only default is refused — the caller sets the flag on the
    //    mode it wants instead, and that clears this one.
    ordinary.IsDefault = false;
    var clearRefused = false;
    try { await orphanRepository.UpdateSafelyAsync(ordinary); }
    catch (InvalidOperationException) { clearRefused = true; }
    Assert(clearRefused, "the last default flag was cleared, leaving the app with no default mode");

    // 7. Deleting the default reassigns it instead of leaving none.
    ordinary.IsDefault = true;
    Assert(await orphanRepository.DeleteSafelyAsync(ordinary.Id), "the default mode could not be deleted");
    var afterDelete = await orphanRepository.ListAsync();
    Assert(afterDelete.Count == 1 && afterDelete.Single().IsDefault,
        "deleting the default mode left the remaining mode without the flag");
}

// Issue #2551: a save the repository refuses on a mode rule used to fall into SaveAsync's catch-all
// and show "Could not save the mode or its secure endpoint configuration", which sent the user to
// the keyring when the fix was a different name.
static async Task RunModeNameTakenTestsAsync(string root)
{
    var db = new ApplicationDb(new TestPaths(root));
    await db.InitializeAsync();
    var repository = new ModeRepository(db);
    var editor = new ModesViewModel(repository);
    await editor.RefreshAsync();
    var theDefault = editor.Items.Single(item => item.IsDefault);
    Assert(theDefault.Name == "Hyper", $"the seeded default mode is '{theDefault.Name}', expected 'Hyper'");
    var countBefore = (await repository.ListAsync()).Count;

    foreach (var clash in new[] { "hyper", "  HYPER " })
    {
        editor.NewCommand.Execute(null);
        editor.Name = clash;
        await editor.SaveAsync();
        Assert(editor.Status.ErrorCode == "modes.name_taken"
            && editor.Status.Message == "A mode with that name already exists.",
            $"creating '{clash}' next to 'Hyper' showed {editor.Status.ErrorCode}: {editor.Status.Message}");
        Assert((await repository.ListAsync()).Count == countBefore, $"creating '{clash}' next to 'Hyper' inserted a mode");
    }

    // Renaming another mode onto a taken name is refused the same way; keeping a mode's own name is not.
    var other = new Mode { Name = "Other", SortOrder = 1 };
    await repository.UpsertAsync(other);
    await editor.RefreshAsync();
    editor.Selected = editor.Items.Single(item => item.Id == other.Id);
    editor.Name = "Hyper";
    await editor.SaveAsync();
    Assert(editor.Status.ErrorCode == "modes.name_taken", $"renaming 'Other' to 'Hyper' showed {editor.Status.ErrorCode}");
    Assert((await repository.ListAsync()).Single(item => item.Id == other.Id).Name == "Other", "a refused rename was saved");
    Assert(editor.Items.Single(item => item.Id == other.Id).Name == "Other" && editor.Name == "Hyper",
        "a refused rename left 'Hyper' on the listed mode, or cleared what the user typed");
    editor.Name = "other";
    await editor.SaveAsync();
    Assert(!editor.Status.HasError && (await repository.ListAsync()).Single(item => item.Id == other.Id).Name == "other",
        $"re-casing a mode's own name was refused: {editor.Status.ErrorCode}");

    // The repository reads the rows at save time, so a name taken after the list was loaded is
    // refused the same way, not with the secure-endpoint error.
    editor.NewCommand.Execute(null);
    editor.Name = "Late arrival";
    await repository.UpsertAsync(new Mode { Name = "Late Arrival", SortOrder = 2 });
    var countBeforeRace = (await repository.ListAsync()).Count;
    await editor.SaveAsync();
    Assert(editor.Status.ErrorCode == "modes.name_taken"
        && !editor.Status.Message.Contains("secure endpoint", StringComparison.OrdinalIgnoreCase),
        $"a name the repository refused showed {editor.Status.ErrorCode}: {editor.Status.Message}");
    Assert((await repository.ListAsync()).Count == countBeforeRace, "a name the repository refused was inserted");

    // The default-name rule surfaces under its own code as well. (The last-default rule cannot be
    // reached from this editor, which never clears IsDefault.)
    await editor.RefreshAsync();
    editor.Selected = editor.Items.Single(item => item.IsDefault);
    editor.Name = "Renamed default";
    await editor.SaveAsync();
    Assert(editor.Status.ErrorCode == "modes.default_name_fixed",
        $"renaming the default mode showed {editor.Status.ErrorCode}: {editor.Status.Message}");
    Assert((await repository.ListAsync()).Single(item => item.IsDefault).Name == "Hyper"
        && editor.Items.Single(item => item.IsDefault).Name == "Hyper", "the default mode was renamed");
}

// Issue #2561: DeleteAsync caught every InvalidOperationException as the last-mode rule, so an EF
// fault on delete showed "modes.last_mode" with EF's own exception text.
static async Task RunModeDeleteFailureCodeTestsAsync(string root)
{
    var paths = new TestPaths(root);
    var faulted = false;
    var database = new ApplicationDb(() =>
    {
        var context = new HyperWhisper.Data.HyperWhisperDbContext(paths);
        // A disposed context throws ObjectDisposedException, an InvalidOperationException that is
        // not a mode rule.
        if (faulted) context.Dispose();
        return context;
    });
    await database.InitializeAsync();
    var repository = new ModeRepository(database);
    var editor = new ModesViewModel(repository);
    await editor.RefreshAsync();
    Assert(editor.Items.Count == 1, $"expected one seeded mode, got {editor.Items.Count}");

    // The rule itself still shows under its own code.
    editor.Selected = editor.Items.Single();
    await editor.DeleteAsync();
    Assert(editor.Status.ErrorCode == "modes.last_mode" && editor.Status.Message == "Cannot delete the last remaining mode.",
        $"deleting the last mode showed {editor.Status.ErrorCode}: {editor.Status.Message}");
    Assert((await repository.ListAsync()).Count == 1, "the last mode was deleted");

    var other = new Mode { Name = "Other", SortOrder = 1 };
    await repository.UpsertAsync(other);
    await editor.RefreshAsync();
    editor.Selected = editor.Items.Single(item => item.Id == other.Id);
    faulted = true;
    await editor.DeleteAsync();
    faulted = false;
    Assert(editor.Status.ErrorCode == "modes.delete_failed" && editor.Status.Message == "Could not delete the mode.",
        $"a storage fault on delete showed {editor.Status.ErrorCode}: {editor.Status.Message}");
    Assert(editor.Items.Any(item => item.Id == other.Id) && (await repository.ListAsync()).Any(item => item.Id == other.Id),
        "a failed delete removed the mode");

    await editor.DeleteAsync();
    Assert(!editor.Status.HasError && (await repository.ListAsync()).All(item => item.Id != other.Id),
        $"deleting a mode with another left failed: {editor.Status.ErrorCode}");
}

// Issue #2663: DeleteSafelyAsync read the rows, checked "last mode" and deleted with nothing around
// the read and the write. Two overlapping deletes of different modes each saw two rows, both passed
// the check, and the table could end with no modes. The interceptor holds the first delete after its read
// until the second delete has read too, so the overlap happens every run, not by luck. The hold is
// bounded: once the fix makes the second delete wait for the first, the first goes on alone.
static async Task RunModeDeleteRaceTestsAsync(string root)
{
    // Two stores. In a healthy one the delete of the default also writes the other row (the flag
    // moves to it), so on the old code the overlap ended either in an empty table or in a
    // DbUpdateConcurrencyException, depending on which save landed first. A store restored with
    // both rows flagged default moves nothing, and there the old code always deleted both modes.
    foreach (var (store, secondIsDefault) in new[] { ("one-default", false), ("two-defaults", true) })
    {
        var directory = Path.Combine(root, store);
        Directory.CreateDirectory(directory);
        var overlap = new ModeReadOverlapInterceptor(TimeSpan.FromSeconds(2));
        var options = new DbContextOptionsBuilder<HyperWhisper.Data.HyperWhisperDbContext>()
            .UseSqlite($"Data Source={Path.Combine(directory, "hyperwhisper.db")}")
            .AddInterceptors(overlap)
            .Options;
        var database = new ApplicationDb(() => new HyperWhisper.Data.HyperWhisperDbContext(options));
        await database.MigrateAsync();
        var repository = new ModeRepository(database);
        var first = new Mode { Name = "A", IsDefault = true, SortOrder = 0 };
        var second = new Mode { Name = "B", IsDefault = secondIsDefault, SortOrder = 1 };
        await repository.UpsertAsync(first);
        await repository.UpsertAsync(second);

        overlap.Armed = true;
        var outcomes = await Task.WhenAll(new[] { first.Id, second.Id }.Select(id => Task.Run(async () =>
        {
            try { return await repository.DeleteSafelyAsync(id) ? "deleted" : "not found"; }
            catch (ModeRuleViolationException rule) { return rule.Code; }
            catch (Exception exception) { return exception.GetType().Name; }
        }))).WaitAsync(TimeSpan.FromSeconds(60));
        overlap.Armed = false;

        var left = await repository.ListAsync();
        Assert(overlap.Reads == 2, $"{store}: expected each delete to read the modes once, saw {overlap.Reads} reads");
        Assert(outcomes.Count(item => item == "deleted") == 1 && outcomes.Count(item => item == "modes.last_mode") == 1,
            $"{store}: two overlapping deletes answered [{string.Join(", ", outcomes)}] and left {left.Count} modes; " +
            "expected one delete and one modes.last_mode refusal");
        Assert(left.Count == 1 && left.Single().IsDefault,
            $"{store}: two overlapping deletes left {left.Count} modes, {left.Count(item => item.IsDefault)} of them default");
    }
}

// Issue #2748: a mode save read the rows, checked them and wrote with nothing around the three, so
// a delete or another save that committed in between broke a mode rule: no default, a deleted mode
// written back, a renamed default, or two modes with one name. Both save paths now run in one
// transaction. The Local API backend is not referenced from this harness, so its create and patch
// are driven through the repository method they call (SaveAtomicallyAsync), with callbacks shaped
// like theirs. Each race runs in BOTH orders: the first operation is started, and the second only
// once the first's read is held, so the reads overlap whenever nothing serialises them. Serialised,
// the second waits for the first's commit, and each order must answer exactly as if the two had run
// one after the other in that order.
static async Task RunModeSaveRaceTestsAsync(string root)
{
    foreach (var path in new[] { "page", "api" })
    {
        var refusal = path == "page" ? "modes.name_taken" : "refused";
        foreach (var saveFirst in new[] { true, false })
        {
            var order = saveFirst ? "save first" : "delete first";

            // (a) Renaming B while A, the default, is deleted. Save first: the rename lands, then the
            //     delete moves the flag to B2. Delete first: B is the default by the time the save
            //     reads, and the default's name is fixed (issue #536), so the rename is refused. The
            //     Local API's patch used to write all of B's stale row, IsDefault false included, over
            //     the delete's promotion; the page used to rename the new default.
            {
                var (repository, overlap, a, b) = await NewModeSaveRaceStoreAsync(Path.Combine(root, $"rename-vs-delete-default-{path}-{(saveFirst ? "save" : "delete")}-first"));
                var live = (await repository.ListAsync()).Single(item => item.Id == b.Id);
                Func<Task<string>> save = path == "page"
                    ? () => ModeSavePageUpdateAsync(repository, Renamed(live, "B2"))
                    : () => ModeSaveApiPatchNameAsync(repository, b.Id, "B2");
                Func<Task<string>> delete = async () => await repository.DeleteSafelyAsync(a.Id) ? "deleted" : "not found";
                var (saved, deleted) = await RunModeOperationsInOrderAsync(overlap, save, delete, saveFirst);
                var left = await repository.ListAsync();
                var expectedSave = saveFirst ? "saved" : path == "page" ? "modes.default_name_fixed" : "refused";
                var expectedName = saveFirst ? "B2" : "B";
                Assert(saved == expectedSave && deleted == "deleted",
                    $"{path}, {order}: a rename of B and the delete of default A answered [{saved}, {deleted}]; expected [{expectedSave}, deleted]");
                Assert(left.Count == 1 && left.Single().Id == b.Id && left.Single().IsDefault && left.Single().Name == expectedName,
                    $"{path}, {order}: a rename of B and the delete of default A left " +
                    $"[{string.Join(", ", left.Select(item => $"{item.Name}{(item.IsDefault ? "*" : "")}"))}]; expected [{expectedName}*]");
            }

            // (b) Saving B while B itself is deleted. Save first: it lands, then the delete removes
            //     it. Delete first: the save answers not found and writes nothing back.
            {
                var (repository, overlap, a, b) = await NewModeSaveRaceStoreAsync(Path.Combine(root, $"save-vs-own-delete-{path}-{(saveFirst ? "save" : "delete")}-first"));
                var live = (await repository.ListAsync()).Single(item => item.Id == b.Id);
                Func<Task<string>> save = path == "page"
                    ? () => ModeSavePageUpdateAsync(repository, Renamed(live, "B2"))
                    : () => ModeSaveApiPatchNameAsync(repository, b.Id, "B2");
                Func<Task<string>> delete = async () => await repository.DeleteSafelyAsync(b.Id) ? "deleted" : "not found";
                var (saved, deleted) = await RunModeOperationsInOrderAsync(overlap, save, delete, saveFirst);
                var left = await repository.ListAsync();
                var expectedSave = saveFirst ? "saved" : path == "page" ? "modes.not_found" : "not found";
                Assert(saved == expectedSave && deleted == "deleted",
                    $"{path}, {order}: a save of B and B's own delete answered [{saved}, {deleted}]; expected [{expectedSave}, deleted]");
                Assert(left.Count == 1 && left.Single().Id == a.Id && left.Single().IsDefault,
                    $"{path}, {order}: a save of B and B's own delete left [{string.Join(", ", left.Select(item => item.Name))}]; expected A alone, as the default");
            }
        }

        // (c) Two creates of one name (case-insensitive), each order: the first lands, the second is
        //     refused, and the stored spelling is the first's.
        foreach (var (firstName, secondName) in new[] { ("Meeting", "meeting"), ("meeting", "Meeting") })
        {
            var (repository, overlap, _, _) = await NewModeSaveRaceStoreAsync(Path.Combine(root, $"duplicate-create-{path}-{firstName}-first"));
            var (first, second) = await RunModeOperationsInOrderAsync(overlap,
                () => ModeSaveCreateAsync(repository, path, firstName, 2),
                () => ModeSaveCreateAsync(repository, path, secondName, 3),
                firstGoesFirst: true);
            var left = await repository.ListAsync();
            Assert(first == "saved" && second == refusal,
                $"{path}: creating '{firstName}' then '{secondName}' answered [{first}, {second}]; expected [saved, {refusal}]");
            var meetings = left.Where(item => string.Equals(item.Name, "meeting", StringComparison.OrdinalIgnoreCase)).ToList();
            Assert(meetings.Count == 1 && meetings.Single().Name == firstName && left.Count == 3 && left.Count(item => item.IsDefault) == 1,
                $"{path}: creating '{firstName}' then '{secondName}' left [{string.Join(", ", left.Select(item => item.Name))}]");
        }
    }

    // The Modes page itself, without a race: an editor still showing a mode another writer deleted
    // saves it as an update, which is refused rather than inserting the mode again.
    {
        var db = new ApplicationDb(new TestPaths(Path.Combine(root, "stale-editor")));
        await db.InitializeAsync();
        var repository = new ModeRepository(db);
        var other = new Mode { Name = "B", SortOrder = 1 };
        await repository.UpsertAsync(other);
        var settings = new PortableSettingsService(new MemoryPrivateFileService(), Path.Combine(root, "stale-editor-settings.json"));
        var editor = new ModesViewModel(repository, settings);
        await editor.RefreshAsync();
        editor.Selected = editor.Items.Single(item => item.Id == other.Id);
        // What the Linux mode editor captures as it opens, and puts back on Cancel or the window's X.
        var opened = editor.CaptureEditorState();
        editor.Name = "B renamed";
        Assert(await new ModeRepository(db).DeleteSafelyAsync(other.Id), "the outside writer could not delete B");
        await editor.SaveAsync();
        Assert(editor.Status.ErrorCode == "modes.not_found" && editor.Status.Message == "The mode no longer exists.",
            $"saving a mode another writer deleted showed {editor.Status.ErrorCode}: {editor.Status.Message}");
        Assert((await repository.ListAsync()).All(item => item.Id != other.Id), "saving a deleted mode wrote it back");
        // The refused save drops the deleted mode's card, as a refused delete does (#2667); a card
        // left listed and selected would fail every later Save the same way.
        Assert(editor.Items.All(item => item.Id != other.Id) && editor.Selected?.Id != other.Id,
            $"after a save refused as modes.not_found the page still lists the deleted mode ({editor.Items.Count} cards) " +
            $"or has it selected ({editor.Selected?.Name})");
        Assert(editor.Selected is not null && editor.Items.Contains(editor.Selected),
            "after a save refused as modes.not_found nothing listed is selected");

        // Cancel after that refusal must not put the deleted mode back as the selection: the page
        // would highlight no card and the bottom bar would read "Mode: None" while settings name the
        // fallback. It falls back as after a delete, with the fallback's own values in the editor.
        editor.RestoreEditorState(opened);
        AssertRestoreFellBack(editor, settings, other.Id, "a Cancel after a save refused as modes.not_found");

        // The same for a delete refused as not_found from the editor (#2667).
        var third = new Mode { Name = "C", SortOrder = 2 };
        await repository.UpsertAsync(third);
        await editor.RefreshAsync();
        editor.Selected = editor.Items.Single(item => item.Id == third.Id);
        opened = editor.CaptureEditorState();
        Assert(await new ModeRepository(db).DeleteSafelyAsync(third.Id), "the outside writer could not delete C");
        await editor.DeleteAsync();
        Assert(editor.Status.ErrorCode == "modes.not_found", $"deleting a mode already gone showed {editor.Status.ErrorCode}");
        editor.RestoreEditorState(opened);
        AssertRestoreFellBack(editor, settings, third.Id, "a Cancel after a delete refused as modes.not_found");

        // An ordinary Cancel still restores exactly what it captured, selection included.
        var hyper = editor.Items.Single(item => item.IsDefault);
        editor.Selected = hyper;
        opened = editor.CaptureEditorState();
        editor.Language = "fr";
        editor.Name = "Abandoned";
        editor.RestoreEditorState(opened);
        Assert(ReferenceEquals(editor.Selected, hyper) && editor.Name == opened.Name && editor.Language == opened.Language,
            $"an ordinary Cancel restored {editor.Selected?.Name}/{editor.Name}/{editor.Language}");

        // A create from the same page still inserts.
        editor.NewCommand.Execute(null);
        editor.Name = "Fresh";
        await editor.SaveAsync();
        Assert(!editor.Status.HasError && (await repository.ListAsync()).Any(item => item.Name == "Fresh"),
            $"a create from the Modes page failed: {editor.Status.ErrorCode}: {editor.Status.Message}");
    }
}

static void AssertRestoreFellBack(ModesViewModel editor, PortableSettingsService settings, Guid gone, string what)
{
    Assert(editor.Selected is { } selected && selected.Id != gone && editor.Items.Contains(selected),
        $"{what} selected {editor.Selected?.Name ?? "nothing"} ({(editor.Selected is null ? "null" : editor.Items.Contains(editor.Selected) ? "listed" : "not listed")})");
    Assert(!editor.IsCreating, $"{what} left the editor creating");
    Assert(editor.Name == editor.Selected!.Name, $"{what} left '{editor.Name}' in the editor for {editor.Selected.Name}");
    Assert(settings.Get<string>("selectedModeId") == editor.Selected.Id.ToString("D"),
        $"{what} left settings naming {settings.Get<string>("selectedModeId")}, not the selected {editor.Selected.Id:D}");
}

static async Task<(ModeRepository Repository, ModeReadOverlapInterceptor Overlap, Mode A, Mode B)> NewModeSaveRaceStoreAsync(string directory)
{
    Directory.CreateDirectory(directory);
    var overlap = new ModeReadOverlapInterceptor(TimeSpan.FromSeconds(2));
    var options = new DbContextOptionsBuilder<HyperWhisper.Data.HyperWhisperDbContext>()
        .UseSqlite($"Data Source={Path.Combine(directory, "hyperwhisper.db")}")
        .AddInterceptors(overlap)
        .Options;
    var database = new ApplicationDb(() => new HyperWhisper.Data.HyperWhisperDbContext(options));
    await database.MigrateAsync();
    var repository = new ModeRepository(database);
    var a = new Mode { Name = "A", IsDefault = true, SortOrder = 0 };
    var b = new Mode { Name = "B", IsDefault = false, SortOrder = 1 };
    await repository.UpsertAsync(a);
    await repository.UpsertAsync(b);
    return (repository, overlap, a, b);
}

static Mode Renamed(Mode mode, string name) { mode.Name = name; return mode; }

// Starts one operation, waits until the interceptor holds its read of the modes, then starts the
// other. Answers in argument order, whichever ran first.
static async Task<(string First, string Second)> RunModeOperationsInOrderAsync(
    ModeReadOverlapInterceptor overlap, Func<Task<string>> first, Func<Task<string>> second, bool firstGoesFirst)
{
    static Task<string> Start(Func<Task<string>> operation) => Task.Run(async () =>
    {
        try { return await operation(); }
        catch (ModeRuleViolationException rule) { return rule.Code; }
        catch (ArgumentException) { return "refused"; }
        catch (Exception exception) { return exception.GetType().Name; }
    });
    overlap.Armed = true;
    try
    {
        var leader = Start(firstGoesFirst ? first : second);
        await overlap.FirstReadHeld.WaitAsync(TimeSpan.FromSeconds(30));
        var follower = Start(firstGoesFirst ? second : first);
        var answers = await Task.WhenAll(leader, follower).WaitAsync(TimeSpan.FromSeconds(60));
        return firstGoesFirst ? (answers[0], answers[1]) : (answers[1], answers[0]);
    }
    finally { overlap.Armed = false; }
}

// The Local API's patch of a name only (ApplicationLocalApiBackend.PatchModeAsync): the flag is the
// stored row's, as for a body that never mentions isDefault.
static async Task<string> ModeSaveApiPatchNameAsync(ModeRepository repository, Guid id, string name) =>
    await ModeSaveApiAsync(repository, id, (existing, stored) =>
    {
        var mode = stored!;
        var wasDefault = mode.IsDefault;
        var storedName = mode.Name;
        mode.Name = name;
        mode.ModifiedDate = DateTime.UtcNow;
        ModeSaveApiEnsureUniqueName(mode, existing);
        if (SharedCoreBridge.CheckModeNameChange(wasDefault, storedName, mode.Name) == PortableModeNameChange.RejectedDefaultIsFixed)
            throw new ArgumentException("The default mode's name cannot be changed.");
        return mode;
    }) is null ? "not found" : "saved";

static async Task<string> ModeSaveCreateAsync(ModeRepository repository, string path, string name, int sortOrder)
{
    if (path == "page")
    {
        await ModeSavePageCreateAsync(repository, new Mode { Name = name, SortOrder = sortOrder });
        return "saved";
    }
    // The Local API's create (ApplicationLocalApiBackend.CreateModeAsync).
    await ModeSaveApiAsync(repository, null, (existing, _) =>
    {
        var mode = new Mode { Id = Guid.NewGuid(), Name = name, SortOrder = sortOrder, IsDefault = existing.Count == 0 };
        ModeSaveApiEnsureUniqueName(mode, existing);
        return mode;
    });
    return "saved";
}

static void ModeSaveApiEnsureUniqueName(Mode mode, IReadOnlyList<Mode> existing)
{
    if (existing.Any(item => item.Id != mode.Id && string.Equals(item.Name, mode.Name, StringComparison.OrdinalIgnoreCase)))
        throw new ArgumentException("A mode with that name already exists.");
}

// The save entry points under test. Kept apart so the same cases can be run against the code
// before issue #2748, where these were UpsertSafelyAsync and the Local API's own read-check-write.
static async Task<string> ModeSavePageUpdateAsync(ModeRepository repository, Mode mode)
{
    await repository.UpdateSafelyAsync(mode);
    return "saved";
}

static Task ModeSavePageCreateAsync(ModeRepository repository, Mode mode) => repository.CreateSafelyAsync(mode);

static Task<Mode?> ModeSaveApiAsync(ModeRepository repository, Guid? updateId, Func<IReadOnlyList<Mode>, Mode?, Mode> prepare)
    => repository.SaveAtomicallyAsync(updateId, prepare);

// Issue #2667: a delete refused because another writer had removed a mode only set Status, so the
// Modes page kept a card for a row that was gone.
static async Task RunModeDeleteStaleCardTestsAsync(string root)
{
    var db = new ApplicationDb(new TestPaths(root));
    await db.InitializeAsync();
    var repository = new ModeRepository(db);
    var outsideWriter = new ModeRepository(db);
    var editor = new ModesViewModel(repository);
    var other = new Mode { Name = "B", SortOrder = 1 };
    await repository.UpsertAsync(other);
    await editor.RefreshAsync();
    Assert(editor.Items.Count == 2, $"expected Hyper and B, got {editor.Items.Count} modes");

    // The issue's steps: Hyper's editor is open with an edit not yet saved, B's row goes, and
    // Delete Mode on Hyper is refused as the last mode.
    var hyper = editor.Items.Single(item => item.IsDefault);
    editor.Selected = hyper;
    editor.CustomInstructions = "typed, not saved";
    Assert(await outsideWriter.DeleteAsync(other.Id), "the outside writer could not delete B");
    await editor.DeleteAsync();
    Assert(editor.Status.ErrorCode == "modes.last_mode" && editor.Status.Message == "Cannot delete the last remaining mode.",
        $"the refused delete showed {editor.Status.ErrorCode}: {editor.Status.Message}");
    Assert(editor.Items.Count == 1 && editor.Items.Single().Id == hyper.Id,
        $"after the refused delete the Modes page lists [{string.Join(", ", editor.Items.Select(item => item.Name))}], expected only Hyper");
    // The selected mode keeps its instance, so the editor's Cancel (which restores Selected by
    // reference) and the next save still find it in the list.
    Assert(ReferenceEquals(editor.Selected, hyper) && editor.Items.Contains(hyper),
        "the refused delete left Selected on an instance the list no longer holds");
    Assert(editor.CustomInstructions == "typed, not saved", "the refused delete threw away the open editor's unsaved edit");
    Assert((await repository.ListAsync()).Single().Id == hyper.Id, "the refused delete changed the stored modes");

    // A delete of a mode that is already gone reloads the list the same way, and selects what is left.
    var gone = new Mode { Name = "C", SortOrder = 2 };
    await repository.UpsertAsync(gone);
    await editor.RefreshAsync();
    editor.Selected = editor.Items.Single(item => item.Id == gone.Id);
    Assert(await outsideWriter.DeleteAsync(gone.Id), "the outside writer could not delete C");
    await editor.DeleteAsync();
    Assert(editor.Status.ErrorCode == "modes.not_found", $"deleting a mode already gone showed {editor.Status.ErrorCode}");
    Assert(editor.Items.Count == 1 && editor.Items.Single().Id == hyper.Id,
        $"after deleting a mode already gone the Modes page lists [{string.Join(", ", editor.Items.Select(item => item.Name))}]");
    Assert(editor.Selected is { } fallback && editor.Items.Contains(fallback) && fallback.Id == hyper.Id,
        "deleting a mode already gone left Selected on it");

    // The reload copies the stored values onto the selected mode, the default flag among them. When
    // the outside writer removed the default, the repository moved the flag onto the selected mode,
    // and the editor's name lock and default warning (IsDefaultModeSelected) must follow it.
    var promoted = new Mode { Name = "D", SortOrder = 3 };
    await repository.UpsertAsync(promoted);
    await editor.RefreshAsync();
    editor.Selected = editor.Items.Single(item => item.Id == promoted.Id);
    Assert(!editor.IsDefaultModeSelected, "D was the default before the outside delete");
    Assert(await outsideWriter.DeleteSafelyAsync(hyper.Id), "the outside writer could not delete the default");
    var raised = new List<string?>();
    editor.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
    await editor.DeleteAsync();
    Assert(editor.Status.ErrorCode == "modes.last_mode", $"deleting the promoted last mode showed {editor.Status.ErrorCode}");
    Assert(editor.Selected is { IsDefault: true } && editor.Selected.Id == promoted.Id,
        "the refused delete did not bring the moved default flag onto the selected mode");
    Assert(editor.IsDefaultModeSelected && raised.Contains(nameof(ModesViewModel.IsDefaultModeSelected)),
        $"after the refused delete IsDefaultModeSelected was {editor.IsDefaultModeSelected} and " +
        $"{(raised.Contains(nameof(ModesViewModel.IsDefaultModeSelected)) ? "was" : "was not")} notified, so the editor left the default's name unlocked");
}

static async Task RunModeEditorSelectionTestsAsync(string root)
{
    var paths = new TestPaths(root);
    var database = new ApplicationDb(paths);
    var files = new MemoryPrivateFileService();
    var settings = new PortableSettingsService(files, paths);
    using var shell = new ApplicationShellViewModel(database, settings);
    await shell.InitializeAsync();
    var repository = new ModeRepository(database);
    var active = new Mode { Name = "Active", SortOrder = 1 };
    var other = new Mode { Name = "Email", SortOrder = 2 };
    await repository.UpsertAsync(active);
    await repository.UpsertAsync(other);
    await shell.ReloadModesAsync();
    shell.Modes.Selected = shell.Modes.Items.Single(item => item.Id == active.Id);

    async Task AssertActive(string step)
    {
        var restarted = new PortableSettingsService(files, paths);
        restarted.Load();
        Assert(shell.Modes.Selected?.Id == active.Id && settings.Get<string>("selectedModeId") == active.Id.ToString("D")
            && restarted.Get<string>("selectedModeId") == active.Id.ToString("D"), $"{step} changed the active mode");
        var reloaded = new ModesViewModel(repository, restarted);
        await reloaded.RefreshAsync();
        Assert(reloaded.Selected?.Id == active.Id, $"{step} changed the active mode after restart");
    }

    var card = shell.Modes.Items.Single(item => item.Id == other.Id);
    var editor = shell.Modes.CreateEditor(card);
    editor.BeginEditorSession();
    await AssertActive("Opening the gear");
    Assert(editor.Name == other.Name && !editor.IsDefaultModeSelected, "the editor loaded the active mode");
    editor.Name = "Abandoned";
    editor.EndEditorSession();
    editor.ReloadSelected();
    await AssertActive("Cancel");
    Assert(card.Name == other.Name && editor.Name == other.Name, "Cancel kept the abandoned name");

    editor = shell.Modes.CreateEditor(card);
    editor.Name = "Renamed";
    await editor.SaveAsync();
    Assert(!editor.Status.HasError, editor.Status.Message);
    await shell.ReloadModesAsync();
    await AssertActive("Saving an inactive mode");
    Assert(shell.Modes.Items.Single(item => item.Id == other.Id).Name == "Renamed" && shell.Modes.Selected!.Name == active.Name,
        "Save changed the wrong card");

    editor = shell.Modes.CreateEditor(shell.Modes.Items.Single(item => item.Id == other.Id));
    await editor.DeleteAsync();
    await shell.ReloadModesAsync();
    await AssertActive("Deleting an inactive mode");
    Assert(shell.Modes.Items.All(item => item.Id != other.Id), "Delete kept the edited card");

    editor = shell.Modes.CreateEditor(null);
    await AssertActive("Opening Create Mode");
    editor.Name = "New";
    await editor.SaveAsync();
    await shell.ReloadModesAsync();
    Assert(shell.Modes.Selected?.Name == "New", "a new mode did not become active on Save");
}

static async Task RunPersistentInstructionsUntickTestsAsync(string root)
{
    var db = new ApplicationDb(new TestPaths(root));
    await db.InitializeAsync();
    var repository = new ModeRepository(db);
    var editor = new ModesViewModel(repository);
    await editor.RefreshAsync();
    editor.UserPromptEnabled = true;
    editor.UserSystemPrompt = "Keep the dictated wording.";
    await editor.SaveAsync();
    await editor.RefreshAsync();
    Assert(editor.UserPromptEnabled && editor.UserSystemPrompt == "Keep the dictated wording.",
        "the saved prompt did not re-open ticked");

    editor.UserPromptEnabled = false;
    await editor.SaveAsync();
    Assert(!editor.Status.HasError && string.IsNullOrEmpty((await repository.ListAsync()).Single().UserSystemPrompt),
        "unticking Persistent Instructions kept the stored prompt");
    Assert(editor.UserSystemPrompt.Length == 0, "the hidden prompt could be brought back by re-ticking");
    await editor.RefreshAsync();
    Assert(!editor.UserPromptEnabled && editor.UserSystemPrompt.Length == 0, "the cleared prompt re-opened ticked");
    editor.UserSystemPrompt = new string('p', 8001);
    await editor.SaveAsync();
    Assert(!editor.Status.HasError && string.IsNullOrEmpty((await repository.ListAsync()).Single().UserSystemPrompt),
        "a hidden over-long prompt refused the save or was stored");
}

static async Task RunDictationModeTestsAsync(string root)
{
    var db = new ApplicationDb(new TestPaths(root));
    await db.InitializeAsync();
    var repository = new ModeRepository(db);
    var editor = new ModesViewModel(repository);
    foreach (var provider in new[] { "assemblyai", "hyperwhisper" })
    {
        var mode = new Mode { Name = "Dictation " + provider, ProviderType = "cloud", CloudProvider = provider, CloudAccuracyTier = "assemblyAI", CloudTranscriptionModel = "dictation", Language = "ja", PostProcessingMode = 0 };
        await repository.UpsertAsync(mode);
        editor.Selected = mode;
        Assert(editor.IsDictation && !editor.ShowMedicalDomain, "Dictation did not hide Medical Mode");
        Assert(editor.DictationLanguages.Count == 32 && !editor.DictationLanguages.Contains("auto"), "Dictation language picker is inaccurate");
        Assert(editor.CloudTierModels.Contains("dictation"), "The cloud model picker lacks Dictation");
        Assert(ReferenceEquals(editor.CloudTierModels, editor.CloudTierModels), "The tier picker rebuilds its list while selection commits");
        await editor.SaveAsync();
        var saved = (await repository.ListAsync()).Single(row => row.Id == mode.Id);
        Assert(saved.CloudTranscriptionModel == "dictation" && saved.Language == "ja" && saved.PostProcessingMode == 0, "Saving changed Dictation, language or explicit processing settings");
        editor.Selected = saved;
        Assert(editor.IsDictation && editor.TranscriptionModel == "dictation", "Reopening lost Dictation");
        editor.Language = "auto";
        await editor.SaveAsync();
        Assert(editor.Status.ErrorCode == "modes.dictation_selection", "Dictation accepted Auto");
    }

    var ordinary = new Mode { Name = "Ordinary language", ProviderType = "cloud", CloudProvider = "assemblyai", CloudTranscriptionModel = "universal-3-pro", Language = "en" };
    await repository.UpsertAsync(ordinary);
    editor.Selected = ordinary;
    Assert(editor.DictationLanguage is null, "A hidden Dictation picker exposed the ordinary language");
    editor.Language = "pl";
    editor.DictationLanguage = null; // Avalonia clears selections absent from ItemsSource.
    editor.DictationLanguage = "en"; // Hidden picker cannot write a selection either.
    await editor.SaveAsync();
    var ordinarySaved = (await repository.ListAsync()).Single(row => row.Id == ordinary.Id);
    Assert(ordinarySaved.Language == "pl", "The hidden Dictation picker changed Polish to Auto or English");
    editor.Selected = ordinarySaved;
    editor.CloudTranscriptionModel = "dictation";
    Assert(editor.DictationLanguage is null && editor.Language == "pl", "An unsupported Dictation language was silently rewritten");
    await editor.SaveAsync();
    Assert(editor.Status.ErrorCode == "modes.dictation_selection", "An unsupported Dictation language was accepted");
    editor.DictationLanguage = "ja";
    Assert(editor.Language == "ja", "The visible Dictation picker did not update the language");

    foreach (var route in new[] { "byok-model", "cloud-model", "provider", "tier" })
    {
        var medical = new Mode { Name = "Medical transition " + route, ProviderType = "cloud", CloudProvider = "hyperwhisper", CloudAccuracyTier = "assemblyAI", CloudTranscriptionModel = "universal-3-pro", CloudTranscriptionDomain = "medical", Language = "en" };
        await repository.UpsertAsync(medical);
        editor.Selected = medical;
        Assert(editor.CloudDomain == "medical", "Loading a medical mode discarded its domain");
        switch (route)
        {
            case "byok-model":
                editor.IsYourProviderSource = true;
                editor.CloudProvider = "assemblyai";
                editor.CloudTranscriptionModel = "dictation";
                break;
            case "cloud-model": editor.CloudTierModel = "dictation"; break;
            case "provider":
                editor.CloudProvider = "assemblyai";
                editor.CloudTranscriptionModel = "dictation";
                editor.CloudDomain = "medical";
                editor.CloudProvider = "hyperwhisper";
                break;
            case "tier":
                editor.CloudAccuracyTier = "elevenlabs";
                editor.TranscriptionModel = "dictation";
                editor.CloudAccuracyTier = "assemblyAI";
                break;
        }
        Assert(editor.IsDictation && editor.CloudDomain == "", "Dictation retained an inaccessible medical domain after " + route);
        await editor.SaveAsync();
        var saved = (await repository.ListAsync()).Single(row => row.Id == medical.Id);
        Assert(!editor.Status.HasError && saved.CloudTranscriptionModel == "dictation" && saved.CloudTranscriptionDomain is null, "Dictation failed to save after " + route);
    }

    var invalid = new Mode { Name = "Invalid restored Dictation", ProviderType = "cloud", CloudProvider = "assemblyai", CloudTranscriptionModel = "dictation", CloudTranscriptionDomain = "medical", Language = "en" };
    editor.Selected = invalid;
    Assert(editor.CloudDomain == "medical", "Loading an invalid mode silently rewrote its domain");
    await editor.SaveAsync();
    Assert(editor.Status.ErrorCode == "modes.dictation_selection", "Restored Dictation with a medical domain bypassed validation");
}

/// <summary>
/// A mode saved before the 2026-10 Haiku retirement stores "anthropic:claude-haiku-4-5".
/// The picker lists only Haiku 5.5, so a raw load left it blank on every existing mode.
/// </summary>
static async Task RunCloudPostProcessingModelLoadTestsAsync(string root)
{
    var db = new ApplicationDb(new TestPaths(root));
    await db.InitializeAsync();
    var repository = new ModeRepository(db);
    var editor = new ModesViewModel(repository);

    Assert(!editor.HyperWhisperCloudModels.Contains("anthropic:claude-haiku-4-5"),
        "the picker still lists the retired Haiku 4.5");
    Assert(editor.HyperWhisperCloudModels.Contains("anthropic:claude-haiku-5-5"),
        "the picker does not list Haiku 5.5");

    var legacy = new Mode
    {
        Name = "Legacy Haiku",
        PostProcessingMode = 1,
        PostProcessingProvider = "hyperwhisper",
        CloudPostProcessingModel = "anthropic:claude-haiku-4-5",
    };
    await repository.UpsertAsync(legacy);
    editor.Selected = legacy;
    Assert(editor.HyperWhisperCloudModel == "anthropic:claude-haiku-5-5",
        $"a stored anthropic:claude-haiku-4-5 loaded as '{editor.HyperWhisperCloudModel}', not the Haiku 5.5 row");
    Assert(editor.HyperWhisperCloudModels.Contains(editor.HyperWhisperCloudModel),
        "the loaded cloud post-processing model is not a picker row");

    foreach (var provider in new[] { "hyperwhisper", "hyperwhisper_cloud", "HyperWhisperCloud" })
    {
        legacy.PostProcessingProvider = provider;
        editor.ReloadSelected();
        Assert(editor.IsPpHwCloudSource && editor.ShowCloudPostProcessingPanel && !editor.IsPpYourProviderSource,
            $"the editor opened {provider} on the API key source");
        await editor.SaveAsync();
        Assert(!editor.Status.HasError && (await repository.ListAsync()).Single(item => item.Id == legacy.Id)
            .PostProcessingProvider == "hyperwhispercloud", $"could not save the cloud alias {provider}");
    }

    // A listed value loads unchanged; an unknown provider is left alone, not rewritten.
    // The row must be present: if the core catalog failed to load, the fallback list holds
    // only Haiku 5.5 and this check must fail rather than pass vacuously.
    Assert(editor.HyperWhisperCloudModels.Contains("groq:openai/gpt-oss-120b"),
        "the picker does not list groq:openai/gpt-oss-120b; did the core catalog load?");
    Assert(HyperWhisper.ModelReadiness.CloudPostProcessingCatalog.Canonicalize("groq:openai/gpt-oss-120b")
            == "groq:openai/gpt-oss-120b",
        "a listed cloud post-processing value was rewritten");
    // The engine and model match case-insensitively, like Windows FromString, macOS
    // fromStorageValue and hw-backup; the result is the catalog's own spelling.
    var mixedRetired = HyperWhisper.ModelReadiness.CloudPostProcessingCatalog.Canonicalize("Anthropic:claude-haiku-4-5");
    Assert(mixedRetired == "anthropic:claude-haiku-5-5",
        $"a stored Anthropic:claude-haiku-4-5 canonicalised to '{mixedRetired}', not anthropic:claude-haiku-5-5");
    var mixedListed = HyperWhisper.ModelReadiness.CloudPostProcessingCatalog.Canonicalize("GROQ:OpenAI/GPT-OSS-120B");
    Assert(mixedListed == "groq:openai/gpt-oss-120b",
        $"a mixed-case listed value canonicalised to '{mixedListed}', not groq:openai/gpt-oss-120b");
    Assert(HyperWhisper.ModelReadiness.CloudPostProcessingCatalog.Canonicalize("nosuchvendor:x") == "nosuchvendor:x",
        "an unknown provider was rewritten");
}

/// <summary>
/// The HyperWhisper Cloud Provider row is a COMPANY, read from the catalog (#837).
///
/// It used to be a hand-kept array of 12 tier ids that the picker labelled from
/// `modes.cloudAccuracy.&lt;tierId&gt;.label` in 80 translation files, so Linux drew
/// "Grok STT" where macOS and Windows drew "SpaceXAI". These checks pin the 3 things
/// that change: the rows are companies, a company that owns 2 tiers is ONE row whose
/// model decides the tier, and the Model row is never blank.
/// </summary>
/// <summary>
/// Issue #1709: a CLOUD mode with no stored provider opens the editor on
/// HyperWhisper Cloud — the provider its card shows and the router runs — not on
/// ElevenLabs. A local mode keeps the editor's BYOK default for when it is
/// switched to cloud, and a non-blank provider is loaded as stored.
/// </summary>
static async Task RunBlankCloudProviderEditorLoadTestsAsync(string root)
{
    var db = new ApplicationDb(new TestPaths(root));
    await db.InitializeAsync();
    var repository = new ModeRepository(db);
    var editor = new ModesViewModel(repository);

    foreach (var blank in new string?[] { null, "", "   " })
    {
        var mode = new Mode
        {
            Name = $"Blank cloud {blank?.Length.ToString() ?? "null"}",
            ProviderType = "cloud",
            CloudProvider = blank,
            CloudAccuracyTier = "elevenLabsScribeV2",
            Language = "en",
        };
        await repository.UpsertAsync(mode);
        editor.Selected = mode;
        var label = blank is null ? "<null>" : $"'{blank}'";
        Assert(editor.CloudProvider == "hyperwhisper",
            $"a cloud mode with cloudProvider {label} opened the editor on '{editor.CloudProvider}', not hyperwhisper");
        Assert(mode.CloudProvider == blank, "loading the editor rewrote the stored provider");
    }

    var byok = new Mode { Name = "BYOK cloud", ProviderType = "cloud", CloudProvider = "deepgram", Language = "en" };
    await repository.UpsertAsync(byok);
    editor.Selected = byok;
    Assert(editor.CloudProvider == "deepgram", $"a deepgram mode opened on '{editor.CloudProvider}'");

    // Issue #601 changed this case on purpose: a retired standalone provider is no longer in
    // CloudProviders, so the editor folds it on load (as the startup pass does) instead of
    // opening a vendor combo with no selection. The stored row is still not rewritten by a load.
    var legacy = new Mode { Name = "Legacy cloud", ProviderType = "cloud", CloudProvider = "googlespeech", Language = "en" };
    await repository.UpsertAsync(legacy);
    editor.Selected = legacy;
    Assert(editor.CloudProvider == "hyperwhisper" && editor.IsHwCloudSource,
        $"a legacy googlespeech mode opened on '{editor.CloudProvider}', not the HyperWhisper Cloud segment");
    Assert(legacy.CloudProvider == "googlespeech", "loading the editor rewrote a legacy stored provider");

    var local = new Mode { Name = "Local", ProviderType = "local", LocalEngine = "whisper", ModelType = "base", Language = "en" };
    await repository.UpsertAsync(local);
    editor.Selected = local;
    Assert(editor.CloudProvider == "elevenlabs",
        $"a local mode's editor BYOK default moved to '{editor.CloudProvider}'");
}

/// <summary>
/// Issue #601, the done-when. A mode stored with a retired standalone provider could not
/// transcribe on this head at all: the router mapped it to GoogleChirp/AzureMai, whose request
/// carried no base URL, and the core refused it before any I/O. <see cref="ApplicationDb.InitializeAsync"/>
/// now folds such rows onto HyperWhisper Cloud once at startup, with the native heads' tier rule,
/// and the request the real router builds for the folded row has a base URL.
/// </summary>
static async Task RunLegacyCloudProviderFoldTestsAsync(string root)
{
    Directory.CreateDirectory(root);
    var database = new ApplicationDb(new TestPaths(root));
    await database.MigrateAsync();
    var repository = new ModeRepository(database);

    Mode Cloud(string name, string? provider, string tier) => new()
    {
        Name = name, ProviderType = "cloud", CloudProvider = provider, CloudAccuracyTier = tier, Language = "en",
    };
    var google = Cloud("Legacy Google", "googlespeech", "");
    var googleDefaultTier = Cloud("Legacy Google default tier", "googleSpeech", "deepgramNova3");
    var azure = Cloud("Legacy Azure", "microsoftazurespeech", "deepgramNova3");
    // This head's Mode editor pre-fills elevenLabsScribeV2, so a GUI-made legacy row carries it
    // (the row #601 measured): a default, not a choice, because the tier never dispatched.
    var googleEditorDefault = Cloud("Legacy Google editor default", "googlespeech", "elevenLabsScribeV2");
    // A user who paired a legacy provider with a tier of their own keeps it (both native heads).
    var azureCustom = Cloud("Legacy Azure custom tier", "microsoftAzureSpeech", "assemblyAI");
    // Controls the fold must not touch. A camelCase BYOK id is lower-cased by the shared
    // normalizer, but this pass rewrites legacy aliases only.
    var byok = Cloud("BYOK Deepgram", "deepgram", "deepgramNova3");
    var byokCamel = Cloud("BYOK Gemini Transcribe", "geminiTranscribe", "");
    var blank = Cloud("Blank provider", null, "deepgramNova3");
    var local = new Mode { Name = "Local legacy column", ProviderType = "local", LocalEngine = "whisper", ModelType = "base", Language = "en" };
    var all = new[] { google, googleDefaultTier, googleEditorDefault, azure, azureCustom, byok, byokCamel, blank, local };
    foreach (var mode in all) await repository.UpsertAsync(mode);
    // The local row's column is written raw, after the upsert, because the fold is provider-only
    // and the provider column is what matters.
    await using (var context = database.CreateContext())
    {
        var row = await context.Modes.SingleAsync(item => item.Id == local.Id);
        row.CloudProvider = "googlespeech";
        await context.SaveChangesAsync();
    }

    await database.InitializeAsync();

    async Task<Mode> Stored(Mode mode)
    {
        await using var context = database.CreateContext();
        return await context.Modes.AsNoTracking().SingleAsync(item => item.Id == mode.Id);
    }
    var foldedGoogle = await Stored(google);
    Assert(foldedGoogle.CloudProvider == "hyperwhisper" && foldedGoogle.CloudAccuracyTier == "geminiTranscribe",
        $"a googlespeech row with a blank tier read '{foldedGoogle.CloudProvider}' / '{foldedGoogle.CloudAccuracyTier}' after InitializeAsync, not hyperwhisper / geminiTranscribe");
    var foldedGoogleDefault = await Stored(googleDefaultTier);
    Assert(foldedGoogleDefault.CloudProvider == "hyperwhisper" && foldedGoogleDefault.CloudAccuracyTier == "geminiTranscribe",
        $"a googleSpeech row on the default tier read '{foldedGoogleDefault.CloudProvider}' / '{foldedGoogleDefault.CloudAccuracyTier}'");
    var foldedGoogleEditorDefault = await Stored(googleEditorDefault);
    Assert(foldedGoogleEditorDefault.CloudProvider == "hyperwhisper" && foldedGoogleEditorDefault.CloudAccuracyTier == "geminiTranscribe",
        $"a googlespeech row on the editor's default tier read '{foldedGoogleEditorDefault.CloudProvider}' / '{foldedGoogleEditorDefault.CloudAccuracyTier}'");
    var foldedAzure = await Stored(azure);
    Assert(foldedAzure.CloudProvider == "hyperwhisper" && foldedAzure.CloudAccuracyTier == "azureMaiTranscribe",
        $"a microsoftazurespeech row on the default tier read '{foldedAzure.CloudProvider}' / '{foldedAzure.CloudAccuracyTier}'");
    var foldedAzureCustom = await Stored(azureCustom);
    Assert(foldedAzureCustom.CloudProvider == "hyperwhisper" && foldedAzureCustom.CloudAccuracyTier == "assemblyAI",
        $"the fold overwrote a customised tier: '{foldedAzureCustom.CloudProvider}' / '{foldedAzureCustom.CloudAccuracyTier}'");
    Assert((await Stored(byok)).CloudProvider == "deepgram" && (await Stored(byok)).CloudAccuracyTier == "deepgramNova3",
        "the fold touched a BYOK deepgram row");
    Assert((await Stored(byokCamel)).CloudProvider == "geminiTranscribe", "the fold rewrote a non-legacy provider id");
    Assert((await Stored(blank)).CloudProvider is null, "the fold wrote a blank provider");
    // A local row is folded too, as Windows and macOS do: the column is provider-only, and a
    // local mode switched to cloud in the editor must not resurrect the retired id.
    Assert((await Stored(local)).CloudProvider == "hyperwhisper", "a local row kept its retired cloud provider");

    // Idempotent: a second start writes nothing and changes nothing.
    var before = (await repository.ListAsync()).Select(item => (item.Id, item.CloudProvider, item.CloudAccuracyTier)).OrderBy(item => item.Id).ToList();
    await database.InitializeAsync();
    var after = (await repository.ListAsync()).Select(item => (item.Id, item.CloudProvider, item.CloudAccuracyTier)).OrderBy(item => item.Id).ToList();
    Assert(before.SequenceEqual(after), "a second InitializeAsync changed a folded row");

    // The done-when's second half, through the real router: the folded row's request is a
    // HyperWhisper Cloud request WITH a base URL. Before the fold it was GoogleChirp with none.
    var audio = Path.Combine(root, "legacy.wav");
    await File.WriteAllBytesAsync(audio, [1]);
    foreach (var source in new[] { google, googleEditorDefault, azure, azureCustom })
    {
        var mode = await Stored(source);
        var cloud = new LanguageRecordingCloud();
        var engine = new FakeTranscriber((_, _, _) => Task.FromResult(PortableTranscriptionResult.Success("local", "local")));
        using var router = new ModeAwareTranscriptionRouter(engine, engine, cloud);
        var result = await router.TranscribeAsync(audio, new TranscriptionWorkflowRequest("en", mode.Name, mode.Id, mode));
        Assert(result.IsSuccess, $"{mode.Name}: the folded row did not transcribe ({result.Failure})");
        var request = cloud.LastRequest;
        Assert(request is not null
            && request.Provider == HyperWhisper.SharedCore.CloudTranscriptionProvider.HyperWhisperCloud
            && !string.IsNullOrWhiteSpace(request.BaseUrl),
            $"{mode.Name}: the router built provider '{request?.Provider}' with base URL '{request?.BaseUrl ?? "<null>"}'");
        Assert(request!.RoutedProvider == SharedCoreBridge.CloudSttProvider(mode.CloudAccuracyTier),
            $"{mode.Name}: routed provider '{request.RoutedProvider}' does not match tier '{mode.CloudAccuracyTier}'");
    }
}

/// <summary>
/// Issue #601, the Mode editor half. The two retired ids are no longer offered, a mode still
/// carrying one opens folded (never on an empty vendor combo), and Save cannot write one.
/// </summary>
static async Task RunLegacyCloudProviderEditorTestsAsync(string root)
{
    var db = new ApplicationDb(new TestPaths(root));
    await db.InitializeAsync();
    var repository = new ModeRepository(db);
    var editor = new ModesViewModel(repository);
    await editor.RefreshAsync();

    Assert(!editor.CloudProviders.Contains("googlespeech", StringComparer.OrdinalIgnoreCase)
        && !editor.CloudProviders.Contains("microsoftazurespeech", StringComparer.OrdinalIgnoreCase),
        $"the Mode editor still offers a retired provider: [{string.Join(", ", editor.CloudProviders)}]");

    // A row written after startup (the fold already ran), e.g. by an older peer through a raw
    // DB write, with the default tier: the editor opens on HyperWhisper Cloud + the alias's tier.
    var stored = new Mode { Name = "Post-start legacy", ProviderType = "cloud", CloudProvider = "microsoftazurespeech", CloudAccuracyTier = "deepgramNova3", Language = "en" };
    await repository.UpsertAsync(stored);
    await editor.RefreshAsync();
    editor.Selected = editor.Items.Single(item => item.Id == stored.Id);
    Assert(editor.CloudProvider == "hyperwhisper" && editor.IsHwCloudSource && !editor.IsYourProviderSource
        && editor.CloudAccuracyTier == "azureMaiTranscribe",
        $"a legacy Azure mode opened on '{editor.CloudProvider}' / '{editor.CloudAccuracyTier}'");
    Assert(editor.CloudAccuracyTiers.Contains(editor.CloudAccuracyTier, StringComparer.Ordinal),
        $"the folded tier '{editor.CloudAccuracyTier}' is not one the tier picker offers");
    await editor.SaveAsync();
    Assert(editor.Status.ErrorCode is null, $"saving a folded legacy mode failed: {editor.Status.ErrorCode}");
    var saved = (await repository.ListAsync()).Single(item => item.Id == stored.Id);
    Assert(saved.CloudProvider == "hyperwhisper" && saved.CloudAccuracyTier == "azureMaiTranscribe",
        $"saving a legacy Azure mode wrote '{saved.CloudProvider}' / '{saved.CloudAccuracyTier}'");

    // A customised tier survives the load-fold and the save.
    var custom = new Mode { Name = "Legacy custom tier", ProviderType = "cloud", CloudProvider = "googlespeech", CloudAccuracyTier = "assemblyAI", Language = "en" };
    await repository.UpsertAsync(custom);
    await editor.RefreshAsync();
    editor.Selected = editor.Items.Single(item => item.Id == custom.Id);
    Assert(editor.CloudProvider == "hyperwhisper" && editor.CloudAccuracyTier == "assemblyAI",
        $"a legacy mode with a customised tier opened on '{editor.CloudProvider}' / '{editor.CloudAccuracyTier}'");
    await editor.SaveAsync();
    var savedCustom = (await repository.ListAsync()).Single(item => item.Id == custom.Id);
    Assert(savedCustom.CloudProvider == "hyperwhisper" && savedCustom.CloudAccuracyTier == "assemblyAI",
        $"saving a legacy mode with a customised tier wrote '{savedCustom.CloudProvider}' / '{savedCustom.CloudAccuracyTier}'");

    // The save path folds on its own, whatever put the id on the view model: it is never
    // written verbatim and never refused as "not a supported provider".
    editor.Selected = editor.Items.Single(item => item.Id == stored.Id);
    editor.CloudProvider = "googlespeech";
    editor.CloudAccuracyTier = "deepgramNova3";
    await editor.SaveAsync();
    Assert(editor.Status.ErrorCode is null, $"saving a view-model-set legacy id failed: {editor.Status.ErrorCode}");
    var resaved = (await repository.ListAsync()).Single(item => item.Id == stored.Id);
    Assert(resaved.CloudProvider == "hyperwhisper" && resaved.CloudAccuracyTier == "geminiTranscribe",
        $"the save path wrote '{resaved.CloudProvider}' / '{resaved.CloudAccuracyTier}' for googlespeech");
}

static async Task RunCloudVendorPickerTestsAsync(string root)
{
    var db = new ApplicationDb(new TestPaths(root));
    await db.InitializeAsync();
    var repository = new ModeRepository(db);
    var editor = new ModesViewModel(repository);

    // Every row is a catalog vendor key, and every tier the allow-list holds belongs
    // to exactly one of them. A tier missing from a group would save fine and then
    // open on a blank Provider row.
    Assert(editor.CloudVendors.Count > 0, "the Provider picker has no companies");
    Assert(editor.CloudVendors.Distinct(StringComparer.OrdinalIgnoreCase).Count() == editor.CloudVendors.Count,
        "a company is listed twice");
    // No pinned count: adding a tier is a data-only catalog edit, and it must not turn
    // this suite red on 3 heads. Pin the shape instead — no tier twice, and a company
    // can own more than 1 tier, so there are at least as many tiers as companies.
    Assert(editor.CloudAccuracyTiers.Distinct(StringComparer.Ordinal).Count() == editor.CloudAccuracyTiers.Count,
        "a cloud tier is listed twice");
    Assert(editor.CloudAccuracyTiers.Count >= editor.CloudVendors.Count,
        $"{editor.CloudAccuracyTiers.Count} tiers for {editor.CloudVendors.Count} companies");

    var mode = new Mode
    {
        Name = "Vendor picker",
        ProviderType = "cloud",
        CloudProvider = "hyperwhisper",
        CloudAccuracyTier = "geminiTranscribe",
        Language = "en",
    };
    await repository.UpsertAsync(mode);
    editor.Selected = mode;

    // Google owns geminiTranscribe AND gemini, and the fold to one row is deliberate.
    Assert(editor.CloudVendor == "google", $"geminiTranscribe sits under '{editor.CloudVendor}', not Google");
    Assert(editor.CloudTierModels.Contains("gemini-3.5-transcribe"), "the Google row lost Gemini 3.5 Transcribe");
    // gemini-2.5-flash-lite stands in for the Gemini tier: 2.5 Flash left the catalog (#3009).
    Assert(editor.CloudTierModels.Contains("gemini-2.5-flash-lite"),
        "the Google row lists one tier only - the Gemini family is missing");

    // The mode chose no model, and the row must still show the one that will run.
    Assert(editor.TranscriptionModel.Length == 0, "this mode was seeded with a model - the check below proves nothing");
    Assert(editor.CloudTierModel == "gemini-3.5-transcribe",
        $"the Model row shows '{editor.CloudTierModel}' for a mode that chose none");

    // Picking a model from the OTHER tier of the same company moves the tier with it.
    // Getting this wrong changes the upstream route, the credits and the vocabulary
    // support, with no visible change in the picker.
    editor.CloudTierModel = "gemini-2.5-flash-lite";
    Assert(editor.CloudAccuracyTier == "gemini", $"the tier stayed '{editor.CloudAccuracyTier}' after a Gemini model");
    Assert(editor.CloudVendor == "google", "the company changed when only the model was picked");
    await editor.SaveAsync();
    var saved = (await repository.ListAsync()).Single(row => row.Id == mode.Id);
    Assert(saved.CloudAccuracyTier == "gemini" && saved.CloudTranscriptionModel == "gemini-2.5-flash-lite",
        $"saved tier '{saved.CloudAccuracyTier}' with model '{saved.CloudTranscriptionModel}'");

    // Changing company lands on that company's default tier AND its default model,
    // so the Model row is never left holding the old company's id.
    editor.Selected = saved;
    editor.CloudVendor = "deepgram";
    Assert(editor.CloudAccuracyTier == "deepgramNova3", $"Deepgram seeded tier '{editor.CloudAccuracyTier}'");
    Assert(editor.CloudTierModel == "nova-3-general", $"Deepgram seeded model '{editor.CloudTierModel}'");
    Assert(editor.CloudTierModel != "gemini-2.5-flash-lite" && !editor.CloudTierModels.Contains("gemini-2.5-flash-lite"),
        "the previous company's model survived the change");

    // The dialog re-applies the Model selection after a list change, and the two-way
    // binding writes the DISPLAY fallback back. A mode that chose no model must still
    // save none: the fallback is what the row shows, not what the user picked.
    var unchosen = new Mode { Name = "Unchosen model", ProviderType = "cloud", CloudProvider = "hyperwhisper", CloudAccuracyTier = "deepgramNova3", Language = "en" };
    await repository.UpsertAsync(unchosen);
    editor.Selected = unchosen;
    Assert(editor.TranscriptionModel.Length == 0, "this mode was seeded with a model - the echo check proves nothing");
    editor.CloudTierModel = editor.CloudTierModel;
    Assert(editor.TranscriptionModel.Length == 0, $"the display fallback was stored as '{editor.TranscriptionModel}'");
    await editor.SaveAsync();
    var unchosenSaved = (await repository.ListAsync()).Single(row => row.Id == unchosen.Id);
    Assert(unchosenSaved.CloudTranscriptionModel is null,
        $"a mode that chose no model saved '{unchosenSaved.CloudTranscriptionModel}'");

    // The same echo for a cloud mode that still holds the on-device placeholder "base".
    var placeholder = new Mode { Name = "Placeholder model", ProviderType = "cloud", CloudProvider = "hyperwhisper", CloudAccuracyTier = "deepgramNova3", CloudTranscriptionModel = "base", Language = "en" };
    await repository.UpsertAsync(placeholder);
    editor.Selected = placeholder;
    var before = editor.TranscriptionModel;
    editor.CloudTierModel = editor.CloudTierModel;
    Assert(editor.TranscriptionModel == before, $"the display fallback replaced '{before}' with '{editor.TranscriptionModel}'");

    // A stored model from the company's OTHER tier is not what runs, so the row must not
    // show it. The router runs the tier's default for it.
    var crossTier = new Mode { Name = "Cross tier", ProviderType = "cloud", CloudProvider = "hyperwhisper", CloudAccuracyTier = "geminiTranscribe", CloudTranscriptionModel = "gemini-2.5-flash-lite", Language = "en" };
    await repository.UpsertAsync(crossTier);
    editor.Selected = crossTier;
    Assert(editor.CloudTierModel == "gemini-3.5-transcribe",
        $"the row shows '{editor.CloudTierModel}' while the tier geminiTranscribe runs its default");

    // Picking that same id moves the tier with it, even though the stored id does not change,
    // and the change is announced so the credits and vocabulary rows follow.
    var tierNotified = false;
    editor.PropertyChanged += (_, e) => tierNotified |= e.PropertyName == nameof(ModesViewModel.ShowCloudModelPanel);
    editor.CloudTierModel = "gemini-2.5-flash-lite";
    Assert(editor.CloudAccuracyTier == "gemini", $"the tier stayed '{editor.CloudAccuracyTier}'");
    Assert(tierNotified, "the tier moved with no reveal notification");

    // Every company can seat a model, on every tier it owns. A group whose default
    // resolves to nothing would draw an empty Model row for that whole company.
    foreach (var tier in editor.CloudAccuracyTiers)
    {
        editor.CloudAccuracyTier = tier;
        Assert(editor.CloudVendor.Length > 0, $"tier {tier} belongs to no company");
        Assert(editor.CloudTierModels.Count > 0, $"tier {tier} draws an empty Model row");
        Assert(!string.IsNullOrEmpty(editor.CloudTierModel), $"tier {tier} shows no model");
    }
}

static async Task RunStaleMigrationLockTestsAsync(string root)
{
    // #996: EF Core 9 inserts a row into __EFMigrationsLock while MigrateAsync
    // runs and deletes it only on a clean finish. A kill in between leaves the
    // row, and every later MigrateAsync polls for it forever. The app is single
    // instance, so a row seen before this process migrates is always stale.
    var timeout = TimeSpan.FromSeconds(20);

    // A fully migrated store with a leftover row: nothing is pending, but EF 9
    // still takes the lock before it finds that out.
    var migrated = new ApplicationDb(new TestPaths(Path.Combine(root, "migrated")));
    await migrated.InitializeAsync();
    await SeedMigrationLockRowAsync(migrated);
    await FinishesWithinAsync(migrated.InitializeAsync, timeout,
        "a leftover __EFMigrationsLock row hung InitializeAsync on a fully migrated store");
    Assert(await CountMigrationLockRowsAsync(migrated) == 0,
        "a clean InitializeAsync left a row in __EFMigrationsLock");

    // The repro itself: killed during a migration, so migrations are still
    // pending AND the row is there. Skipping MigrateAsync when nothing is
    // pending could not cover this case.
    var halfMigrated = new ApplicationDb(new TestPaths(Path.Combine(root, "half-migrated")));
    await using (var context = halfMigrated.CreateContext())
        await context.Database.GetService<IMigrator>().MigrateAsync("20260823180000_AddWordTimestamps");
    await SeedMigrationLockRowAsync(halfMigrated);
    await using (var context = halfMigrated.CreateContext())
        Assert((await context.Database.GetPendingMigrationsAsync()).Any(),
            "the half-migrated store has no pending migration, so this case proves nothing");
    await FinishesWithinAsync(halfMigrated.InitializeAsync, timeout,
        "a leftover __EFMigrationsLock row hung InitializeAsync on a half-migrated store");
    await using (var context = halfMigrated.CreateContext())
        Assert(!(await context.Database.GetPendingMigrationsAsync()).Any(),
            "the half-migrated store still has pending migrations after recovery");
    Assert(await CountMigrationLockRowsAsync(halfMigrated) == 0,
        "recovery left a row in __EFMigrationsLock");
}

static async Task SeedMigrationLockRowAsync(ApplicationDb database)
{
    // The exact row EF 9's SqliteHistoryRepository.AcquireDatabaseLockAsync
    // writes. A plain INSERT, not CREATE TABLE IF NOT EXISTS: EF itself created
    // the table during the migration above, which is what a killed run leaves.
    await using var context = database.CreateContext();
    await context.Database.ExecuteSqlRawAsync(
        "INSERT INTO \"__EFMigrationsLock\" (\"Id\", \"Timestamp\") VALUES (1, '2026-09-25 00:00:00+00:00')");
    Assert(await CountMigrationLockRowsAsync(database) == 1, "the stale migration lock row was not seeded");
}

static async Task<int> CountMigrationLockRowsAsync(ApplicationDb database)
{
    await using var context = database.CreateContext();
    return await context.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS \"Value\" FROM \"__EFMigrationsLock\"").SingleAsync();
}

static async Task FinishesWithinAsync(Func<CancellationToken, Task> action, TimeSpan timeout, string message)
{
    using var cancellation = new CancellationTokenSource(timeout);
    var task = action(cancellation.Token);
    if (await Task.WhenAny(task, Task.Delay(timeout + TimeSpan.FromSeconds(5))) != task)
        throw new InvalidOperationException($"{message} (still running after {timeout.TotalSeconds:0} s)");
    try { await task; }
    catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
    {
        throw new InvalidOperationException($"{message} (cancelled after {timeout.TotalSeconds:0} s)");
    }
}

static async Task RunChirp3TierMigrationTestsAsync(string root)
{
    // The migration immediately before the one under test. Migrating to it
    // reproduces a pre-v8 database with the final schema but none of the v8 data
    // fixes — the exact state an upgrading user's file is in.
    const string PreviousMigration = "20260823180000_AddWordTimestamps";

    Directory.CreateDirectory(root);
    var database = new ApplicationDb(new TestPaths(root));

    await using (var context = database.CreateContext())
    {
        await context.Database.GetService<IMigrator>().MigrateAsync(PreviousMigration);
        var applied = await context.Database.GetAppliedMigrationsAsync();
        Assert(!applied.Contains("20260827090000_MigrateGoogleChirp3TierToGeminiTranscribe"),
            "the Chirp 3 tier migration ran before the legacy rows were written — this test proves nothing");
    }

    // Every spelling the catalog's `migrateFrom` list carries, plus a control row
    // that must NOT be touched.
    string[] legacyTiers =
    [
        "googleChirp3", "googlechirp3", "GOOGLECHIRP3",
        "googlechirp", "google-chirp", "chirp", "chirp_3", "googlespeech",
    ];
    var controlId = Guid.NewGuid();
    var byokId = Guid.NewGuid();
    var localId = Guid.NewGuid();
    var unsetId = Guid.NewGuid();
    await using (var context = database.CreateContext())
    {
        foreach (var tier in legacyTiers)
        {
            context.Modes.Add(new Mode
            {
                Name = $"legacy-{tier}",
                ProviderType = "cloud",
                CloudProvider = "hyperwhisper",
                CloudAccuracyTier = tier,
                CloudTranscriptionModel = "chirp_3",
            });
        }
        // A user who deliberately chose ElevenLabs. The UPDATE's WHERE clause has
        // to leave them alone; a missing clause would move the whole table.
        context.Modes.Add(new Mode
        {
            Id = controlId,
            Name = "control",
            ProviderType = "cloud",
            CloudProvider = "hyperwhisper",
            CloudAccuracyTier = "elevenLabsScribeV2",
            CloudTranscriptionModel = "scribe-v2",
        });
        // BYOK Grok. `CloudAccuracyTier` is only read for HyperWhisper Cloud
        // modes and is left behind verbatim when a mode is switched to BYOK, so
        // this row genuinely carries 'googleChirp3' next to Grok's empty-string
        // sentinel model id. Every row above is HW-Cloud, so without this one the
        // suite cannot see a tier-only WHERE clause stamping a Google model onto
        // a BYOK mode — the next dictation would post gemini-3.5-transcribe to
        // api.x.ai.
        context.Modes.Add(new Mode
        {
            Id = byokId,
            Name = "byok-grok",
            ProviderType = "cloud",
            CloudProvider = "grok",
            CloudAccuracyTier = "googleChirp3",
            CloudTranscriptionModel = string.Empty,
        });
        // An explicitly local mode carrying the same stale tier.
        context.Modes.Add(new Mode
        {
            Id = localId,
            Name = "local-whisper",
            ProviderType = "local",
            CloudAccuracyTier = "googleChirp3",
            CloudTranscriptionModel = string.Empty,
        });
        // The other side of the same clause: an older build wrote a genuine
        // HyperWhisper Cloud mode with ProviderType/CloudProvider still unset.
        // Requiring `= 'cloud'` / `= 'hyperwhisper'` would skip exactly these
        // users and leave them on a tier with no catalog entry.
        context.Modes.Add(new Mode
        {
            Id = unsetId,
            Name = "unset-cloud",
            ProviderType = null,
            CloudProvider = null,
            CloudAccuracyTier = "googleChirp3",
            CloudTranscriptionModel = null,
        });
        await context.SaveChangesAsync();
    }

    await database.MigrateAsync();

    await using (var verify = database.CreateContext())
    {
        foreach (var tier in legacyTiers)
        {
            var migrated = await verify.Modes.SingleAsync(mode => mode.Name == $"legacy-{tier}");
            Assert(migrated.CloudAccuracyTier != "deepgramNova3",
                $"stored tier '{tier}' was migrated to Deepgram — the documented silent failure: "
                    + "a Google user moves vendor, credits and X-STT-Provider with no error shown.");
            Assert(migrated.CloudAccuracyTier == "geminiTranscribe",
                $"stored tier '{tier}' is now '{migrated.CloudAccuracyTier}', not 'geminiTranscribe'. "
                    + "Add the spelling to the UPDATE's WHERE clause in "
                    + "20260827090000_MigrateGoogleChirp3TierToGeminiTranscribe and to the "
                    + "geminiTranscribe entry's `migrateFrom` list.");
            Assert(migrated.CloudTranscriptionModel == "gemini-3.5-transcribe",
                $"stored tier '{tier}' kept model '{migrated.CloudTranscriptionModel}'; chirp_3 is not a "
                    + "model of geminiTranscribe, so the row would route on a model the backend rejects.");
        }

        var control = await verify.Modes.SingleAsync(mode => mode.Id == controlId);
        Assert(control.CloudAccuracyTier == "elevenLabsScribeV2" && control.CloudTranscriptionModel == "scribe-v2",
            "the Chirp 3 migration rewrote a mode on a different tier — its WHERE clause is too broad");

        var byok = await verify.Modes.SingleAsync(mode => mode.Id == byokId);
        Assert(byok.CloudAccuracyTier == "googleChirp3" && byok.CloudTranscriptionModel == string.Empty,
            "the Chirp 3 migration touched a BYOK Grok mode that merely carried the stale tier: it is now "
                + $"'{byok.CloudAccuracyTier}'/'{byok.CloudTranscriptionModel}'. The WHERE clause must also "
                + "guard on CloudProvider, or the next Grok dictation posts a Google model id to xAI.");

        var local = await verify.Modes.SingleAsync(mode => mode.Id == localId);
        Assert(local.CloudAccuracyTier == "googleChirp3" && local.CloudTranscriptionModel == string.Empty,
            "the Chirp 3 migration rewrote an explicitly local mode — its WHERE clause must guard on ProviderType");

        // The widened guard, from the other side: NULL is not "not a cloud mode".
        var unset = await verify.Modes.SingleAsync(mode => mode.Id == unsetId);
        Assert(unset.CloudAccuracyTier == "geminiTranscribe" && unset.CloudTranscriptionModel == "gemini-3.5-transcribe",
            "a genuine HyperWhisper Cloud mode written by an older build (ProviderType/CloudProvider still "
                + $"NULL) was skipped: it is on '{unset.CloudAccuracyTier}'. Plain equality on those two "
                + "columns silently strands exactly those users on a tier with no catalog entry.");

        // The read path has to agree with what the migration just wrote, or a row
        // the one-shot missed (Local API write, restored backup) still breaks.
        Assert(SharedCoreBridge.CanonicalCloudSttTier("googleChirp3") == "geminiTranscribe",
            "the shared core no longer canonicalises googleChirp3 onto geminiTranscribe");
    }

    // Re-running must be a no-op, not a second rewrite: EF records the migration,
    // and the UPDATE no longer matches anything.
    await database.MigrateAsync();
    await using (var again = database.CreateContext())
    {
        // One row per legacy spelling, plus the `unset-cloud` row the widened
        // ProviderType/CloudProvider guard also owns. The BYOK, local and
        // ElevenLabs controls stay out of this count.
        Assert(await again.Modes.CountAsync(mode => mode.CloudAccuracyTier == "geminiTranscribe")
            == legacyTiers.Length + 1,
            "re-running the migration changed the migrated row count");
    }
}

static async Task RunHistoryExperienceTestsAsync(string root)
{
    var testRoot = Path.Combine(root, "history-experience");
    var paths = new TestPaths(testRoot);
    Directory.CreateDirectory(paths.RecordingsDirectory);
    var database = new ApplicationDb(paths);
    await database.MigrateAsync();
    var repository = new HistoryRepository(database, paths);
    var ownedAudio = Path.Combine(paths.RecordingsDirectory, "owned.wav");
    var externalAudio = Path.Combine(root, "history-external.wav");
    await File.WriteAllBytesAsync(ownedAudio, [1]);
    await File.WriteAllBytesAsync(externalAudio, [2]);
    var first = new Transcript
    {
        Text = "final first", TranscribedText = "raw first", PostProcessedText = "processed first",
        Status = TranscriptStatus.Failed, FailedReason = "network unavailable", RetryCount = 2,
        AudioFilePath = ownedAudio,
    };
    var second = new Transcript { Text = "second", Status = TranscriptStatus.Completed, AudioFilePath = externalAudio };
    await repository.AddAsync(first);
    await repository.AddAsync(second);

    using var playback = new FakeHistoryPlayback();
    using (var missing = new HistoryViewModel(repository, playback, retry: (_, _) => throw new FileNotFoundException()))
    {
        playback.RefuseLoad = true;
        missing.UpdateSelection([new Transcript { Status = TranscriptStatus.Failed, AudioFilePath = Path.Combine(root, "gone.wav") }]);
        await missing.RetryAsync();
        Assert(missing.ShowAudioUnavailableMessage && !missing.PlaybackLoadFailed && missing.Status.Message == "Audio file not available",
            "retry and playback disagreed about a missing file");
        missing.UpdateSelection([first]);
        Assert(missing.PlaybackLoadFailed, "an unreadable recording was reported missing");
        playback.RefuseLoad = false;
    }
    using var injection = new FakeTextInjection();
    Mode? retryMode = null;
    var modeA = new Mode { Name = "Ray mode", SortOrder = 1, IsDefault = true };
    using var viewModel = new HistoryViewModel(
        repository,
        playback,
        retryWithMode: (item, mode, _) =>
        {
            retryMode = mode;
            return Task.FromResult(PortableTranscriptionResult.Failed(
                PortableTranscriptionErrorCode.TranscriptionFailed, "expected"));
        },
        retryModes: [modeA],
        textInjection: injection);

    viewModel.UpdateSelection([first]);
    Assert(viewModel.IsPlaybackAvailable && playback.LoadedFilePath == ownedAudio
        && viewModel.SelectedStatusLabel == "Failed" && viewModel.SelectedFailureReason == "network unavailable",
        "history selection did not eagerly load playback and expose failure status");
    await viewModel.TogglePlaybackAsync();
    Assert(viewModel.IsPlaying && viewModel.PlayPauseLabel == "Pause", "history playback did not start");
    playback.ReportPosition(TimeSpan.FromSeconds(3));
    Assert(viewModel.PlaybackPositionSeconds == 3 && viewModel.FormattedPlaybackPosition == "0:03",
        "history playback position event was not reflected");
    viewModel.PlaybackPositionSeconds = 4;
    Assert(playback.LastSeek == TimeSpan.FromSeconds(4), "history seek did not reach the playback service");
    await viewModel.TogglePlaybackAsync();
    Assert(!viewModel.IsPlaying, "history playback did not pause");
    await viewModel.TogglePlaybackAsync();
    playback.EndNaturally();
    Assert(!viewModel.IsPlaying && viewModel.PlaybackPositionSeconds == 0,
        "natural playback completion did not reset the UI");

    viewModel.ShowRawTranscript = true;
    await viewModel.CopyAsync();
    Assert(injection.LastCopiedText == "raw first" && viewModel.IsCopiedRecently && viewModel.CopyLabel == "Copied!",
        "history copy did not use the displayed detail text or show feedback");
    await Task.Delay(1600);
    Assert(!viewModel.IsCopiedRecently && viewModel.CopyLabel == "Copy", "history copy feedback did not expire");

    viewModel.SelectedRetryMode = modeA;
    await viewModel.RetryAsync();
    Assert(retryMode?.Id == modeA.Id, "history explicit retry mode was not passed to the retry workflow");

    viewModel.UpdateSelection([first, second]);
    Assert(viewModel.Selected is null && !viewModel.IsPlaying, "multi-selection retained stale detail or playback state");
    viewModel.DeleteAudio = true;
    await viewModel.DeleteSelectedAsync();
    var remainingAfterBulkDelete = await repository.ListAsync();
    Assert(remainingAfterBulkDelete.Count == 0 && !File.Exists(ownedAudio) && File.Exists(externalAudio),
        $"bulk history deletion did not atomically remove rows while protecting caller-owned audio "
        + $"(rows={remainingAfterBulkDelete.Count}, owned={File.Exists(ownedAudio)}, external={File.Exists(externalAudio)})");
    Assert(viewModel.Status.ErrorCode == "history.audio_delete_failed",
        "bulk deletion did not disclose retained external audio");

    var symlinkTargetDirectory = Path.Combine(root, "history-external-directory");
    var symlinkDirectory = Path.Combine(paths.RecordingsDirectory, "linked");
    Directory.CreateDirectory(symlinkTargetDirectory);
    try
    {
        Directory.CreateSymbolicLink(symlinkDirectory, symlinkTargetDirectory);
        var symlinkTarget = Path.Combine(symlinkTargetDirectory, "target.wav");
        var throughSymlink = Path.Combine(symlinkDirectory, "target.wav");
        await File.WriteAllBytesAsync(symlinkTarget, [3]);
        var linked = new Transcript { Text = "linked", Status = TranscriptStatus.Completed, AudioFilePath = throughSymlink };
        await repository.AddAsync(linked);
        var result = await repository.DeleteManyAsync([linked.Id], true);
        Assert(result.TranscriptsDeleted == 1 && result.AudioFilesRetained == 1 && File.Exists(symlinkTarget),
            "bulk deletion followed a symbolic-link directory outside app-owned storage");
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
    {
        // The containment behavior is covered wherever the host permits symlink creation.
    }
}

static void RunCanonicalPcmWaveTests(string root)
{
    Directory.CreateDirectory(root);

    // The one builder must still emit the exact 44 bytes both call sites used to emit by hand.
    var built = new MemoryStream();
    PcmWaveHeader.Write(built, 16000, 1, 16, 6);
    Assert(built.Position == PcmWaveHeader.HeaderSize, "the builder did not leave the stream after the header");
    byte[] expected =
    [
        (byte)'R', (byte)'I', (byte)'F', (byte)'F', 0x2A, 0x00, 0x00, 0x00,   // RIFF, 36 + 6
        (byte)'W', (byte)'A', (byte)'V', (byte)'E', (byte)'f', (byte)'m', (byte)'t', (byte)' ',
        0x10, 0x00, 0x00, 0x00,                                              // fmt chunk size 16
        0x01, 0x00,                                                          // PCM
        0x01, 0x00,                                                          // 1 channel
        0x80, 0x3E, 0x00, 0x00,                                              // 16000 Hz
        0x00, 0x7D, 0x00, 0x00,                                              // 32000 bytes/second
        0x02, 0x00,                                                          // block align 2
        0x10, 0x00,                                                          // 16 bits
        (byte)'d', (byte)'a', (byte)'t', (byte)'a', 0x06, 0x00, 0x00, 0x00,
    ];
    Assert(built.ToArray().AsSpan().SequenceEqual(expected), "the canonical 44-byte header changed shape");

    // Both heads relied on a checked cast to refuse a payload the 32-bit RIFF fields cannot describe.
    var overflowed = false;
    try { PcmWaveHeader.Write(new MemoryStream(), 16000, 1, 16, uint.MaxValue - 35); }
    catch (OverflowException) { overflowed = true; }
    Assert(overflowed, "an unrepresentable data length did not overflow");

    // A recording interrupted by a crash still declares the placeholder length of zero. The read
    // path recomputes from the file and aligns down, so the trailing half-frame is dropped.
    var crashed = Path.Combine(root, "crashed.wav");
    using (var stream = File.Create(crashed))
    {
        PcmWaveHeader.Write(stream, 16000, 1, 16, 0);
        stream.Position = PcmWaveHeader.HeaderSize;
        stream.Write([1, 0, 2, 0, 3, 0, 4]);
    }
    var inspected = CanonicalPcmWave.InspectAndRepair(crashed, repair: false);
    Assert(inspected.IsFailure && inspected.Error!.Code == "audio_recovery.incomplete_header",
        "an unpatched header was not reported as incomplete without repair");
    var repaired = CanonicalPcmWave.InspectAndRepair(crashed, repair: true);
    Assert(repaired.IsSuccess && repaired.Value!.DataLength == 6,
        "the recomputed payload length was not aligned down to whole sample frames");
    Assert(new FileInfo(crashed).Length == PcmWaveHeader.HeaderSize + 6,
        "repair did not truncate the half-written sample frame");
    using (var stream = File.OpenRead(crashed))
    {
        Assert(PcmWaveHeader.TryRead(stream, out var header) == PcmWaveHeaderStatus.Valid
            && header!.DeclaredLengthsAgree && header.DataLength == 6,
            "the repaired header did not round-trip through the shared reader");
    }
    Assert(CanonicalPcmWave.InspectAndRepair(crashed, repair: false).IsSuccess,
        "repair was not idempotent");

    // A header-only file has no complete frame, whatever it declares.
    var empty = Path.Combine(root, "empty.wav");
    using (var stream = File.Create(empty)) PcmWaveHeader.Write(stream, 16000, 1, 16, 0);
    Assert(CanonicalPcmWave.InspectAndRepair(empty, repair: true).Error!.Code == "audio_recovery.empty_wave",
        "a sample-free recording was not rejected");

    // The declared length decides whenever it can, and is recomputed only when it cannot.
    // Recomputing unconditionally would read a trailing RIFF chunk as audio.
    static string WriteWave(string path, uint declaredDataLength, int trailingBytes, int payloadBytes)
    {
        using var stream = File.Create(path);
        PcmWaveHeader.Write(stream, 16000, 1, 16, declaredDataLength);
        stream.Position = PcmWaveHeader.HeaderSize;
        stream.Write(new byte[payloadBytes]);
        if (trailingBytes > 0)
        {
            stream.Write("LIST"u8);
            stream.Write(new byte[trailingBytes]);
        }
        return path;
    }

    static PcmWaveHeaderInfo ReadWave(string path)
    {
        using var stream = File.OpenRead(path);
        Assert(PcmWaveHeader.TryRead(stream, out var header) == PcmWaveHeaderStatus.Valid,
            $"{Path.GetFileName(path)} did not read as a canonical PCM WAV");
        return header!;
    }

    // Declared 0 — the crash case. Must still recompute, or every unpatched recording reports
    // an empty payload.
    Assert(ReadWave(WriteWave(Path.Combine(root, "declared-zero.wav"), 0, 0, 64)).DataLength == 64,
        "a zero declared length was not recomputed from the file");

    // Declared beyond the end of the file — a truncated download or a partial copy. Clamp to
    // what is actually there rather than reporting bytes that do not exist.
    Assert(ReadWave(WriteWave(Path.Combine(root, "declared-over.wav"), 4096, 0, 64)).DataLength == 64,
        "a declared length past the end of the file was not clamped");

    // Declared shorter than the file, with a trailing chunk. The declared length wins: those
    // bytes are another RIFF chunk, and playing or measuring them as audio is the defect.
    var trailingPath = WriteWave(Path.Combine(root, "declared-trailing.wav"), 64, 32, 64);
    var trailingSize = new FileInfo(trailingPath).Length;
    Assert(ReadWave(trailingPath).DataLength == 64, "a trailing RIFF chunk was measured as audio");
    // ...and because the declared fields are consistent, crash recovery leaves the file alone
    // instead of truncating the chunk away.
    Assert(CanonicalPcmWave.InspectAndRepair(trailingPath, repair: true) is { IsSuccess: true },
        "a file with a trailing chunk was rejected by crash recovery");
    Assert(new FileInfo(trailingPath).Length == trailingSize,
        "crash recovery truncated a trailing RIFF chunk");

    // The same file, but with the RIFF size sized to cover the trailing chunk too — which is
    // what a writer that emits a LIST chunk actually does. The header is then self-consistent
    // in every field, and recovery must leave the file BYTE-IDENTICAL: it used to read
    // `riffSize != 36 + dataLength` as a broken header and "repair" it by truncating to
    // 44 + dataLength, deleting the chunk from disk with no way back.
    var coveredPath = WriteWave(Path.Combine(root, "riff-covers-trailing.wav"), 64, 32, 64);
    var coveredBytes = File.ReadAllBytes(coveredPath);
    System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(
        coveredBytes.AsSpan(4), (uint)(coveredBytes.Length - 8));
    File.WriteAllBytes(coveredPath, coveredBytes);
    Assert(ReadWave(coveredPath) is { DataLength: 64, DeclaredLengthsAgree: true },
        "a RIFF size that legitimately covers a trailing chunk was read as a disagreement");
    Assert(CanonicalPcmWave.InspectAndRepair(coveredPath, repair: false).IsSuccess,
        "a self-consistent file with a trailing chunk was reported as an incomplete header");
    Assert(CanonicalPcmWave.InspectAndRepair(coveredPath, repair: true).IsSuccess,
        "a self-consistent file with a trailing chunk was rejected by crash recovery");
    Assert(File.ReadAllBytes(coveredPath).AsSpan().SequenceEqual(coveredBytes),
        "crash recovery rewrote a file whose header already described it");

    // A declared length too small to hold one sample frame, on a file that is entirely there —
    // a header patched with a stray value. Aligning 1 down to 0 used to report
    // `audio_recovery.empty_wave` and quarantine a 200 KB recording that the unconditional
    // recompute would have restored in full, so it falls back to the recompute instead.
    Assert(ReadWave(WriteWave(Path.Combine(root, "declared-sub-frame.wav"), 1, 0, 64)).DataLength == 64,
        "a sub-frame declared length discarded a recoverable recording");
    Assert(CanonicalPcmWave.InspectAndRepair(
        WriteWave(Path.Combine(root, "declared-sub-frame-repair.wav"), 1, 0, 64), repair: true) is
        { IsSuccess: true, Value.DataLength: 64 },
        "a sub-frame declared length was not repaired to the whole payload");
    // ...but a file that really has no complete frame is still empty, whatever it declares.
    Assert(CanonicalPcmWave.InspectAndRepair(
        WriteWave(Path.Combine(root, "declared-sub-frame-empty.wav"), 1, 0, 1), repair: true)
        .Error!.Code == "audio_recovery.empty_wave",
        "a file with no complete sample frame was not rejected");

    // No trailing chunk: the ordinary file, where declared and recomputed are the same answer.
    Assert(ReadWave(WriteWave(Path.Combine(root, "declared-exact.wav"), 64, 0, 64)) is
        { DataLength: 64, DeclaredLengthsAgree: true },
        "a well-formed file did not read back its own declared length");

    // A declared length that is not a whole number of frames is aligned down like any other.
    Assert(ReadWave(WriteWave(Path.Combine(root, "declared-odd.wav"), 63, 0, 64)).DataLength == 62,
        "an odd declared length was not aligned down to a whole sample frame");

    // Fields that cannot narrow are a typed rejection, not an OverflowException from a checked cast.
    var hostile = File.ReadAllBytes(empty);
    System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(hostile.AsSpan(22), 40000);
    var hostilePath = Path.Combine(root, "hostile-channels.wav");
    File.WriteAllBytes(hostilePath, [.. hostile, .. new byte[8]]);
    Assert(CanonicalPcmWave.InspectAndRepair(hostilePath, repair: false).Error!.Code == "audio_recovery.unsupported_wave",
        "an out-of-range channel count was not reported as an unsupported format");
}

static async Task RunCrashAudioRecoveryTestsAsync(string root)
{
    var paths = new TestPaths(root);
    Directory.CreateDirectory(root);
    var database = new ApplicationDb(paths);
    await database.MigrateAsync();
    var history = new HistoryRepository(database, paths);
    var valid = WriteWave(Path.Combine(root, "recording-valid.wav"), 16000);
    var incomplete = WriteWave(Path.Combine(root, "recording-incomplete.wav"), 8000, incompleteHeader: true);
    await File.WriteAllBytesAsync(Path.Combine(root, "recording-empty.wav"), new byte[44]);
    await File.WriteAllBytesAsync(Path.Combine(root, "recording-truncated.wav"), [1, 2, 3]);
    var active = WriteWave(Path.Combine(root, "recording-active.wav"), 4000);
    var outside = Path.Combine(Path.GetDirectoryName(root)!, $"outside-{Guid.NewGuid():N}.wav");
    WriteWave(outside, 4000);
    try { File.CreateSymbolicLink(Path.Combine(root, "recording-linked.wav"), outside); } catch { }

    var service = new CrashAudioRecoveryService(paths, history, () => active);
    var first = await service.RecoverAsync();
    Assert(first.Recovered == 2 && first.Quarantined == 2,
        $"unexpected recovery summary {first}");
    Assert(CanonicalPcmWave.InspectAndRepair(incomplete, false).IsSuccess,
        "incomplete WAV header was not repaired");
    var rows = await history.ListAsync();
    Assert(rows.Count == 2 && rows.All(row => row.Status == TranscriptStatus.Failed
        && row.AudioFilePath is not null && File.Exists(row.AudioFilePath)),
        "valid recovered audio was not imported as retryable failed history");
    var second = await service.RecoverAsync();
    Assert(second.Recovered == 0 && (await history.ListAsync()).Count == 2,
        "recovery was not idempotent");
    Assert(File.Exists(active) && File.Exists(outside), "recovery touched active or symlink-target audio");
    try { File.Delete(outside); } catch { }
}

static async Task RunVoiceActivityTrimTestsAsync(string root)
{
    Directory.CreateDirectory(root);
    var path = WriteWave(Path.Combine(root, "recording-long.wav"), 16000 * 31,
        sample: index => index is > 16000 and < 32000 ? (short)8000 : (short)0);
    var trimmer = new PortableWaveVoiceActivityTrimmer(new PcmEnergyVoiceActivityDetector(), minimumDurationSeconds: 30);
    var trimmed = await trimmer.TrimAsync(path, root);
    Assert(trimmed.WasTrimmed && trimmed.TrimmedAudioPath is not null && File.Exists(trimmed.TrimmedAudioPath)
        && File.Exists(path), "VAD did not retain original while producing trimmed audio");
    Assert(CanonicalPcmWave.InspectAndRepair(trimmed.TrimmedAudioPath!, false).Value!.DurationSeconds < 2,
        "VAD output did not remove bounded silence");

    var silent = WriteWave(Path.Combine(root, "recording-silent.wav"), 16000 * 31);
    var noSpeech = await trimmer.TrimAsync(silent, root);
    Assert(!noSpeech.WasTrimmed && noSpeech.TranscriptionPath == silent && File.Exists(silent),
        "no-speech fallback did not preserve original audio");
    using var cancelled = new CancellationTokenSource();
    cancelled.Cancel();
    var cancellation = await trimmer.TrimAsync(path, root, cancelled.Token);
    Assert(!cancellation.WasTrimmed && cancellation.TranscriptionPath == path && File.Exists(path),
        "cancelled VAD did not preserve original audio");
}

// Windows "Remove silence before transcription" (macOS VADProcessingService): the decision of
// whether a batch transcription runs on the original file or on a trimmed scratch copy. The app
// runs it with Silero (HyperWhisper.SileroVad.Tests covers that detector on real speech); the
// energy detector here keeps these synthetic fixtures deterministic.
static async Task RunSilenceTrimBeforeTranscriptionTestsAsync(string root)
{
    Directory.CreateDirectory(root);
    var service = SilenceTrimBeforeTranscription.Create(new PcmEnergyVoiceActivityDetector());
    // The app-owned scratch folder; never the original's folder.
    var scratch = Path.Combine(root, "scratch");
    string[] VadFiles(string directory) => Directory.Exists(directory) ? Directory.GetFiles(directory, "vad-*.wav") : [];
    bool NoCopies() => VadFiles(root).Length == 0 && VadFiles(scratch).Length == 0;
    short Loud(int index) => (short)(index % 2 == 0 ? 8000 : -8000);

    // 31 s: one second of speech at 1-2 s, silence around it.
    var speechInSilence = WriteWave(Path.Combine(root, "speech-in-silence.wav"), 16000 * 31,
        sample: index => index is >= 16000 and < 32000 ? Loud(index) : (short)0);
    var originalBytes = File.ReadAllBytes(speechInSilence);

    var disabled = await service.RunAsync(speechInSilence, 31, enabled: false, scratch);
    Assert(disabled is { WasTrimmed: false, Reason: "vad.disabled" } && disabled.TranscriptionPath == speechInSilence
        && NoCopies(), $"a disabled setting still trimmed ({disabled.Reason})");

    var shortAudio = await service.RunAsync(speechInSilence, 29.9, enabled: true, scratch);
    Assert(shortAudio is { WasTrimmed: false, Reason: "vad.short_audio" } && shortAudio.TranscriptionPath == speechInSilence
        && NoCopies(), $"audio under 30 s was trimmed ({shortAudio.Reason})");
    var reallyShort = WriteWave(Path.Combine(root, "short.wav"), 16000 * 5, sample: Loud);
    var shortFile = await service.RunAsync(reallyShort, 31, enabled: true, scratch);
    Assert(!shortFile.WasTrimmed && shortFile.TranscriptionPath == reallyShort && NoCopies(),
        "a 5 s file was trimmed because the caller's duration was wrong");

    var trimmed = await service.RunAsync(speechInSilence, 31, enabled: true, scratch);
    Assert(trimmed is { WasTrimmed: true, Reason: "vad.trimmed" } && trimmed.TrimmedAudioPath == trimmed.TranscriptionPath
        && File.Exists(trimmed.TrimmedAudioPath!) && Path.GetDirectoryName(trimmed.TrimmedAudioPath) == scratch
        && VadFiles(root).Length == 0,
        $"speech in silence was not trimmed into the scratch folder ({trimmed.Reason})");
    Assert(File.ReadAllBytes(speechInSilence).AsSpan().SequenceEqual(originalBytes), "trimming changed the original recording");
    // 1 s of speech plus 80 ms padding (rounded up to three 32 ms windows) each side.
    Assert(trimmed.TranscriptionDurationSeconds is > 1.0 and < 1.3 && Math.Abs(trimmed.OriginalDurationSeconds - 31) < 0.01
        && trimmed.SilenceRemovedSeconds > 29.5, $"unexpected trimmed duration {trimmed.TranscriptionDurationSeconds:F3}s");
    // The caller's finally: the scratch copy goes, the original stays.
    Assert(SilenceTrimBeforeTranscription.DeleteTrimmedCopy(trimmed) && !File.Exists(trimmed.TrimmedAudioPath!)
        && File.ReadAllBytes(speechInSilence).AsSpan().SequenceEqual(originalBytes),
        "deleting the trimmed copy did not remove it, or touched the original");
    Assert(SilenceTrimBeforeTranscription.DeleteTrimmedCopy(disabled) && SilenceTrimBeforeTranscription.DeleteTrimmedCopy(null)
        && File.Exists(speechInSilence), "deleting an untrimmed outcome touched the original");

    var silent = WriteWave(Path.Combine(root, "silent.wav"), 16000 * 31);
    var noSpeech = await service.RunAsync(silent, 31, enabled: true, scratch);
    Assert(noSpeech is { WasTrimmed: false, Reason: "vad.no_speech" } && noSpeech.TranscriptionPath == silent
        && NoCopies(), $"no speech did not fall back to the original ({noSpeech.Reason})");

    // Speech throughout but for 0.3 s: not worth a second file (macOS minimumSilenceRemoved), and
    // the rejected trim is deleted.
    var almostAllSpeech = WriteWave(Path.Combine(root, "almost-all-speech.wav"), 16000 * 31,
        sample: index => index < 16000 * 31 - 4800 ? Loud(index) : (short)0);
    var notWorthIt = await service.RunAsync(almostAllSpeech, 31, enabled: true, scratch);
    Assert(notWorthIt is { WasTrimmed: false, Reason: "vad.no_significant_silence" } && notWorthIt.TranscriptionPath == almostAllSpeech
        && NoCopies(), $"a trim that removed under 0.5 s was kept ({notWorthIt.Reason})");

    // Three 0.5 s words: a 100 ms pause between the first two stays in (macOS mergeGapMs = 200),
    // the 2 s pause before the third goes. Kept: 1.1 s + 0.5 s of audio, plus 96 ms padding each
    // side of the two segments (and window rounding); keeping the long pause would add 2 s.
    var twoWords = WriteWave(Path.Combine(root, "two-words.wav"), 16000 * 31,
        sample: index => index is >= 16000 and < 24000 or >= 25600 and < 33600 or >= 65600 and < 73600 ? Loud(index) : (short)0);
    var merged = await service.RunAsync(twoWords, 31, enabled: true, scratch);
    Assert(merged.WasTrimmed && merged.TranscriptionDurationSeconds is > 1.9 and < 2.1,
        $"the short pause was not kept or the long one was not removed ({merged.TranscriptionDurationSeconds:F3}s)");
    SilenceTrimBeforeTranscription.DeleteTrimmedCopy(merged);

    // NAudio's WaveFileWriter (every Windows recording) writes an 18-byte fmt chunk, so its audio
    // starts at byte 46, not 44.
    var naudio = WriteNAudioStyleWave(Path.Combine(root, "naudio.wav"), 16000 * 31,
        index => index is >= 16000 and < 32000 ? Loud(index) : (short)0);
    var naudioTrim = await service.RunAsync(naudio, 31, enabled: true, scratch);
    Assert(naudioTrim.WasTrimmed && naudioTrim.TranscriptionDurationSeconds is > 1.0 and < 1.3
        && Math.Abs(naudioTrim.OriginalDurationSeconds - 31) < 0.01,
        $"a 46-byte-header WAV was not trimmed ({naudioTrim.Reason})");
    Assert(CanonicalPcmWave.InspectAndRepair(naudioTrim.TrimmedAudioPath!, false).IsSuccess,
        "the trimmed WAV is not a canonical PCM WAV");
    SilenceTrimBeforeTranscription.DeleteTrimmedCopy(naudioTrim);

    // Not 16 kHz mono 16-bit, or not a WAV at all: transcribe the original.
    var notWave = Path.Combine(root, "import.mp3");
    File.WriteAllBytes(notWave, new byte[200_000]);
    var unsupported = await service.RunAsync(notWave, 31, enabled: true, scratch);
    Assert(!unsupported.WasTrimmed && unsupported.TranscriptionPath == notWave && NoCopies(),
        $"a non-WAV import did not fall back to the original ({unsupported.Reason})");

    using (var cancelled = new CancellationTokenSource())
    {
        cancelled.Cancel();
        var cancellation = await service.RunAsync(speechInSilence, 31, enabled: true, scratch, cancelled.Token);
        Assert(!cancellation.WasTrimmed && cancellation.TranscriptionPath == speechInSilence && NoCopies(),
            $"a cancelled trim left a file or moved the transcription path ({cancellation.Reason})");
    }

    // A detector that fails (Silero's inference failing mid-file) transcribes the original and
    // leaves nothing behind; there is no fallback detector.
    var failing = SilenceTrimBeforeTranscription.Create(new FailingVoiceActivityDetector(failAfter: 100));
    var failed = await failing.RunAsync(speechInSilence, 31, enabled: true, scratch);
    Assert(failed is { WasTrimmed: false, Reason: "vad.test_failure" } && failed.TranscriptionPath == speechInSilence && NoCopies(),
        $"a failing detector did not fall back to the original ({failed.Reason})");

    // The macOS validateTrimResult checks, in order.
    Assert(SilenceTrimBeforeTranscription.Validate(31, 30.6, true, 1_000_000) == "vad.no_significant_silence", "0.4 s removed was kept");
    Assert(SilenceTrimBeforeTranscription.Validate(31, 0.2, true, 1_000_000) == "vad.trimmed_too_short", "0.2 s of audio was kept");
    Assert(SilenceTrimBeforeTranscription.Validate(31, 10, false, 1_000_000) == "vad.trimmed_file_invalid", "a missing file was kept");
    Assert(SilenceTrimBeforeTranscription.Validate(31, 10, true, 5_000) == "vad.trimmed_file_invalid", "a 5,000-byte file was kept");
    Assert(SilenceTrimBeforeTranscription.Validate(31, 10, true, 5_001) is null, "a valid trim was rejected");

    // Segment shape: merge gaps of at most 2 windows, then pad 1 window each side.
    static bool[] W(string pattern) => pattern.Select(c => c == '1').ToArray();
    static string S(bool[] windows) => new(windows.Select(b => b ? '1' : '0').ToArray());
    Assert(S(PortableWaveVoiceActivityTrimmer.KeptWindows(W("0100100000001"), 0, 0)) == "0100100000001", "zero padding/merge changed the mask");
    Assert(S(PortableWaveVoiceActivityTrimmer.KeptWindows(W("0100100000001"), 0, 2)) == "0111100000001", "a 2-window gap was not merged");
    Assert(S(PortableWaveVoiceActivityTrimmer.KeptWindows(W("0100100000001"), 1, 2)) == "1111110000011", "padding was not applied");

    await RunLinuxDefaultTrimUnchangedTestsAsync(Path.Combine(root, "linux-default"));
}

// Linux runs PortableWaveVoiceActivityTrimmer with its defaults (no padding, no merge, no RIFF
// chunk walk). Windows' options must not change what Linux produces: the output must equal the
// trimmer as it was before Windows used it (read 1024-byte windows from byte 44 to the end of the
// file, keep each window the detector calls speech), a WAV the canonical 44-byte read rejects
// must still be rejected, and a trailing chunk after the audio is still read as before.
static async Task RunLinuxDefaultTrimUnchangedTestsAsync(string root)
{
    Directory.CreateDirectory(root);
    var linux = new PortableWaveVoiceActivityTrimmer(new PcmEnergyVoiceActivityDetector(), minimumDurationSeconds: 30);
    short Loud(int index) => (short)(index % 2 == 0 ? 8000 : -8000);

    async Task<byte[]> LegacyPayload(string path)
    {
        var detector = new PcmEnergyVoiceActivityDetector();
        using var input = File.OpenRead(path);
        input.Position = CanonicalPcmWave.HeaderSize;
        var bytes = new byte[1024];
        var samples = new float[512];
        using var kept = new MemoryStream();
        while (input.Position < input.Length)
        {
            var count = await input.ReadAsync(bytes);
            if (count <= 0) break;
            count -= count % 2;
            for (var index = 0; index < count / 2; index++)
                samples[index] = System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(index * 2, 2)) / 32768f;
            var speech = await detector.ContainsSpeechAsync(samples.AsMemory(0, count / 2));
            if (speech.Value == true) kept.Write(bytes, 0, count);
        }
        return kept.ToArray();
    }

    async Task AssertUnchanged(string path, string label)
    {
        var result = await linux.TrimAsync(path, root);
        Assert(result.WasTrimmed, $"{label}: the Linux default no longer trims it ({result.Reason})");
        var output = File.ReadAllBytes(result.TrimmedAudioPath!);
        var expected = await LegacyPayload(path);
        Assert(output.AsSpan(CanonicalPcmWave.HeaderSize).SequenceEqual(expected),
            $"{label}: the Linux default trim changed ({output.Length - CanonicalPcmWave.HeaderSize} bytes, expected {expected.Length})");
        File.Delete(result.TrimmedAudioPath!);
    }

    // Speech, short pauses (which Windows' merge would keep) and an odd-length window at the end.
    await AssertUnchanged(WriteWave(Path.Combine(root, "words.wav"), 16000 * 31 + 300,
        sample: index => index is >= 16000 and < 24000 or >= 25600 and < 33600 or >= 65600 and < 73600 ? Loud(index) : (short)0),
        "canonical WAV");

    // A canonical header followed by the audio and then a LIST chunk (CanonicalPcmWave accepts a
    // trailing chunk). Linux read those bytes as audio before; it still does.
    var trailing = WriteWave(Path.Combine(root, "trailing-list.wav"), 16000 * 31,
        sample: index => index is >= 16000 and < 32000 ? Loud(index) : (short)0);
    using (var stream = new FileStream(trailing, FileMode.Append))
    {
        var list = new byte[8 + 2048];
        "LIST"u8.CopyTo(list);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(list.AsSpan(4), 2048);
        for (var index = 8; index < list.Length; index++) list[index] = (byte)(index % 2 == 0 ? 0x40 : 0x1F);
        stream.Write(list);
    }
    Assert(CanonicalPcmWave.InspectAndRepair(trailing, false).IsSuccess, "the trailing-chunk fixture is not accepted as canonical");
    await AssertUnchanged(trailing, "canonical WAV with a trailing LIST chunk");

    // NAudio's 46-byte header: Linux rejected it before and still does (only Windows walks chunks).
    var naudio = WriteNAudioStyleWave(Path.Combine(root, "naudio.wav"), 16000 * 31,
        index => index is >= 16000 and < 32000 ? Loud(index) : (short)0);
    var rejected = await linux.TrimAsync(naudio, root);
    Assert(rejected is { WasTrimmed: false, Reason: "audio_recovery.invalid_wave" } && rejected.TranscriptionPath == naudio,
        $"the Linux default trimmed a non-canonical WAV ({rejected.Reason})");
    Assert(Directory.GetFiles(root, "vad-*.wav").Length == 0, "the Linux default left a trimmed file behind");
}

static string WriteNAudioStyleWave(string path, int samples, Func<int, short> sample)
{
    using var stream = File.Create(path);
    using var writer = new BinaryWriter(stream);
    var dataLength = samples * 2;
    writer.Write("RIFF"u8.ToArray());
    writer.Write(38 + dataLength);
    writer.Write("WAVEfmt "u8.ToArray());
    writer.Write(18);
    writer.Write((short)1);
    writer.Write((short)1);
    writer.Write(16000);
    writer.Write(32000);
    writer.Write((short)2);
    writer.Write((short)16);
    writer.Write((short)0);
    writer.Write("data"u8.ToArray());
    writer.Write(dataLength);
    for (var index = 0; index < samples; index++) writer.Write(sample(index));
    return path;
}

static string WriteWave(string path, int samples, bool incompleteHeader = false, Func<int, short>? sample = null)
{
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    using var stream = File.Create(path);
    var info = new WavePcmInfo(16000, 1, 16, samples * 2L);
    CanonicalPcmWave.WriteHeader(stream, info, incompleteHeader ? 0 : samples * 2L);
    stream.Position = CanonicalPcmWave.HeaderSize;
    Span<byte> bytes = stackalloc byte[2];
    for (var index = 0; index < samples; index++)
    {
        System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(bytes, sample?.Invoke(index) ?? 0);
        stream.Write(bytes);
    }
    return path;
}

// #997: a History load used to rebuild every day group once per added row, so n rows cost
// O(n²). These pin exactly one rebuild per load, the same groups and order as before, a save
// reload, and the failure paths.
static async Task RunHistoryBulkLoadTestsAsync(string root)
{
    var paths = new TestPaths(Path.Combine(root, "history-bulk-load"));
    var database = new ApplicationDb(paths);
    await database.MigrateAsync();
    var repository = new HistoryRepository(database, paths);

    // A mixed dataset: today, yesterday, rows either side of a local midnight, and older days in
    // two months, added out of order so the repository's sort is what orders them. One local clock
    // reading seeds the rows and pins the view model's Today, so a run just after local midnight
    // (where now - 5 min is Yesterday) or one that crosses it expects what the view model shows (#1354).
    var localNow = DateTime.Now;
    var today = localNow.Date;
    var now = localNow.ToUniversalTime();
    var localMidnight = today.AddDays(-3);
    var dates = new List<DateTime>
    {
        localMidnight.AddMinutes(-1).ToUniversalTime(), localMidnight.AddMinutes(1).ToUniversalTime(),
        now.AddMinutes(-5), now.AddDays(-1), now.AddDays(-40), now.AddDays(-75),
    };
    for (var index = 0; index < 240; index++) dates.Add(now.AddHours(-7 * index - 0.5));
    var term = "needle";
    for (var index = 0; index < dates.Count; index++)
        await repository.AddAsync(new Transcript
        {
            Text = index % 3 == 0 ? $"row {index} {term}" : $"row {index}",
            Status = TranscriptStatus.Completed,
            Date = DateTime.SpecifyKind(dates[(index * 7) % dates.Count], DateTimeKind.Utc),
        });

    using var viewModel = new HistoryViewModel(repository) { LocalNow = () => localNow };
    var before = viewModel.GroupRebuildCount;
    await viewModel.RefreshAsync();
    var expected = await repository.ListAsync();
    Assert(viewModel.Items.Count == dates.Count, $"history load showed {viewModel.Items.Count} of {dates.Count} rows");
    // Exactly one: the clear and the adds share one suspended region. The per-row version was
    // dates.Count + 1, and a clear outside the region made it 2.
    var rebuilds = viewModel.GroupRebuildCount - before;
    Assert(rebuilds == 1, $"a {dates.Count}-row history load rebuilt the day groups {rebuilds} times, not once");
    AssertHistoryGroups(viewModel, expected, today, "history load");
    var headers = viewModel.GroupedItems.OfType<HistoryDateGroup>().ToList();
    Assert(headers.Count > 20 && Equals(headers[0], ExpectedHistoryGroup(expected[0].Date.ToLocalTime().Date, today))
        && headers.Any(header => header.LocalizationKey == "history.section.yesterday"),
        $"the history dataset spans {headers.Count} days, too few for the grouping check to prove anything");
    Assert(viewModel.Selected?.Id == expected[0].Id && viewModel.SelectedItems.Count == 1,
        "history load did not select the newest transcript");
    Assert(viewModel.Status.Message == $"{dates.Count} transcripts", $"history load status was '{viewModel.Status.Message}'");

    // A second load over a full list is still one rebuild (the clear is inside the region too).
    before = viewModel.GroupRebuildCount;
    await viewModel.RefreshAsync();
    rebuilds = viewModel.GroupRebuildCount - before;
    Assert(rebuilds == 1, $"a reload of a full history list rebuilt the day groups {rebuilds} times, not once");
    AssertHistoryGroups(viewModel, expected, today, "history reload");

    viewModel.SearchText = term;
    before = viewModel.GroupRebuildCount;
    await viewModel.SearchAsync();
    var matches = await repository.SearchAsync(term, null, null);
    rebuilds = viewModel.GroupRebuildCount - before;
    Assert(matches.Count > 10 && rebuilds == 1,
        $"a {matches.Count}-row history search rebuilt the day groups {rebuilds} times, not once");
    AssertHistoryGroups(viewModel, matches, today, "history search");
    Assert(viewModel.Selected?.Id == matches[0].Id, "history search did not select the newest match");

    // An explicit refresh after a save drops the filter and shows the new row on top,
    // under its own day's header, with one rebuild.
    var saved = new Transcript { Text = "just saved", Status = TranscriptStatus.Completed, Date = now.AddSeconds(1) };
    await repository.AddAsync(saved);
    before = viewModel.GroupRebuildCount;
    await viewModel.RefreshAsync();
    expected = await repository.ListAsync();
    Assert(viewModel.GroupRebuildCount - before == 1, $"a save rebuilt the day groups {viewModel.GroupRebuildCount - before} times");
    AssertHistoryGroups(viewModel, expected, today, "save");
    Assert(viewModel.Items[0].Id == saved.Id
        && Equals(viewModel.GroupedItems[0], ExpectedHistoryGroup(saved.Date.ToLocalTime().Date, today))
        && viewModel.GroupedItems[1] is Transcript { Id: var firstId } && firstId == saved.Id,
        "a save did not show the new row first, under its day's header");
    Assert(viewModel.Selected?.Id == saved.Id && !viewModel.IsFilteredEmpty && !viewModel.Status.HasError,
        "a save did not reload the way RefreshAsync does");

    // A row changed in place (a retry, the Local API) shows its new state after the next save reload.
    var processing = new Transcript { Text = "in progress", Status = TranscriptStatus.Processing, Date = now.AddSeconds(4) };
    await repository.AddAsync(processing);
    await viewModel.RefreshAsync();
    processing.Status = TranscriptStatus.Completed;
    processing.Text = "finished";
    await repository.UpdateAsync(processing);
    await viewModel.RefreshAsync();
    Assert(viewModel.Items[0].Id == processing.Id && viewModel.Items[0].Status == TranscriptStatus.Completed
        && viewModel.Items[0].Text == "finished", "a reload kept a changed row's stale state");

    // A failed load (here a cancelled query) empties the list, as the old clear-first load did, and
    // leaves no stale day group behind.
    using (var cancelled = new CancellationTokenSource())
    {
        cancelled.Cancel();
        await viewModel.RefreshAsync(cancelled.Token);
        Assert(viewModel.Items.Count == 0 && viewModel.GroupedItems.Count == 0 && viewModel.Status.HasError,
            $"a failed history load left {viewModel.Items.Count} rows and {viewModel.GroupedItems.Count} grouped entries");
        await viewModel.RefreshAsync();
        viewModel.SearchText = term;
        await viewModel.SearchAsync(cancelled.Token);
        Assert(viewModel.Items.Count == 0 && viewModel.GroupedItems.Count == 0 && viewModel.Status.HasError,
            $"a failed history search left {viewModel.Items.Count} rows and {viewModel.GroupedItems.Count} grouped entries");
        viewModel.SearchText = string.Empty;
    }

    // A result that throws part-way: the suspension ends in a finally, so the groups match what
    // was added, and a later single edit rebuilds again.
    await viewModel.RefreshAsync();
    expected = await repository.ListAsync();
    try
    {
        viewModel.ReplaceItems(ThrowAfter(expected, 3));
        Assert(false, "the throwing history result did not throw");
    }
    catch (InvalidOperationException exception) when (exception.Message == "history result failed") { }
    AssertHistoryGroups(viewModel, expected.Take(3).ToList(), today, "history result that threw");
    viewModel.Items.Add(expected[3]);
    AssertHistoryGroups(viewModel, expected.Take(4).ToList(), today, "history edit after a result that threw");
    await viewModel.RefreshAsync();

    // A single edit still rebuilds: deleting a row takes it and an emptied day header away.
    var lonely = new Transcript { Text = "lonely day", Status = TranscriptStatus.Completed, Date = now.AddDays(-400) };
    await repository.AddAsync(lonely);
    await viewModel.RefreshAsync();
    viewModel.UpdateSelection([viewModel.Items.Single(item => item.Id == lonely.Id)]);
    await viewModel.DeleteSelectedAsync();
    AssertHistoryGroups(viewModel, await repository.ListAsync(), today, "history delete");

    // A bulk delete removes the whole selection with one rebuild, not one per row (#1353), and
    // leaves the groups the remaining rows make: here every other row, across many days.
    await viewModel.RefreshAsync();
    var everyOther = viewModel.Items.Where((_, index) => index % 2 == 1).ToList();
    viewModel.UpdateSelection(everyOther);
    before = viewModel.GroupRebuildCount;
    var lowestCount = int.MaxValue;
    var itemChanges = 0;
    System.Collections.Specialized.NotifyCollectionChangedEventHandler watch = (_, _) =>
    { itemChanges++; lowestCount = Math.Min(lowestCount, viewModel.Items.Count); };
    viewModel.Items.CollectionChanged += watch;
    await viewModel.DeleteSelectedAsync();
    viewModel.Items.CollectionChanged -= watch;
    rebuilds = viewModel.GroupRebuildCount - before;
    // Only the deleted rows leave Items: the list never empties on the way (its visibility binds
    // to the count), and the change count is the deleted rows, not a clear and a re-add of the rest.
    Assert(lowestCount == viewModel.Items.Count && itemChanges == everyOther.Count,
        $"a partial bulk delete dipped Items to {lowestCount} rows with {itemChanges} changes for {everyOther.Count} deleted");
    Assert(rebuilds == 1, $"a {everyOther.Count}-row bulk delete rebuilt the day groups {rebuilds} times, not once");
    expected = await repository.ListAsync();
    Assert(expected.Count > 100 && expected.All(row => everyOther.All(gone => gone.Id != row.Id)),
        "the bulk delete did not delete the selected rows");
    AssertHistoryGroups(viewModel, expected, today, "history bulk delete");
    Assert(viewModel.SelectedItems.Count == 0 && !viewModel.Status.HasError,
        $"a bulk delete left {viewModel.SelectedItems.Count} selected, status '{viewModel.Status.Message}'");

    // Deleting all rows of a 10,000-row History rebuilds the groups once and leaves nothing behind.
    await using (var context = database.CreateContext())
    {
        context.Transcripts.AddRange(Enumerable.Range(0, 10_000 - expected.Count).Select(index => new Transcript
        {
            Text = $"bulk {index}",
            Status = TranscriptStatus.Completed,
            Date = DateTime.SpecifyKind(now.AddMinutes(-37 * index - 3), DateTimeKind.Utc),
        }));
        await context.SaveChangesAsync();
    }
    await viewModel.RefreshAsync();
    Assert(viewModel.Items.Count == 10_000, $"the large history showed {viewModel.Items.Count} of 10000 rows");
    viewModel.UpdateSelection(viewModel.Items.ToList());
    before = viewModel.GroupRebuildCount;
    await viewModel.DeleteSelectedAsync();
    rebuilds = viewModel.GroupRebuildCount - before;
    Assert(rebuilds == 1, $"deleting all 10000 rows rebuilt the day groups {rebuilds} times, not once");
    Assert(viewModel.Items.Count == 0 && viewModel.GroupedItems.Count == 0 && viewModel.IsEmpty
        && await repository.CountAsync() == 0,
        $"deleting all rows left {viewModel.Items.Count} rows, {viewModel.GroupedItems.Count} grouped entries");
}

static async Task RunHistorySaveGroupingTestsAsync(string root)
{
    var paths = new TestPaths(Path.Combine(root, "history-save-grouping"));
    var database = new ApplicationDb(paths);
    await database.MigrateAsync();
    var repository = new HistoryRepository(database, paths);
    var midnight = new DateTime(2026, 2, 12, 0, 0, 0, DateTimeKind.Local);
    var now = midnight.AddMinutes(-2);
    using var history = new HistoryViewModel(repository) { LocalNow = () => now };
    foreach (var date in new[] { midnight.AddMinutes(1), now.AddDays(-1), now.AddDays(-7) })
        await repository.AddAsync(new Transcript { Date = date.ToUniversalTime(), Status = TranscriptStatus.Completed });
    await history.RefreshAsync();

    async Task SaveAsync(string scenario)
    {
        var saved = new Transcript { Date = now.ToUniversalTime(), Status = TranscriptStatus.Completed };
        await repository.AddAsync(saved);
        var before = history.GroupRebuildCount;
        await history.ApplySavedAsync(saved.Id, CancellationToken.None);
        AssertHistoryGroups(history, await repository.ListAsync(), now.Date, scenario);
        Assert(history.Selected == history.Items[0], $"{scenario}: lost the newest selection");
        Assert(history.GroupRebuildCount == before, $"{scenario}: rebuilt all day groups");
    }

    await SaveAsync("new day behind a future row");
    now = midnight.AddMinutes(-1);
    await SaveAsync("existing day behind a future row");
    now = midnight.AddMinutes(2);
    await SaveAsync("first save after midnight");
}

// The Linux History template is rebuilt on every visit, and its period combo re-selects "All"
// while it is built. That re-ran a full-table query on the UI thread per click even when nothing
// had changed (#2099). Each HistoryRepository call opens one context, so the database's context
// count is the repository's query count. Revisit mirrors OnHistoryPeriodChanged.
static async Task RunHistoryRevisitTestsAsync(string root)
{
    var paths = new TestPaths(Path.Combine(root, "history-revisit"));
    var queries = 0;
    Action? duringNextQuery = null;
    var database = new ApplicationDb(() =>
    {
        Interlocked.Increment(ref queries);
        Interlocked.Exchange(ref duringNextQuery, null)?.Invoke();
        return new HyperWhisper.Data.HyperWhisperDbContext(paths);
    });
    await database.MigrateAsync();
    // Another writer on the same file, the way the workflow, the Local API and recovery each
    // build their own repository.
    var writer = new HistoryRepository(new ApplicationDb(paths), paths);
    var now = DateTime.UtcNow;
    for (var index = 0; index < 5; index++)
        await writer.AddAsync(new Transcript
        {
            Text = $"row {index}",
            Status = TranscriptStatus.Completed,
            // Two rows today, the rest days back, so "Today" returns a different set.
            Date = index < 2 ? now.AddSeconds(-index) : now.AddDays(-index - 2),
        });

    using var viewModel = new HistoryViewModel(new HistoryRepository(database, paths));
    async Task<int> Revisit(DateTimeOffset? start)
    {
        var before = queries;
        if (viewModel.SelectPeriod(start)) await viewModel.SearchAsync();
        return queries - before;
    }
    var today = new DateTimeOffset(DateTimeOffset.Now.Date);

    // Startup loads History once (ApplicationShellViewModel.InitializeAsync).
    await viewModel.RefreshAsync();
    Assert(viewModel.Items.Count == 5, $"the startup load showed {viewModel.Items.Count} of 5 rows");

    // Home -> History -> Home -> History: each visit selects "All" with nothing changed.
    viewModel.UpdateSelection([viewModel.Items[3]]);
    viewModel.Status.Failure("history.copy_unavailable", "an unrelated failure left on the status line");
    var newest = viewModel.Items[0];
    var searched = await Revisit(null) + await Revisit(null);
    Assert(searched == 0, $"two unchanged History revisits ran {searched} queries, not 0");
    Assert(viewModel.Items.Count == 5 && viewModel.Selected?.Id == newest.Id && viewModel.SelectedItems.Count == 1
        && !viewModel.Status.HasError && viewModel.Status.Message == "5 matching transcripts"
        && viewModel.StartDate is null && viewModel.EndDate is null && !viewModel.IsFilteredEmpty,
        $"a skipped revisit did not leave the screen a search would: selected {viewModel.Selected?.Text}, '{viewModel.Status.Message}'");

    // A real pick still queries once, and so does going back to "All" from it.
    searched = await Revisit(today);
    Assert(searched == 1 && viewModel.Items.Count == 2, $"choosing Today ran {searched} queries and showed {viewModel.Items.Count} rows");
    searched = await Revisit(null);
    Assert(searched == 1 && viewModel.Items.Count == 5, $"going back to All from Today ran {searched} queries and showed {viewModel.Items.Count} rows");
    Assert(await Revisit(null) == 0, "a revisit after All was searched queried again");

    // Search text is part of what the rows were loaded for.
    viewModel.SearchText = "row 1";
    Assert(await Revisit(null) == 1 && viewModel.Items.Count == 1, "a revisit with new search text did not search");
    Assert(await Revisit(null) == 0, "a revisit with the same search text queried again");
    viewModel.SearchText = string.Empty;
    Assert(await Revisit(null) == 1 && viewModel.Items.Count == 5, "clearing the search text did not search");

    // The search box's debounced query asks the same question. Its TextChanged also fires as the
    // template is torn down (Text null) and rebuilt (Text ""), which must not count as a change.
    viewModel.SearchText = null!;
    Assert(viewModel.TryReuseLoadedRows(), "a null search text from a torn-down template did not reuse the rows");
    viewModel.SearchText = "row 2";
    Assert(!viewModel.TryReuseLoadedRows(), "typed search text reused rows loaded without it");
    viewModel.SearchText = string.Empty;
    Assert(viewModel.TryReuseLoadedRows(), "the search box's unchanged text did not reuse the rows");

    // A write through any repository makes the next revisit query and show it.
    await writer.AddAsync(new Transcript { Text = "saved elsewhere", Status = TranscriptStatus.Completed, Date = now.AddSeconds(5) });
    Assert(await Revisit(null) == 1 && viewModel.Items[0].Text == "saved elsewhere",
        "a revisit after another repository wrote a row did not query");
    Assert(await Revisit(null) == 0, "the revisit after that reload queried again");
    var changed = viewModel.Items[0];
    changed.Text = "updated elsewhere";
    await writer.UpdateAsync(changed);
    Assert(await Revisit(null) == 1, "a revisit after an update did not query");

    // MarkStale: storage cleanup deletes rows in its own context.
    viewModel.MarkStale();
    Assert(await Revisit(null) == 1, "a revisit after MarkStale did not query");
    Assert(await Revisit(null) == 0, "the revisit after the MarkStale reload queried again");

    // A write that lands while the query runs leaves the rows stale, not current.
    duringNextQuery = () => writer.AddAsync(new Transcript
    {
        Text = "landed mid-query", Status = TranscriptStatus.Completed, Date = now.AddSeconds(10),
    }).GetAwaiter().GetResult();
    viewModel.MarkStale();
    Assert(await Revisit(null) == 1, "the mid-query revisit did not query");
    Assert(await Revisit(null) == 1, "a revisit after a write during the last query did not query");

    // A failed or cancelled load is always retried.
    using (var cancelled = new CancellationTokenSource())
    {
        cancelled.Cancel();
        await viewModel.RefreshAsync(cancelled.Token);
        Assert(viewModel.Items.Count == 0 && viewModel.Status.HasError, "the cancelled load did not fail");
        Assert(await Revisit(null) == 1 && viewModel.Items.Count == 7 && !viewModel.Status.HasError,
            "a revisit after a cancelled load did not query again");
        viewModel.SearchText = "row";
        await viewModel.SearchAsync(cancelled.Token);
        viewModel.SearchText = string.Empty;
    }
    Assert(await Revisit(null) == 1 && viewModel.Items.Count == 7, "a revisit after a failed search did not query again");

    // A refresh (retry, a save) loads every row whatever the filter fields say, so it only
    // stands in for "All" with no search text.
    Assert(await Revisit(today) == 1, "choosing Today did not query");
    await viewModel.RefreshAsync();
    Assert(await Revisit(today) == 1 && viewModel.Items.Count < 7, "a refresh's unfiltered rows were reused for Today");
    await viewModel.RefreshAsync();
    Assert(await Revisit(null) == 0 && viewModel.Items.Count == 7, "a refresh's rows were not reused for All");
}

static IEnumerable<Transcript> ThrowAfter(IEnumerable<Transcript> rows, int count)
{
    foreach (var row in rows.Take(count)) yield return row;
    throw new InvalidOperationException("history result failed");
}

/// <summary>The grouping the per-row rebuild produced, written out independently of the view model.</summary>
static void AssertHistoryGroups(HistoryViewModel viewModel, IReadOnlyList<Transcript> rows, DateTime today, string what)
{
    Assert(viewModel.Items.Select(item => item.Id).SequenceEqual(rows.Select(item => item.Id)),
        $"{what}: rows are not in repository order");
    var expected = new List<object>();
    DateTime? currentDay = null;
    foreach (var row in rows)
    {
        var day = row.Date.ToLocalTime().Date;
        if (currentDay != day)
        {
            currentDay = day;
            expected.Add(ExpectedHistoryGroup(day, today));
        }
        expected.Add(row.Id);
    }
    var actual = viewModel.GroupedItems.Select(item => item is Transcript transcript ? (object)transcript.Id : item).ToList();
    Assert(actual.Count == expected.Count && actual.Zip(expected).All(pair => Equals(pair.First, pair.Second)),
        $"{what}: day groups differ ({actual.Count} entries, expected {expected.Count})");
}

/// <summary>The header a row's local day sits under, with <paramref name="today"/> as the view model's Today.</summary>
static HistoryDateGroup ExpectedHistoryGroup(DateTime day, DateTime today) =>
    day == today ? new HistoryDateGroup("history.section.today", "Today")
    : day == today.AddDays(-1) ? new HistoryDateGroup("history.section.yesterday", "Yesterday")
    : new HistoryDateGroup(null, day.ToString("MMMM d, yyyy", System.Globalization.CultureInfo.CurrentCulture));

static void Assert(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static async Task RunTranscriptionWorkflowTestsAsync(string root)
{
    Assert(!typeof(TranscriptionWorkflow).GetMethods()
        .Where(method => method.Name == nameof(TranscriptionWorkflow.TranscribeFileAsync))
        .SelectMany(method => method.GetParameters())
        .Any(parameter => parameter.ParameterType == typeof(bool)),
        "public file-transcription API exposed spoofable audio ownership");

    static async Task<(ApplicationDb Database, HistoryRepository History)> CreateStoreAsync(string parent, string name)
    {
        var storeRoot = Path.Combine(parent, name);
        Directory.CreateDirectory(storeRoot);
        var database = new ApplicationDb(new TestPaths(storeRoot));
        await database.MigrateAsync();
        return (database, new HistoryRepository(database));
    }

    var successStore = await CreateStoreAsync(root, "workflow-success");
    var successAudio = Path.Combine(root, "success.wav");
    await File.WriteAllBytesAsync(successAudio, [1, 2, 3]);
    using (var recorder = new FakeRecorder(successAudio))
    using (var devices = new FakeDevices())
    using (var workflow = new TranscriptionWorkflow(
        recorder,
        devices,
        new FakeTranscriber((_, _, _) => Task.FromResult(
            PortableTranscriptionResult.Success("portable words", "Test Whisper") with
            {
                Timestamps = new(
                    [new(0, 0, 0.8, "portable words")],
                    [new("portable", 0, 0.4, 0.95), new("words", 0.4, 0.8, 0.9)],
                    "portable words"),
            })),
        successStore.History))
    {
        var observedStates = new List<TranscriptionWorkflowState>();
        workflow.Changed += (_, _) => throw new InvalidOperationException("simulated subscriber failure");
        workflow.Changed += (_, _) => observedStates.Add(workflow.Snapshot.State);
        workflow.RefreshDevices();
        var started = await workflow.StartRecordingAsync();
        Assert(started.IsSuccess, "recording start did not report unambiguous success");
        Assert(workflow.Snapshot.State == TranscriptionWorkflowState.Recording, "recording did not enter Recording state");
        var result = await workflow.StopAndTranscribeAsync(new TranscriptionWorkflowRequest("en", "Test", Guid.NewGuid()));
        Assert(result.IsSuccess, "successful recording transcription failed");
        var saved = await successStore.History.ListAsync();
        Assert(saved.Count == 1 && saved[0].Text == "portable words" && saved[0].Status == TranscriptStatus.Completed
            && saved[0].WordTimestampsJson?.Contains("\"raw_text\":\"portable words\"", StringComparison.Ordinal) == true,
            "successful transcription was not persisted exactly once");
        Assert(observedStates.Contains(TranscriptionWorkflowState.Completed), "completion transition was not notified");
        var fileResult = await workflow.TranscribeFileAsync(successAudio,
            new TranscriptionWorkflowRequest("en", "File test", StoreWordTimestamps: false));
        var afterOptOut = await successStore.History.ListAsync();
        Assert(fileResult.IsSuccess && fileResult.Timestamps is null && afterOptOut.Count == 2
            && afterOptOut.Single(item => item.Mode == "File test").WordTimestampsJson is null,
            "word-timestamp opt-out did not omit result and persisted timing data");
    }

    // PR #3198 review round 2: the mode is switched from cloud to on-device while its cloud
    // request is in flight; the completed row keeps the cloud model that ran.
    var editedStore = await CreateStoreAsync(root, "workflow-mode-edited-mid-request");
    var editedAudio = Path.Combine(root, "edited.wav");
    await File.WriteAllBytesAsync(editedAudio, [1]);
    var editedMode = new Mode
    {
        Name = "Edited mid-request", ProviderType = "cloud", Model = "cloud",
        CloudProvider = "hyperwhisper", CloudAccuracyTier = "grokStt", CloudTranscriptionModel = "grok-voice-transcribe-2.0",
    };
    using (var recorder = new FakeRecorder(editedAudio))
    using (var devices = new FakeDevices())
    using (var workflow = new TranscriptionWorkflow(
        recorder,
        devices,
        new FakeTranscriber((_, _, _) =>
        {
            editedMode.ProviderType = "local";
            editedMode.Model = "parakeet-v3";
            return Task.FromResult(PortableTranscriptionResult.Success("cloud words", "HyperWhisper Cloud"));
        }),
        editedStore.History))
    {
        var result = await workflow.TranscribeFileAsync(editedAudio, new TranscriptionWorkflowRequest("en", SelectedMode: editedMode));
        var row = (await editedStore.History.ListAsync()).Single();
        Assert(result.IsSuccess && row.TranscriptionRoute == "hyperwhisperCloud" && row.TranscriptionModelId == "grok-voice-transcribe-2.0",
            $"a mode edited mid-request relabelled the row: {row.TranscriptionRoute}/{row.TranscriptionModelId}");
    }

    // HyperWhisper Cloud failed over: the row must not name the model that failed. Its label is
    // cleared, so History shows the provider text, which names who answered. A direct answer keeps it.
    foreach (var (served, labelled) in new (string, string?)[]
    {
        ("deepgram/nova-3-general (fallback from elevenlabs/scribe_v2)", null),
        // The region cannot reach ElevenLabs: a sibling answers with no "(fallback from …)" (#3388).
        ("deepgram/nova-3-general", "nova-3-general"),
        ("elevenlabs/scribe_v2", "scribe_v2"),
    })
    {
        var servedStore = await CreateStoreAsync(root, $"workflow-served-{served.Replace('/', '-').Replace(' ', '-')}");
        var servedAudio = Path.Combine(root, "served.wav");
        await File.WriteAllBytesAsync(servedAudio, [1]);
        var servedMode = new Mode
        {
            Name = "Served", ProviderType = "cloud", Model = "cloud", CloudProvider = "hyperwhisper",
            CloudAccuracyTier = "elevenLabs", CloudTranscriptionModel = "scribe_v2", PostProcessingMode = 0,
        };
        var local = new FakeTranscriber((_, _, _) => throw new InvalidOperationException("a cloud mode ran on device"));
        using var router = new ModeAwareTranscriptionRouter(local, local, new FixedCloud(new CloudTranscriptionResult(
            new CloudTranscript("answered", null, null, served), null, 1)));
        using var recorder = new FakeRecorder(servedAudio);
        using var devices = new FakeDevices();
        using var workflow = new TranscriptionWorkflow(recorder, devices, router, servedStore.History);
        var result = await workflow.TranscribeFileAsync(servedAudio, new TranscriptionWorkflowRequest("en", SelectedMode: servedMode));
        var row = (await servedStore.History.ListAsync()).Single();
        Assert(result.IsSuccess && row.TranscriptionProvider == $"HyperWhisper Cloud · {served}",
            $"the row lost the provider that answered: {row.TranscriptionProvider}");
        Assert(HyperWhisper.PortableApplication.TranscriptionLabels.ForHistory(row)?.ModelId == labelled,
            $"served by '{served}', History names '{HyperWhisper.PortableApplication.TranscriptionLabels.ForHistory(row)?.ModelName}'");
    }

    // #3388: the label of the model that really answered.
    {
        var asked = HyperWhisper.PortableApplication.TranscriptionLabels.ForCloud("hyperwhisper", "elevenLabs", "scribe_v2");
        foreach (var reported in new[] { "deepgram/nova-3-general", "deepgram/nova-3-general (fallback from elevenlabs/scribe_v2)" })
        {
            var answered = HyperWhisper.PortableApplication.TranscriptionLabels.ForAnswer(asked, reported)!;
            Assert(answered.IsHyperWhisperCloud && answered.VendorKey == "deepgram" && answered.VendorName == "Deepgram"
                && answered.ModelId == "nova-3-general" && answered.ModelName.StartsWith("Nova", StringComparison.Ordinal),
                $"'{reported}' was labelled {answered}");
        }
        foreach (var same in new string?[] { null, "", "elevenlabs/scribe_v2", "elevenlabs/scribe_v2_other", "someone-new/model" })
            Assert(HyperWhisper.PortableApplication.TranscriptionLabels.ForAnswer(asked, same) == asked, $"'{same}' changed the label");
        // A retired model is served as its replacement, inside the same company.
        var whisper = HyperWhisper.PortableApplication.TranscriptionLabels.ForCloud("hyperwhisper", "openaiWhisper", "whisper-1");
        Assert(HyperWhisper.PortableApplication.TranscriptionLabels.ForAnswer(whisper, "openai/gpt-transcribe")!.ModelName == "GPT Transcribe",
            "a retired model kept its name");
        var ownKey = HyperWhisper.PortableApplication.TranscriptionLabels.ForCloud("elevenlabs", null, "scribe_v2");
        Assert(HyperWhisper.PortableApplication.TranscriptionLabels.ForAnswer(ownKey, "deepgram/nova-3-general") == ownKey,
            "an own-key row took a HyperWhisper Cloud answer");
        // A backup the catalog does not know still shows when the server names it.
        var gemini = HyperWhisper.PortableApplication.TranscriptionLabels.ForAnswer(asked, "someone-new/model-x (fallback from elevenlabs/scribe_v2)")!;
        Assert(gemini.ModelName == "model-x" && gemini.VendorName == "someone-new", $"an unknown backup was labelled {gemini}");
    }

    var outputStore = await CreateStoreAsync(root, "workflow-speech-output");
    var outputAudio = Path.Combine(root, "speech-output.wav");
    await File.WriteAllBytesAsync(outputAudio, [1]);
    var outputMode = new Mode
    {
        Name = "Output parity",
        PostProcessingMode = 0,
        RemoveTrailingPeriod = true,
        Punctuation = true,
        Capitalization = true,
    };
    using (var recorder = new FakeRecorder(outputAudio))
    using (var devices = new FakeDevices())
    using (var injection = new FakeTextInjection())
    using (var workflow = new TranscriptionWorkflow(
        recorder,
        devices,
        new FakeTranscriber((_, _, _) => Task.FromResult(PortableTranscriptionResult.Success(
            "Um, I think API uses new line hyper whisper.", "Test Whisper"))),
        outputStore.History,
        textInjection: injection))
    {
        workflow.RefreshDevices();
        await workflow.StartRecordingAsync();
        var result = await workflow.StopAndTranscribeAsync(new TranscriptionWorkflowRequest(
            Language: "en",
            SelectedMode: outputMode,
            VocabularyReplacements: [new("hyper whisper", "HyperWhisper")],
            ModeVocabularyReplacements: [new("uses", "USES")],
            OutputOptions: new SpeechOutputProcessingOptions(
                RemoveFillerWords: true,
                RemoveTrailingPeriod: true,
                AutocapitalizeInsert: true),
            CursorContext: PortableCursorContext.MidSentence));
        const string transcriptText = "I think API USES \n\n HyperWhisper.";
        Assert(result.IsSuccess && result.RawText == "Um, I think API uses new line hyper whisper."
            && result.Text == transcriptText,
            "batch workflow did not preserve raw text or apply ordered filler/voice/global/mode output processing");
        Assert(injection.LastText == "I think API USES \n\n HyperWhisper ",
            "batch injection did not use injection-only period/spacing/autocapitalization output");
        var saved = (await outputStore.History.ListAsync()).Single();
        Assert(saved.Text == transcriptText && saved.TranscribedText == result.RawText,
            "history did not preserve transcript output separately from raw provider text");
    }

    var copyStore = await CreateStoreAsync(root, "workflow-copy-only");
    using (var recorder = new FakeRecorder(outputAudio))
    using (var devices = new FakeDevices())
    using (var injection = new FakeTextInjection())
    using (var workflow = new TranscriptionWorkflow(
        recorder,
        devices,
        new FakeTranscriber((_, _, _) => Task.FromResult(
            PortableTranscriptionResult.Success("I think API works.", "Test Whisper"))),
        copyStore.History,
        textInjection: injection))
    {
        workflow.RefreshDevices();
        await workflow.StartRecordingAsync();
        var result = await workflow.StopAndTranscribeAsync(new TranscriptionWorkflowRequest(
            Language: "en",
            SelectedMode: outputMode,
            OutputOptions: new SpeechOutputProcessingOptions(
                RemoveFillerWords: false,
                RemoveTrailingPeriod: true,
                AutocapitalizeInsert: true),
            PasteResultText: false,
            CursorContext: PortableCursorContext.MidSentence));
        Assert(result.IsSuccess && result.InjectionOutcome == TextInjectionOutcome.CopiedToClipboard
            && injection.CallCount == 0 && injection.CopyCallCount == 1
            && injection.LastCopiedText == "I think API works ",
            "auto-paste off did not copy injection output without injecting");
        Assert((await copyStore.History.ListAsync()).Single().Text == "I think API works.",
            "auto-paste off did not save completed transcript history");
        await workflow.StartRecordingAsync();
        var kept = await workflow.StopAndTranscribeAsync(new TranscriptionWorkflowRequest(
            Language: "en", SelectedMode: outputMode, DeliverText: false));
        Assert(kept is { IsSuccess: true, InjectionOutcome: null } && kept.Text!.Contains("API works")
            && injection.CallCount == 0 && injection.CopyCallCount == 1
            && (await copyStore.History.ListAsync()).Count == 2,
            "a text that stays in the app was pasted, copied, or not saved");
    }

    var postStore = await CreateStoreAsync(root, "workflow-postprocessing");
    var postAudio = Path.Combine(root, "post.wav");
    await File.WriteAllBytesAsync(postAudio, [1]);
    var localMode = new Mode
    {
        Name = "Local cleanup",
        PostProcessingMode = 2,
        PostProcessingProvider = "local_llm",
        LocalPostProcessingModel = "test.gguf",
    };
    var cloudMode = new Mode
    {
        Name = "Cloud cleanup",
        PostProcessingMode = 1,
        PostProcessingProvider = "anthropic",
        LanguageModel = "claude-haiku-4-5",
    };
    var appliedPostProcessor = new FakePostProcessor((text, _, _) => Task.FromResult(
        PortablePostProcessingResult.Applied("Cleaned words", "Local LLM · test.gguf · cpu")));
    var modeAwareTranscriber = new FakeTranscriber((_, _, _) => Task.FromResult(
        PortableTranscriptionResult.Success("raw words", "Test Whisper")));
    using var appliedInjection = new FakeTextInjection();
    using (var recorder = new FakeRecorder(postAudio))
    using (var devices = new FakeDevices())
    using (var workflow = new TranscriptionWorkflow(
        recorder,
        devices,
        modeAwareTranscriber,
        postStore.History,
        appliedPostProcessor,
        appliedInjection))
    {
        workflow.RefreshDevices();
        await workflow.StartRecordingAsync();
        var result = await workflow.StopAndTranscribeAsync(
            new TranscriptionWorkflowRequest("en", localMode.Name, localMode.Id, localMode));
        Assert(result.IsSuccess && result.Text == "Cleaned words" && result.RawText == "raw words",
            "applied post-processing result did not preserve raw output");
        var saved = (await postStore.History.ListAsync()).Single();
        Assert(saved.Status == TranscriptStatus.Completed
            && saved.Text == "Cleaned words"
            && saved.TranscribedText == "raw words"
            && saved.PostProcessedText == "Cleaned words"
            && saved.PostProcessingProvider == "Local LLM · test.gguf · cpu",
            "post-processing fields were not persisted with Windows semantics");
        Assert(appliedPostProcessor.CallCount == 1, "enabled local post-processing was not invoked exactly once");
        Assert(modeAwareTranscriber.LastRequest?.SelectedMode == localMode,
            "selected mode was not passed safely to the transcription backend");
        Assert(appliedInjection.LastText == "Cleaned words ",
            "text injection ran before local post-processing or received raw text");
        Assert(result.InjectionOutcome == TextInjectionOutcome.Pasted
            && workflow.Snapshot.Message == "Transcription pasted and saved to history",
            "successful paste outcome was not surfaced honestly");

        var cloudResult = await workflow.TranscribeFileAsync(
            postAudio, new TranscriptionWorkflowRequest("en", cloudMode.Name, cloudMode.Id, cloudMode));
        Assert(cloudResult.IsSuccess && appliedPostProcessor.CallCount == 2,
            "enabled cloud post-processing was not routed through the shared processor");

        var injectionCalls = appliedInjection.CallCount;
        var fileResult = await workflow.TranscribeFileAsync(
            postAudio,
            new TranscriptionWorkflowRequest("en", localMode.Name, localMode.Id, localMode));
        Assert(fileResult.IsSuccess && fileResult.InjectionOutcome is null
            && appliedInjection.CallCount == injectionCalls,
            "file transcription injected into the active application");
    }

    foreach (var (outcome, expectedMessage) in new[]
    {
        (TextInjectionOutcome.Pasted, "Transcription pasted and saved to history"),
        (TextInjectionOutcome.CopiedToClipboard, "Transcription copied to clipboard and saved to history"),
        (TextInjectionOutcome.SecureFieldSkipped, "Transcription saved; secure field was not modified"),
        (TextInjectionOutcome.Failed, "Transcription saved, but text injection failed"),
    })
    {
        var outcomeStore = await CreateStoreAsync(root, $"workflow-injection-{outcome}");
        var outcomeAudio = Path.Combine(root, $"injection-{outcome}.wav");
        await File.WriteAllBytesAsync(outcomeAudio, [1]);
        using var recorder = new FakeRecorder(outcomeAudio);
        using var devices = new FakeDevices();
        using var injection = new FakeTextInjection(outcome);
        using var workflow = new TranscriptionWorkflow(
            recorder,
            devices,
            new FakeTranscriber((_, _, _) => Task.FromResult(
                PortableTranscriptionResult.Success("injected words", "Test Whisper"))),
            outcomeStore.History,
            textInjection: injection);
        workflow.RefreshDevices();
        await workflow.StartRecordingAsync();
        var result = await workflow.StopAndTranscribeAsync(new TranscriptionWorkflowRequest());
        Assert(result.IsSuccess && result.InjectionOutcome == outcome,
            $"{outcome} injection outcome was not returned");
        Assert(workflow.Snapshot.Message == expectedMessage,
            $"{outcome} injection status was not surfaced honestly");
        Assert((await outcomeStore.History.ListAsync()).Single().Status == TranscriptStatus.Completed,
            $"{outcome} injection outcome incorrectly invalidated transcription");
    }

    var fallbackStore = await CreateStoreAsync(root, "workflow-postprocessing-fallback");
    var fallbackAudio = Path.Combine(root, "post-fallback.wav");
    await File.WriteAllBytesAsync(fallbackAudio, [1]);
    foreach (var failure in new[]
    {
        PortablePostProcessingResult.Skipped("raw fallback", "postprocessing.failed", "expected failure"),
        PortablePostProcessingResult.Skipped("raw fallback", "postprocessing.cancelled", "expected cancellation"),
        new PortablePostProcessingResult("", true, "Local LLM"),
    })
    {
        using var recorder = new FakeRecorder(fallbackAudio);
        using var devices = new FakeDevices();
        using var workflow = new TranscriptionWorkflow(
            recorder,
            devices,
            new FakeTranscriber((_, _, _) => Task.FromResult(
                PortableTranscriptionResult.Success("raw fallback", "Test Whisper"))),
            fallbackStore.History,
            new FakePostProcessor((_, _, _) => Task.FromResult(failure)));
        workflow.RefreshDevices();
        var result = await workflow.TranscribeFileAsync(
            fallbackAudio,
            new TranscriptionWorkflowRequest("en", localMode.Name, localMode.Id, localMode));
        Assert(result.IsSuccess && result.Text == "raw fallback" && result.PostProcessedText is null,
            "post-processing failure/cancellation did not preserve raw transcription");
    }
    Assert((await fallbackStore.History.ListAsync()).All(item =>
        item.Status == TranscriptStatus.Completed
        && item.Text == "raw fallback"
        && item.TranscribedText == "raw fallback"
        && item.PostProcessedText is null
        && item.PostProcessingProvider is null),
        "fallback history claimed a fake post-processing completion");

    var persistenceStore = await CreateStoreAsync(root, "workflow-persistence-failure");
    await using (var context = persistenceStore.Database.CreateContext())
    {
        await context.Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER reject_transcript BEFORE INSERT ON Transcripts BEGIN SELECT RAISE(ABORT, 'simulated persistence failure'); END;");
    }
    var persistenceAudio = Path.Combine(root, "persistence.wav");
    await File.WriteAllBytesAsync(persistenceAudio, [1]);
    using (var recorder = new FakeRecorder(persistenceAudio))
    using (var devices = new FakeDevices())
    using (var workflow = new TranscriptionWorkflow(
        recorder,
        devices,
        new FakeTranscriber((_, _, _) => Task.FromResult(PortableTranscriptionResult.Success("valid backend text", "Test Whisper"))),
        persistenceStore.History))
    {
        workflow.RefreshDevices();
        var result = await workflow.TranscribeFileAsync(persistenceAudio, new TranscriptionWorkflowRequest());
        Assert(!result.IsSuccess && workflow.Snapshot.State == TranscriptionWorkflowState.Failed
            && workflow.Snapshot.ErrorCode == "workflow.persistence_failed",
            "persistence failure after backend success was not classified or exposed correctly");
        Assert((await persistenceStore.History.ListAsync()).Count == 0, "persistence failure created fake completed history");
    }

    var failureStore = await CreateStoreAsync(root, "workflow-failure");
    var failureAudio = Path.Combine(root, "failure.wav");
    await File.WriteAllBytesAsync(failureAudio, [1]);
    using (var recorder = new FakeRecorder(failureAudio))
    using (var devices = new FakeDevices())
    using (var workflow = new TranscriptionWorkflow(
        recorder,
        devices,
        new FakeTranscriber((_, _, _) => Task.FromResult(PortableTranscriptionResult.Failed(
            PortableTranscriptionErrorCode.TranscriptionFailed,
            "expected backend rejection"))),
        failureStore.History))
    {
        var failedWasNotified = false;
        workflow.Changed += (_, _) => failedWasNotified |= workflow.Snapshot.State == TranscriptionWorkflowState.Failed;
        workflow.RefreshDevices();
        await workflow.StartRecordingAsync();
        var result = await workflow.StopAndTranscribeAsync(new TranscriptionWorkflowRequest());
        Assert(!result.IsSuccess && failedWasNotified, "backend result failure transition was not visible");
        var failed = (await failureStore.History.ListAsync()).Single();
        Assert(failed.Status == TranscriptStatus.Failed
            && failed.FailedReason == "expected backend rejection"
            && failed.AudioFilePath == failureAudio,
            "backend failure did not persist a terminal retryable history row");
        Assert(File.Exists(failureAudio), "owned audio was deleted after a non-cancel failure");
    }

    // A backend that answers with no text (Whisper's markers-only silence,
    // once stripped) is no speech, not a generic failure, and nothing is delivered (#1742).
    var silentStore = await CreateStoreAsync(root, "workflow-no-speech");
    var silentAudio = Path.Combine(root, "silent.wav");
    await File.WriteAllBytesAsync(silentAudio, [1]);
    using (var recorder = new FakeRecorder(silentAudio))
    using (var devices = new FakeDevices())
    using (var workflow = new TranscriptionWorkflow(
        recorder,
        devices,
        new FakeTranscriber((_, _, _) => Task.FromResult(PortableTranscriptionResult.Success("", "Test Whisper"))),
        silentStore.History))
    {
        workflow.RefreshDevices();
        await workflow.StartRecordingAsync();
        var result = await workflow.StopAndTranscribeAsync(new TranscriptionWorkflowRequest());
        Assert(!result.IsSuccess && result.InjectionOutcome is null
            && workflow.Snapshot.ErrorCode == "workflow.no_speech"
            // The result carries it too: a waiting import can replace the snapshot at once.
            && result.WorkflowErrorCode == "workflow.no_speech",
            $"an empty transcript was not reported as no speech: {workflow.Snapshot.ErrorCode}/{result.WorkflowErrorCode}");
        var failed = (await silentStore.History.ListAsync()).Single();
        Assert(failed.Status == TranscriptStatus.Failed && failed.FailedReason == "No speech was detected.",
            "an empty transcript did not leave a no-speech history row");
    }

    // The cloud client reports the same silence as a NoSpeech failure. Its row and its code must match.
    foreach (var credits in new double?[] { null, 7.5 })
    {
        var cloudSilentStore = await CreateStoreAsync(root, $"workflow-cloud-no-speech-{credits}");
        var cloudSilentAudio = Path.Combine(root, $"cloud-silent-{credits}.wav");
        await File.WriteAllBytesAsync(cloudSilentAudio, [1]);
        var local = new FakeTranscriber((_, _, _) => throw new InvalidOperationException("a cloud mode ran on device"));
        using var router = new ModeAwareTranscriptionRouter(local, local, new FixedCloud(new CloudTranscriptionResult(
            null, new CloudTranscriptionFailure(CloudTranscriptionErrorCode.NoSpeech, "No speech was detected.",
                CloudTranscriptionProvider.HyperWhisperCloud, CreditsCharged: credits), 1)));
        using var recorder = new FakeRecorder(cloudSilentAudio);
        using var devices = new FakeDevices();
        using var workflow = new TranscriptionWorkflow(recorder, devices, router, cloudSilentStore.History);
        workflow.RefreshDevices();
        await workflow.StartRecordingAsync();
        var result = await workflow.StopAndTranscribeAsync(new TranscriptionWorkflowRequest(
            SelectedMode: new Mode { Name = "Cloud", ProviderType = "cloud", CloudProvider = "hyperwhisper" }));
        Assert(!result.IsSuccess && workflow.Snapshot.ErrorCode == "workflow.no_speech",
            $"a silent cloud dictation was not reported as no speech: {workflow.Snapshot.ErrorCode}");
        var failed = (await cloudSilentStore.History.ListAsync()).Single();
        var message = credits is null ? "No speech was detected." : $"No speech was detected · {credits} credits";
        Assert(result.CreditsCharged == credits && result.Failure?.Message == message && result.InjectionOutcome is null,
            "the silent charge was lost from the workflow result");
        Assert(failed.Status == TranscriptStatus.Failed && failed.FailedReason == message
            && failed.TranscriptionProvider == "HyperWhisper Cloud" && File.Exists(cloudSilentAudio),
            "a silent cloud dictation did not leave a retryable no-speech history row");
    }

    var exceptionStore = await CreateStoreAsync(root, "workflow-exception");
    var exceptionAudio = Path.Combine(root, "exception.wav");
    await File.WriteAllBytesAsync(exceptionAudio, [1]);
    using (var recorder = new FakeRecorder(exceptionAudio))
    using (var devices = new FakeDevices())
    using (var workflow = new TranscriptionWorkflow(
        recorder,
        devices,
        new FakeTranscriber((_, _, _) => throw new InvalidOperationException("simulated backend exception")),
        exceptionStore.History))
    {
        workflow.RefreshDevices();
        var result = await workflow.TranscribeFileAsync(exceptionAudio, new TranscriptionWorkflowRequest());
        Assert(!result.IsSuccess && workflow.Snapshot.ErrorCode == "workflow.backend_failed",
            "backend exception was misclassified as a persistence failure");
        var failed = (await exceptionStore.History.ListAsync()).Single();
        Assert(failed.Status == TranscriptStatus.Failed && failed.FailedReason?.Length > 0,
            "backend exception did not terminate its processing history row");
        Assert(File.Exists(exceptionAudio), "external source was deleted after backend failure");
    }

    var cancellationStore = await CreateStoreAsync(root, "workflow-cancel");
    var cancellationAudio = Path.Combine(root, "cancel.wav");
    await File.WriteAllBytesAsync(cancellationAudio, [1]);
    var transcriptionEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using (var recorder = new FakeRecorder(cancellationAudio))
    using (var devices = new FakeDevices())
    using (var workflow = new TranscriptionWorkflow(
        recorder,
        devices,
        new FakeTranscriber(async (_, _, cancellationToken) =>
        {
            transcriptionEntered.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return PortableTranscriptionResult.Success("unreachable", "Test Whisper");
        }),
        cancellationStore.History))
    {
        workflow.RefreshDevices();
        var task = workflow.TranscribeFileAsync(cancellationAudio, new TranscriptionWorkflowRequest());
        await transcriptionEntered.Task;
        await workflow.CancelAsync();
        var result = await task;
        Assert(result.Failure?.Code == PortableTranscriptionErrorCode.Cancelled, "file transcription cancellation was not structured");
        Assert((await cancellationStore.History.ListAsync()).Count == 0, "cancelled transcription created fake history");
    }

    var ownedSuccessStore = await CreateStoreAsync(root, "workflow-owned-import-success");
    var ownedSuccessAudio = Path.Combine(root, "owned-success.wav");
    await File.WriteAllBytesAsync(ownedSuccessAudio, [1]);
    using (var recorder = new FakeRecorder(ownedSuccessAudio))
    using (var devices = new FakeDevices())
    using (var workflow = new TranscriptionWorkflow(
        recorder,
        devices,
        new FakeTranscriber((_, _, _) => Task.FromResult(
            PortableTranscriptionResult.Success("owned import", "Test Whisper"))),
        ownedSuccessStore.History))
    {
        workflow.RefreshDevices();
        var result = await workflow.TranscribeOwnedFileAsync(
            ownedSuccessAudio, new TranscriptionWorkflowRequest());
        Assert(result.IsSuccess && File.Exists(ownedSuccessAudio)
            && (await ownedSuccessStore.History.ListAsync()).Single().AudioFilePath == ownedSuccessAudio,
            "completed app-owned import was not retained for history");
    }

    var ownedFailureStore = await CreateStoreAsync(root, "workflow-owned-import-failure");
    var ownedFailureAudio = Path.Combine(root, "owned-failure.wav");
    await File.WriteAllBytesAsync(ownedFailureAudio, [1]);
    using (var recorder = new FakeRecorder(ownedFailureAudio))
    using (var devices = new FakeDevices())
    using (var workflow = new TranscriptionWorkflow(
        recorder,
        devices,
        new FakeTranscriber((_, _, _) => Task.FromResult(PortableTranscriptionResult.Failed(
            PortableTranscriptionErrorCode.TranscriptionFailed, "expected owned failure"))),
        ownedFailureStore.History))
    {
        workflow.RefreshDevices();
        var result = await workflow.TranscribeOwnedFileAsync(
            ownedFailureAudio, new TranscriptionWorkflowRequest());
        var failed = (await ownedFailureStore.History.ListAsync()).Single();
        Assert(!result.IsSuccess && File.Exists(ownedFailureAudio) && failed.AudioFilePath == ownedFailureAudio
            && failed.Status == TranscriptStatus.Failed,
            "a failed import cannot be retried from History");
    }

    var ownedCancellationStore = await CreateStoreAsync(root, "workflow-owned-import-cancel");
    var ownedCancellationAudio = Path.Combine(root, "owned-cancel.wav");
    await File.WriteAllBytesAsync(ownedCancellationAudio, [1]);
    var ownedTranscriptionEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using (var recorder = new FakeRecorder(ownedCancellationAudio))
    using (var devices = new FakeDevices())
    using (var workflow = new TranscriptionWorkflow(
        recorder,
        devices,
        new FakeTranscriber(async (_, _, cancellationToken) =>
        {
            ownedTranscriptionEntered.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return PortableTranscriptionResult.Success("unreachable", "Test Whisper");
        }),
        ownedCancellationStore.History))
    {
        workflow.RefreshDevices();
        var task = workflow.TranscribeOwnedFileAsync(
            ownedCancellationAudio, new TranscriptionWorkflowRequest());
        await ownedTranscriptionEntered.Task;
        await workflow.CancelAsync();
        var result = await task;
        Assert(result.Failure?.Code == PortableTranscriptionErrorCode.Cancelled
            && File.Exists(ownedCancellationAudio)
            && (await ownedCancellationStore.History.ListAsync()).Single() is
                { Status: TranscriptStatus.Failed, FailedReason: "Transcription cancelled" } cancelledRow
            && cancelledRow.AudioFilePath == ownedCancellationAudio,
            "a cancelled import cannot be retried from History");
    }

    var cleanupStore = await CreateStoreAsync(root, "workflow-cancel-cleanup-failure");
    await using (var context = cleanupStore.Database.CreateContext())
    {
        await context.Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER reject_cancel_delete BEFORE DELETE ON Transcripts BEGIN SELECT RAISE(ABORT, 'simulated delete failure'); END;");
    }
    var cleanupAudio = Path.Combine(root, "cancel-cleanup.wav");
    await File.WriteAllBytesAsync(cleanupAudio, [1]);
    var cleanupEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using (var recorder = new FakeRecorder(cleanupAudio))
    using (var devices = new FakeDevices())
    using (var workflow = new TranscriptionWorkflow(
        recorder,
        devices,
        new FakeTranscriber(async (_, _, cancellationToken) =>
        {
            cleanupEntered.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return PortableTranscriptionResult.Success("unreachable", "Test Whisper");
        }),
        cleanupStore.History))
    {
        workflow.RefreshDevices();
        await workflow.StartRecordingAsync();
        var task = workflow.StopAndTranscribeAsync(new TranscriptionWorkflowRequest());
        await cleanupEntered.Task;
        await workflow.CancelAsync();
        var result = await task;
        var retained = (await cleanupStore.History.ListAsync()).Single();
        Assert(result.Failure?.Code == PortableTranscriptionErrorCode.Cancelled,
            "cleanup failure changed structured cancellation result");
        Assert(retained.Status == TranscriptStatus.Failed
            && retained.FailedReason == "Cancellation cleanup did not finish",
            "failed cancellation deletion left a Processing row");
        Assert(File.Exists(cleanupAudio),
            "failed cancellation deletion created a dangling history audio path");
    }

    var falseDeleteStore = await CreateStoreAsync(root, "workflow-cancel-delete-false");
    var falseDeleteAudio = Path.Combine(root, "cancel-delete-false.wav");
    await File.WriteAllBytesAsync(falseDeleteAudio, [1]);
    var falseDeleteEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using (var recorder = new FakeRecorder(falseDeleteAudio))
    using (var devices = new FakeDevices())
    using (var workflow = new TranscriptionWorkflow(
        recorder,
        devices,
        new FakeTranscriber(async (_, _, cancellationToken) =>
        {
            falseDeleteEntered.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return PortableTranscriptionResult.Success("unreachable", "Test Whisper");
        }),
        new FalseDeleteHistoryStore(falseDeleteStore.History)))
    {
        workflow.RefreshDevices();
        await workflow.StartRecordingAsync();
        var task = workflow.StopAndTranscribeAsync(new TranscriptionWorkflowRequest());
        await falseDeleteEntered.Task;
        await workflow.CancelAsync();
        await task;
        var retained = (await falseDeleteStore.History.ListAsync()).Single();
        Assert(retained.Status == TranscriptStatus.Failed && File.Exists(falseDeleteAudio),
            "false cancellation deletion left a dangling or Processing history row");
    }

    var raceStore = await CreateStoreAsync(root, "workflow-stop-race");
    var raceAudio = Path.Combine(root, "race.wav");
    await File.WriteAllBytesAsync(raceAudio, [1]);
    using (var recorder = new FakeRecorder(raceAudio) { BlockStop = true })
    using (var devices = new FakeDevices())
    using (var workflow = new TranscriptionWorkflow(
        recorder,
        devices,
        new FakeTranscriber((_, _, _) => Task.FromResult(PortableTranscriptionResult.Success("should cancel", "Test Whisper"))),
        raceStore.History))
    {
        workflow.RefreshDevices();
        await workflow.StartRecordingAsync();
        var stopping = Task.Run(() => workflow.StopAndTranscribeAsync(new TranscriptionWorkflowRequest()));
        await recorder.StopEntered.Task;
        await workflow.CancelAsync();
        Assert(recorder.StopCount == 1, "cancel raced with stop and called recorder.Stop twice");
        recorder.ReleaseStop.Set();
        var result = await stopping;
        Assert(result.Failure?.Code == PortableTranscriptionErrorCode.Cancelled, "stop/cancel race did not cancel transcription");
        Assert(recorder.StopCount == 1, "stop/cancel race called recorder.Stop twice after completion");
        Assert((await raceStore.History.ListAsync()).Count == 0, "stop/cancel race created fake history");
    }

    var orphanStore = await CreateStoreAsync(root, "workflow-orphan");
    var orphan = new Transcript { Status = TranscriptStatus.Processing, AudioFilePath = "/tmp/orphan.wav" };
    await orphanStore.History.AddAsync(orphan);
    Assert(await orphanStore.History.FailOrphanedProcessingAsync() == 1,
        "orphan processing safety net did not find the row");
    var repaired = await orphanStore.History.GetAsync(orphan.Id);
    Assert(repaired?.Status == TranscriptStatus.Failed && repaired.FailedReason?.Length > 0,
        "orphan processing row remained non-terminal");

    // Issue #626. `AudioDevices` is a get-only property over one collection instance that is
    // refilled in place, so it raises no PropertyChanged and a converter binding over it reads an
    // empty list once and never again. The Linux head hid its whole audio-input row that way: every
    // microphone was enumerated and the app still offered none, for the life of the process.
    var deviceStore = await CreateStoreAsync(root, "workflow-device-notify");
    var deviceAudio = Path.Combine(root, "devices.wav");
    await File.WriteAllBytesAsync(deviceAudio, [1, 2, 3]);
    using (var recorder = new FakeRecorder(deviceAudio))
    using (var devices = new SwitchableDevices())
    using (var workflow = new TranscriptionWorkflow(
        recorder, devices, new FakeTranscriber((_, _, _) => Task.FromResult(PortableTranscriptionResult.Success("ok", "Test Whisper"))), deviceStore.History))
    using (var viewModel = new TranscriptionWorkflowViewModel(
        workflow, () => new TranscriptionWorkflowRequest()))
    {
        var notifications = new List<string?>();
        var refills = 0;
        viewModel.PropertyChanged += (_, args) => notifications.Add(args.PropertyName);
        viewModel.DevicesChanged += (_, _) => refills++;
        // Stand in for the bound picker: a ComboBox answers an emptied ItemsSource by writing null
        // back through its two-way selection binding, in the middle of the refill.
        viewModel.AudioDevices.CollectionChanged += (_, _) =>
        {
            if (viewModel.AudioDevices.Count == 0) viewModel.SelectedAudioDevice = null;
        };
        Assert(!viewModel.HasAudioDevices && viewModel.AudioDevices.Count == 0,
            "the view model reported a microphone before the input service offered one");

        devices.Available = [new AudioInputDevice("mic-1", "Test microphone", true)];
        workflow.RefreshDevices();
        Assert(viewModel.AudioDevices.Count == 1 && viewModel.HasAudioDevices,
            "an enumerated microphone did not reach the view model");
        Assert(notifications.Contains(nameof(TranscriptionWorkflowViewModel.HasAudioDevices)),
            "the view model filled its device list without notifying, so a bound view cannot show it");
        Assert(refills == 1, "the refill signal a copying view needs was not raised exactly once");

        // A refresh that finds the same microphones must not move the collection at all. Clearing
        // and refilling makes every bound picker drop its selection, and the view model's value
        // does not change, so no notification can put it back — the picker just goes blank.
        var moves = 0;
        viewModel.AudioDevices.CollectionChanged += (_, _) => moves++;
        workflow.RefreshDevices();
        Assert(moves == 0, "an unchanged device list still moved, which blanks every bound picker");
        Assert(viewModel.SelectedAudioDevice?.Id == "mic-1" && workflow.Snapshot.SelectedAudioDeviceId == "mic-1",
            "a refresh let the picker's transient null clear the chosen microphone");

        // A picker bound two-way writes null when its view is torn down — on Linux, every time the
        // user leaves the Home page. That is not a choice, and letting it through left the workflow
        // with no device, so the next recording refused with "No audio input device is available."
        viewModel.SelectedAudioDevice = null;
        Assert(viewModel.SelectedAudioDevice?.Id == "mic-1",
            "a torn-down picker cleared the chosen microphone");
        Assert(workflow.Snapshot.SelectedAudioDeviceId == "mic-1",
            "a torn-down picker left the workflow unable to record");

        devices.Available = [];
        workflow.RefreshDevices();
        Assert(!viewModel.HasAudioDevices && refills == 3,
            "an unplugged microphone did not reach the view model");
        Assert(viewModel.SelectedAudioDevice is null,
            "an unplugged microphone stayed selected");
    }
}

/// <summary>
/// A retry of a Failed row whose audio is not WAV, in a local Parakeet mode,
/// reaches the transcriber as a WAV (issue #1675).
/// </summary>
/// <remarks>
/// Uses the REAL ffmpeg import Linux Transcribe File and the Local API run
/// (<see cref="DurableAudioImportService"/> over the ffmpeg normalizer). Before
/// the fix the WAV-only Parakeet daemon got the row's stored MP3 and failed at
/// once. The row keeps its own audio, and the converted WAV is deleted after.
/// </remarks>
static async Task RunParakeetRetryConversionTestsAsync(string root)
{
    static Mode Parakeet() => new()
    {
        Id = Guid.NewGuid(), Name = "Parakeet retry", Language = "en",
        ProviderType = "local", LocalEngine = "parakeet",
    };
    static Mode Whisper() => new()
    {
        Id = Guid.NewGuid(), Name = "Whisper retry", Language = "en",
        ProviderType = "local", LocalEngine = "whisper",
    };
    static bool IsWave(string path)
    {
        var header = File.ReadAllBytes(path).AsSpan(0, 12);
        return header[..4].SequenceEqual("RIFF"u8) && header[8..12].SequenceEqual("WAVE"u8);
    }

    var storeRoot = Path.Combine(root, "retry-parakeet-convert");
    Directory.CreateDirectory(storeRoot);
    var paths = new TestPaths(storeRoot);
    var database = new ApplicationDb(paths);
    await database.MigrateAsync();
    var history = new HistoryRepository(database);
    Directory.CreateDirectory(paths.RecordingsDirectory);
    var mp3 = Path.Combine(paths.RecordingsDirectory, $"local-api-{Guid.NewGuid():N}.mp3");
    using (var ffmpeg = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ffmpeg")
    {
        ArgumentList = { "-hide_banner", "-loglevel", "error", "-nostdin", "-y", "-f", "lavfi",
            "-i", "sine=frequency=440:duration=3", "-ac", "1", "-ar", "16000", "-b:a", "16k", mp3 },
        RedirectStandardError = true,
    })!)
    {
        var stderr = await ffmpeg.StandardError.ReadToEndAsync();
        await ffmpeg.WaitForExitAsync();
        Assert(ffmpeg.ExitCode == 0 && File.Exists(mp3), $"ffmpeg could not make the fixture MP3: {stderr}");
    }
    Assert(!IsWave(mp3), "the fixture MP3 is already a WAV; the test would prove nothing");

    async Task<Transcript> FailedRowAsync(string audio)
    {
        var row = new Transcript
        {
            Text = "Transcription failed: The Parakeet daemon could not transcribe the audio.",
            FailedReason = "The Parakeet daemon could not transcribe the audio.",
            Status = TranscriptStatus.Failed,
            AudioFilePath = audio,
        };
        await history.AddAsync(row);
        return row;
    }
    TranscriptionWorkflow Workflow(FakeTranscriber transcriber) => new(
        new FakeRecorder(mp3), new FakeDevices(), transcriber, history,
        retryAudioImport: new DurableAudioImportService(new AcceptPrivateFileService(), paths));

    // 1. MP3 row, Parakeet mode: the transcriber sees a WAV; the row completes,
    //    keeps its MP3, and the converted WAV is gone afterwards.
    string? seenPath = null;
    var seenWave = false;
    var converting = new FakeTranscriber((path, _, _) =>
    {
        seenPath = path;
        seenWave = IsWave(path);
        return Task.FromResult(PortableTranscriptionResult.Success("converted words", "Parakeet"));
    });
    var mp3Row = await FailedRowAsync(mp3);
    using (var workflow = Workflow(converting))
    {
        var result = await workflow.RetryTranscriptAsync(mp3Row.Id, new TranscriptionWorkflowRequest(SelectedMode: Parakeet()));
        var saved = await history.GetAsync(mp3Row.Id);
        Assert(result.IsSuccess && seenWave && seenPath != mp3, "a Parakeet retry of an MP3 row did not reach the transcriber as a WAV");
        Assert(saved is { Status: TranscriptStatus.Completed, Text: "converted words" } && saved.AudioFilePath == mp3 && File.Exists(mp3),
            "a converted Parakeet retry did not complete the row on its own audio");
        Assert(seenPath is not null && !File.Exists(seenPath), "the converted retry WAV was left behind");
    }

    // 2. Bytes ffmpeg cannot decode: a clear format failure at once, and the
    //    transcriber never runs.
    var garbage = Path.Combine(paths.RecordingsDirectory, $"local-api-{Guid.NewGuid():N}.mp3");
    await File.WriteAllBytesAsync(garbage, Enumerable.Repeat((byte)0x5A, 4096).ToArray());
    var garbageRow = await FailedRowAsync(garbage);
    var never = new FakeTranscriber((_, _, _) => Task.FromResult(PortableTranscriptionResult.Success("unreachable", "Parakeet")));
    using (var workflow = Workflow(never))
    {
        var result = await workflow.RetryTranscriptAsync(garbageRow.Id, new TranscriptionWorkflowRequest(SelectedMode: Parakeet()));
        var saved = await history.GetAsync(garbageRow.Id);
        Assert(!result.IsSuccess && result.Failure?.Code == PortableTranscriptionErrorCode.InvalidRequest
            && result.Failure.Message.Contains("WAV", StringComparison.Ordinal) && never.CallCount == 0,
            "an undecodable Parakeet retry did not fail with a clear format error before the transcriber");
        Assert(saved is { Status: TranscriptStatus.Failed, RetryCount: 1 } && saved.FailedReason!.Contains("WAV", StringComparison.Ordinal)
            && saved.AudioFilePath == garbage && File.Exists(garbage),
            "an undecodable Parakeet retry did not leave the row Failed on its own audio with the format reason");
        Assert(!Directory.GetFiles(paths.RecordingsDirectory).Any(file =>
                file.EndsWith(".wav", StringComparison.Ordinal) || file.EndsWith(".partial", StringComparison.Ordinal)),
            "a failed retry conversion left files in the recordings directory");
    }

    // 3. A Whisper mode reads any format: the MP3 passes through unconverted.
    var whisperRow = await FailedRowAsync(mp3);
    string? whisperPath = null;
    var whisper = new FakeTranscriber((path, _, _) =>
    {
        whisperPath = path;
        return Task.FromResult(PortableTranscriptionResult.Success("whisper words", "Whisper"));
    });
    using (var workflow = Workflow(whisper))
    {
        var result = await workflow.RetryTranscriptAsync(whisperRow.Id, new TranscriptionWorkflowRequest(SelectedMode: Whisper()));
        Assert(result.IsSuccess && whisperPath == mp3, "a Whisper retry converted audio it did not need to");
    }
}

static async Task RunHistoryRetryTestsAsync(string root)
{
    static async Task<(ApplicationDb Database, HistoryRepository History)> CreateStoreAsync(string parent, string name)
    {
        var storeRoot = Path.Combine(parent, name);
        Directory.CreateDirectory(storeRoot);
        var database = new ApplicationDb(new TestPaths(storeRoot));
        await database.MigrateAsync();
        return (database, new HistoryRepository(database));
    }

    static Mode RetryMode(string name = "Retry mode") => new()
    {
        Id = Guid.NewGuid(),
        Name = name,
        Language = "en",
        Punctuation = true,
        Capitalization = true,
    };

    var successStore = await CreateStoreAsync(root, "retry-success");
    var successAudio = Path.Combine(root, "retry-success.wav");
    await File.WriteAllBytesAsync(successAudio, [1, 2, 3]);
    var oldRetryDate = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
    var successTarget = new Transcript
    {
        Text = "Transcription failed: original",
        TranscribedText = "old raw",
        PostProcessedText = "old processed",
        FailedReason = "original",
        Status = TranscriptStatus.Failed,
        AudioFilePath = successAudio,
        RetryCount = 2,
        LastRetryDate = oldRetryDate,
        Mode = "Old mode",
    };
    await successStore.History.AddAsync(successTarget);
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var successTranscriber = new FakeTranscriber(async (_, _, token) =>
    {
        entered.TrySetResult();
        await release.Task.WaitAsync(token);
        return PortableTranscriptionResult.Success("new words", "Retry provider");
    });
    var selectedMode = RetryMode("Explicit retry mode");
    var mutableVocabulary = new List<string> { "Ray" };
    using (var recorder = new FakeRecorder(successAudio))
    using (var devices = new FakeDevices())
    using (var workflow = new TranscriptionWorkflow(recorder, devices, successTranscriber, successStore.History))
    {
        var observed = new List<TranscriptionWorkflowState>();
        workflow.Changed += (_, _) => observed.Add(workflow.Snapshot.State);
        var retrying = workflow.RetryTranscriptAsync(successTarget.Id, new TranscriptionWorkflowRequest(
            Language: "en", SelectedMode: selectedMode, Vocabulary: mutableVocabulary));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var claimed = await successStore.History.GetAsync(successTarget.Id);
        Assert(workflow.Snapshot.State == TranscriptionWorkflowState.Retrying
            && claimed is { Status: TranscriptStatus.Processing, RetryCount: 3 }
            && claimed.LastRetryDate > oldRetryDate,
            "retry claim was not durable and observable before backend completion");
        var overlapping = await workflow.RetryTranscriptAsync(
            successTarget.Id, new TranscriptionWorkflowRequest(SelectedMode: RetryMode("Overlapping")));
        Assert(overlapping.Failure?.Code == PortableTranscriptionErrorCode.InvalidRequest
            && workflow.Snapshot.State == TranscriptionWorkflowState.Retrying
            && workflow.Snapshot.CanCancel,
            "overlapping retry corrupted the active retry state or disabled cancellation");
        selectedMode.Name = "mutated after start";
        mutableVocabulary.Add("late mutation");
        release.TrySetResult();
        var result = await retrying;
        var saved = await successStore.History.ListAsync();
        Assert(result.IsSuccess && saved.Count == 1 && saved[0].Id == successTarget.Id,
            "successful retry duplicated or replaced the transcript identity");
        Assert(saved[0].Status == TranscriptStatus.Completed
            && saved[0].Text == "new words"
            && saved[0].TranscribedText == "new words"
            && saved[0].FailedReason is null
            && saved[0].RetryCount == 3
            && saved[0].Mode == "Explicit retry mode"
            && saved[0].ModeId == selectedMode.Id,
            "successful retry did not finalize the original row with retry metadata");
        Assert(successTranscriber.LastRequest?.SelectedMode?.Name == "Explicit retry mode"
            && successTranscriber.LastRequest.Vocabulary?.SequenceEqual(["Ray"]) == true,
            "retry request did not snapshot mutable mode and vocabulary state");
        Assert(observed.Contains(TranscriptionWorkflowState.Retrying)
            && observed.Contains(TranscriptionWorkflowState.Completed),
            "retry workflow transitions were not observable");
    }

    var failureStore = await CreateStoreAsync(root, "retry-failure");
    var failureAudio = Path.Combine(root, "retry-failure.wav");
    await File.WriteAllBytesAsync(failureAudio, [1]);
    var failureTarget = new Transcript
    {
        Text = "Transcription failed: stale",
        FailedReason = "stale",
        Status = TranscriptStatus.Failed,
        AudioFilePath = failureAudio,
    };
    await failureStore.History.AddAsync(failureTarget);
    using (var recorder = new FakeRecorder(failureAudio))
    using (var devices = new FakeDevices())
    using (var workflow = new TranscriptionWorkflow(
        recorder, devices,
        new FakeTranscriber((_, _, _) => Task.FromResult(PortableTranscriptionResult.Failed(
            PortableTranscriptionErrorCode.TranscriptionFailed, "fresh backend failure"))),
        failureStore.History))
    {
        var result = await workflow.RetryTranscriptAsync(
            failureTarget.Id, new TranscriptionWorkflowRequest(SelectedMode: RetryMode()));
        var saved = await failureStore.History.GetAsync(failureTarget.Id);
        Assert(!result.IsSuccess && saved is
            { Status: TranscriptStatus.Failed, FailedReason: "fresh backend failure", RetryCount: 1 }
            && saved.Text == "Transcription failed: fresh backend failure"
            && File.Exists(failureAudio),
            "failed retry did not replace stale failure details while retaining retry audio");
    }
    var historyRetryEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var historyRetryRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var historyViewModel = new HistoryViewModel(
        failureStore.History,
        retry: async (_, token) =>
        {
            historyRetryEntered.TrySetResult();
            await historyRetryRelease.Task.WaitAsync(token);
            return PortableTranscriptionResult.Failed(
                PortableTranscriptionErrorCode.Cancelled, "Transcription was cancelled.");
        });
    await historyViewModel.RefreshAsync();
    var historyRetry = historyViewModel.RetryAsync();
    await historyRetryEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Assert(historyViewModel.IsRetrying && !historyViewModel.CanRetry,
        "history view model did not expose and command-gate its in-flight retry");
    historyRetryRelease.TrySetResult();
    await historyRetry;
    Assert(!historyViewModel.IsRetrying
        && historyViewModel.Selected?.Id == failureTarget.Id
        && historyViewModel.Status.ErrorCode == "history.retry_cancelled",
        "history view model did not refresh the same row after retry cancellation");

    var cancellationStore = await CreateStoreAsync(root, "retry-cancellation");
    var cancellationAudio = Path.Combine(root, "retry-cancellation.wav");
    await File.WriteAllBytesAsync(cancellationAudio, [1]);
    var cancellationTarget = new Transcript
    {
        Text = "Transcription failed: preserve me",
        TranscribedText = "preserved raw",
        PostProcessedText = "preserved processed",
        FailedReason = "preserve me",
        TranscriptionProvider = "Old provider",
        PostProcessingProvider = "Old post provider",
        Status = TranscriptStatus.Failed,
        AudioFilePath = cancellationAudio,
    };
    await cancellationStore.History.AddAsync(cancellationTarget);
    var cancellationEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using (var recorder = new FakeRecorder(cancellationAudio))
    using (var devices = new FakeDevices())
    using (var workflow = new TranscriptionWorkflow(
        recorder, devices,
        new FakeTranscriber(async (_, _, token) =>
        {
            cancellationEntered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return PortableTranscriptionResult.Success("unreachable", "provider");
        }),
        cancellationStore.History))
    {
        var retrying = workflow.RetryTranscriptAsync(
            cancellationTarget.Id, new TranscriptionWorkflowRequest(SelectedMode: RetryMode()));
        await cancellationEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await workflow.CancelAsync();
        var result = await retrying;
        var saved = await cancellationStore.History.GetAsync(cancellationTarget.Id);
        Assert(result.Failure?.Code == PortableTranscriptionErrorCode.Cancelled
            && saved is { Status: TranscriptStatus.Failed, RetryCount: 1, FailedReason: "preserve me" }
            && saved.Text == cancellationTarget.Text
            && saved.TranscribedText == cancellationTarget.TranscribedText
            && saved.PostProcessedText == cancellationTarget.PostProcessedText
            && saved.TranscriptionProvider == cancellationTarget.TranscriptionProvider
            && saved.PostProcessingProvider == cancellationTarget.PostProcessingProvider
            && saved.LastRetryDate is not null
            && File.Exists(cancellationAudio),
            "cancelled retry did not restore the original failed row and retain its audio");
    }

    var eligibilityStore = await CreateStoreAsync(root, "retry-eligibility");
    var eligibilityAudio = Path.Combine(root, "retry-eligibility.wav");
    await File.WriteAllBytesAsync(eligibilityAudio, [1]);
    var completed = new Transcript
    {
        Text = "complete", Status = TranscriptStatus.Completed, AudioFilePath = eligibilityAudio,
    };
    var missing = new Transcript
    {
        Text = "failed", FailedReason = "failed", Status = TranscriptStatus.Failed,
        AudioFilePath = Path.Combine(root, "missing-retry.wav"),
    };
    var linkedPath = Path.Combine(root, "retry-linked.wav");
    File.CreateSymbolicLink(linkedPath, eligibilityAudio);
    var linked = new Transcript
    {
        Text = "failed", FailedReason = "failed", Status = TranscriptStatus.Failed, AudioFilePath = linkedPath,
    };
    await eligibilityStore.History.AddAsync(completed);
    await eligibilityStore.History.AddAsync(missing);
    await eligibilityStore.History.AddAsync(linked);
    var eligibilityTranscriber = new FakeTranscriber((_, _, _) => Task.FromResult(
        PortableTranscriptionResult.Success("must not run", "provider")));
    using (var recorder = new FakeRecorder(eligibilityAudio))
    using (var devices = new FakeDevices())
    using (var workflow = new TranscriptionWorkflow(recorder, devices, eligibilityTranscriber, eligibilityStore.History))
    {
        var noMode = await workflow.RetryTranscriptAsync(missing.Id, new TranscriptionWorkflowRequest());
        var completedResult = await workflow.RetryTranscriptAsync(
            completed.Id, new TranscriptionWorkflowRequest(SelectedMode: RetryMode()));
        var missingResult = await workflow.RetryTranscriptAsync(
            missing.Id, new TranscriptionWorkflowRequest(SelectedMode: RetryMode()));
        var linkedResult = await workflow.RetryTranscriptAsync(
            linked.Id, new TranscriptionWorkflowRequest(SelectedMode: RetryMode()));
        Assert(noMode.Failure?.Code == PortableTranscriptionErrorCode.InvalidRequest
            && completedResult.Failure?.Code == PortableTranscriptionErrorCode.InvalidRequest
            && missingResult.Failure?.Code == PortableTranscriptionErrorCode.InvalidRequest
            && linkedResult.Failure?.Code == PortableTranscriptionErrorCode.InvalidRequest
            && eligibilityTranscriber.CallCount == 0,
            "retry eligibility allowed a missing mode, non-failed row, missing file, or symlink");
        Assert((await eligibilityStore.History.GetAsync(missing.Id))?.RetryCount == 0
            && (await eligibilityStore.History.GetAsync(linked.Id))?.RetryCount == 0,
            "rejected retry changed retry metadata");
    }

    var claimStore = await CreateStoreAsync(root, "retry-claim");
    var claim = new Transcript
    {
        Text = "failed", FailedReason = "failed", Status = TranscriptStatus.Failed,
        AudioFilePath = eligibilityAudio,
    };
    await claimStore.History.AddAsync(claim);
    var timestamp = DateTime.UtcNow;
    var firstClaim = await claimStore.History.TryBeginRetryAsync(claim.Id, timestamp);
    var secondClaim = await claimStore.History.TryBeginRetryAsync(claim.Id, timestamp.AddSeconds(1));
    Assert(firstClaim.IsStarted && firstClaim.Transcript is { Status: TranscriptStatus.Processing, RetryCount: 1 }
        && secondClaim.Status == HistoryRetryStartStatus.NotFailed,
        "retry repository allowed a second claim on an in-progress retry");
    Assert(await claimStore.History.FailOrphanedProcessingAsync() == 1,
        "startup recovery did not detect an interrupted retry claim");
    var recoveredClaim = await claimStore.History.GetAsync(claim.Id);
    Assert(recoveredClaim is { Status: TranscriptStatus.Failed, FailedReason: "failed", Text: "failed", RetryCount: 1 },
        "startup recovery did not restore an interrupted retry's original failure details");
}

/// <summary>
/// A stand-in for the Cloud Model ComboBox itself — ModeEditorWindow.axaml:147-148, where
/// ItemsSource binds to <c>CloudModels</c> and SelectedItem two-way to
/// <c>CloudTranscriptionModel</c>. The harness already re-reads <c>CloudModels</c> on every
/// notification; that is only half of the control, and the half that cannot see a blank combo.
///
/// Three behaviours, every one of them MEASURED against a real Avalonia 12.1.1 ComboBox driven
/// headlessly by the real ModesViewModel, not inferred from the source:
///
/// 1. Swapping ItemsSource for a DIFFERENT INSTANCE re-resolves the selection against the new
///    source. An item the new list still holds survives; one it does not is cleared. The file's own
///    <c>LocalModels</c> comment records the same observation from the Linux app.
/// 2. A cleared selection is written back through the two-way binding as null, which the
///    <c>CloudTranscriptionModel</c> proxy refuses — it must, or the hidden On-device combo would
///    wipe the shared model field. The binding then RE-READS the property and records what it finds
///    as the value it has already delivered to the control.
/// 3. The binding deduplicates: a notification carrying the value it last recorded never reaches
///    the control. This is what makes the blank permanent rather than transient, and it is why
///    raising the notification twice does not help.
///
/// Together these say the list must be published while the field still holds the OUTGOING id. See
/// <c>ModesViewModel.NormalizeCloudModel</c>.
/// </summary>
file sealed class BoundCloudModelCombo
{
    private readonly ModesViewModel _modes;
    private IReadOnlyList<string> _itemsSource;
    private string? _bindingValue;

    public BoundCloudModelCombo(ModesViewModel modes)
    {
        _modes = modes;
        _itemsSource = modes.CloudModels;
        _bindingValue = modes.CloudTranscriptionModel;
        SelectedItem = IsListed(_bindingValue) ? _bindingValue : null;
        modes.PropertyChanged += OnPropertyChanged;
    }

    /// <summary>What the closed combo draws. Null is the blank box the field run photographed.</summary>
    public string? SelectedItem { get; private set; }

    public IReadOnlyList<string> ItemsSource => _itemsSource;

    public void Detach() => _modes.PropertyChanged -= OnPropertyChanged;

    private bool IsListed(string? value)
        => value is { Length: > 0 } && _itemsSource.Contains(value, StringComparer.Ordinal);

    private void OnPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (string.Equals(args.PropertyName, nameof(ModesViewModel.CloudModels), StringComparison.Ordinal))
        {
            var list = _modes.CloudModels;
            if (ReferenceEquals(list, _itemsSource)) return;
            _itemsSource = list;
            if (SelectedItem is null || IsListed(SelectedItem)) return;
            SelectedItem = null;
            _modes.CloudTranscriptionModel = null;
            _bindingValue = _modes.CloudTranscriptionModel;
            return;
        }
        if (!string.Equals(args.PropertyName, nameof(ModesViewModel.CloudTranscriptionModel), StringComparison.Ordinal)) return;
        var value = _modes.CloudTranscriptionModel;
        if (string.Equals(value, _bindingValue, StringComparison.Ordinal)) return;
        _bindingValue = value;
        SelectedItem = IsListed(value) ? value : null;
    }
}

// A minimal UI thread: one queue, pumped by the thread that calls Run, like Avalonia's dispatcher.
internal sealed class SingleThreadUiContext : SynchronizationContext
{
    private readonly System.Collections.Concurrent.BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = new();

    public override void Post(SendOrPostCallback d, object? state) => _queue.Add((d, state));

    public void Run(Func<Task> body)
    {
        var previous = Current;
        SetSynchronizationContext(this);
        try
        {
            var task = body();
            task.ContinueWith(_ => _queue.CompleteAdding(), TaskScheduler.Default);
            foreach (var (callback, state) in _queue.GetConsumingEnumerable()) callback(state);
            task.GetAwaiter().GetResult();
        }
        finally { SetSynchronizationContext(previous); }
    }
}

/// <summary>
/// Issue #2663: holds the first armed read of the Modes table open until a second one has run, or
/// until <paramref name="hold"/> passes. Only reads count: the deletes and default-flag updates
/// SaveChanges sends go through untouched.
/// </summary>
file sealed class ModeReadOverlapInterceptor(TimeSpan hold) : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
{
    private readonly TaskCompletionSource _secondRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _firstReadHeld = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _reads;
    /// <summary>Completes when the first armed read is being held (issue #2748: lets a test choose which operation goes first).</summary>
    public Task FirstReadHeld => _firstReadHeld.Task;
    public volatile bool Armed;
    public int Reads => Volatile.Read(ref _reads);

    // Disposing runs after the reader is closed, so the held read keeps no SQLite lock of its own:
    // whatever the second delete waits on is the code under test, not this hook.
    public override Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult DataReaderDisposing(
        System.Data.Common.DbCommand command,
        Microsoft.EntityFrameworkCore.Diagnostics.DataReaderDisposingEventData eventData,
        Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult result)
    {
        var text = command.CommandText.TrimStart();
        if (Armed && text.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase) && text.Contains("FROM \"Modes\"", StringComparison.Ordinal))
        {
            if (Interlocked.Increment(ref _reads) == 1)
            {
                _firstReadHeld.TrySetResult();
                _secondRead.Task.Wait(hold);
            }
            else
                _secondRead.TrySetResult();
        }
        return result;
    }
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
        if (FailWrites)
            return PlatformResult.Failure("test.write_failed", "The simulated private write failed.");
        _files[path] = contents.ToArray();
        return PlatformResult.Success();
    }

    public PlatformResult WriteAllTextAtomically(string path, string contents)
        => WriteAllBytesAtomically(path, Encoding.UTF8.GetBytes(contents));

    public PlatformResult<byte[]?> ReadAllBytes(string path)
        => PlatformResult<byte[]?>.Success(_files.TryGetValue(path, out var value) ? value.ToArray() : null);

    public PlatformResult<string?> ReadAllText(string path)
        => PlatformResult<string?>.Success(
            _files.TryGetValue(path, out var value) ? Encoding.UTF8.GetString(value) : null);

    public PlatformResult Delete(string path)
    {
        _files.Remove(path);
        return PlatformResult.Success();
    }

    public PlatformResult<bool> IsRestrictedToCurrentUser(string path)
        => PlatformResult<bool>.Success(_files.ContainsKey(path));
}

file sealed class AcceptPrivateFileService : IPrivateFileService
{
    public PlatformResult WriteAllBytesAtomically(string path, ReadOnlySpan<byte> contents) => PlatformResult.Success();
    public PlatformResult WriteAllTextAtomically(string path, string contents) => PlatformResult.Success();
    public PlatformResult<byte[]?> ReadAllBytes(string path) => PlatformResult<byte[]?>.Success(null);
    public PlatformResult<string?> ReadAllText(string path) => PlatformResult<string?>.Success(null);
    public PlatformResult Delete(string path) { if (File.Exists(path)) File.Delete(path); return PlatformResult.Success(); }
    public PlatformResult<bool> IsRestrictedToCurrentUser(string path) => PlatformResult<bool>.Success(File.Exists(path));
}

file sealed class MovingPaths(string root) : IAppPaths
{
    public string DataDirectory => root;
    public string ConfigDirectory => root;
    public string CacheDirectory => root;
    public string StateDirectory => root;
    public string LogsDirectory => root;
    public string ModelsDirectory => root;
    public string RecordingsDirectory { get; set; } = Path.Combine(root, "recordings");
    public string RuntimeDirectory => root;
    public string TemporaryDirectory => root;
}

file sealed class FakeAudioNormalizer(Action? during = null) : IAudioNormalizationService
{
    public int Calls { get; private set; }

    public async Task<PlatformResult<string>> NormalizeAsync(
        string sourcePath,
        string destinationDirectory,
        IProgress<AudioNormalizationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        Calls++;
        during?.Invoke();
        Directory.CreateDirectory(destinationDirectory);
        var destination = Path.Combine(destinationDirectory, $"import-{Guid.NewGuid():N}.wav");
        await File.WriteAllBytesAsync(destination, new byte[48], cancellationToken);
        progress?.Report(new AudioNormalizationProgress("complete", 3, 3, 1));
        return PlatformResult<string>.Success(destination);
    }
}

file sealed class BlockingAudioNormalizer : IAudioNormalizationService
{
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task<PlatformResult<string>> NormalizeAsync(
        string sourcePath,
        string destinationDirectory,
        IProgress<AudioNormalizationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        progress?.Report(new AudioNormalizationProgress("staging", 1, 3, 0.03));
        Started.TrySetResult();
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        throw new InvalidOperationException("unreachable");
    }
}

file sealed class EscapingAudioNormalizer(string path) : IAudioNormalizationService
{
    public Task<PlatformResult<string>> NormalizeAsync(
        string sourcePath,
        string destinationDirectory,
        IProgress<AudioNormalizationProgress>? progress = null,
        CancellationToken cancellationToken = default)
        => Task.FromResult(PlatformResult<string>.Success(path));
}

file sealed class MemoryCredentialStore : ICredentialStore
{
    private readonly Dictionary<(string Resource, string Account), byte[]> _values = [];
    public PlatformResult<byte[]?> Read(string resource, string account) => PlatformResult<byte[]?>.Success(
        _values.TryGetValue((resource, account), out var value) ? value.ToArray() : null);
    public PlatformResult Write(string resource, string account, ReadOnlySpan<byte> value)
    { _values[(resource, account)] = value.ToArray(); return PlatformResult.Success(); }
    public PlatformResult Delete(string resource, string account)
    { _values.Remove((resource, account)); return PlatformResult.Success(); }
    public bool HasAccount(string account) => _values.ContainsKey(("HyperWhisper", account));
}

/// <summary>Fails every read, as a transient keyring error would; writes and deletes reach <c>inner</c>.</summary>
file sealed class FailReadCredentialStore(ICredentialStore inner, bool throws) : ICredentialStore
{
    public PlatformResult<byte[]?> Read(string resource, string account) => throws
        ? throw new InvalidOperationException("simulated keyring exception")
        : PlatformResult<byte[]?>.Failure("credentials.read_failed", "simulated secure store read failure");
    public PlatformResult Write(string resource, string account, ReadOnlySpan<byte> value) => inner.Write(resource, account, value);
    public PlatformResult Delete(string resource, string account) => inner.Delete(resource, account);
}

file sealed class FailWriteCredentialStore : ICredentialStore
{
    public PlatformResult<byte[]?> Read(string resource, string account) => PlatformResult<byte[]?>.Success(null);
    public PlatformResult Write(string resource, string account, ReadOnlySpan<byte> value) =>
        PlatformResult.Failure("credentials.write_failed", "simulated secure store failure");
    public PlatformResult Delete(string resource, string account) => PlatformResult.Success();
}

file sealed class StaticDeviceIdentity : IDeviceIdentityProvider
{
    public PlatformResult<DeviceIdentity> GetDeviceIdentity() => PlatformResult<DeviceIdentity>.Success(
        new DeviceIdentity("privacy-preserving-device-id", DeviceIdentitySource.StoredFallback));
}

file sealed class FailingDeviceIdentity : IDeviceIdentityProvider
{
    public PlatformResult<DeviceIdentity> GetDeviceIdentity() =>
        PlatformResult<DeviceIdentity>.Failure("device.identity_unavailable", "simulated device identity failure");
}

/// <summary>The validate endpoint's real rejection for an unknown key (HTTP 400, not_entitled).</summary>
file sealed class RejectingCloudAccountHttpHandler : HttpMessageHandler
{
    public bool Gate { get; init; }
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        Started.TrySetResult();
        if (Gate) await Release.Task.WaitAsync(cancellationToken);
        return new HttpResponseMessage(System.Net.HttpStatusCode.BadRequest)
        {
            Content = new StringContent(
                "{\"valid\":false,\"error\":\"License key not found\",\"reason\":\"not_entitled\"}",
                Encoding.UTF8,
                "application/json"),
        };
    }
}

file sealed class CloudAccountHttpHandler : HttpMessageHandler
{
    public string? ValidateDeviceName { get; private set; }
    public string? ValidateLicenseKey { get; private set; }
    public int ValidateCalls { get; private set; }
    public int UsageCalls { get; private set; }
    public string UsageBody { get; set; } =
        "{\"credits_remaining\":42.5,\"minutes_remaining\":7,\"credits_per_minute\":5.5,\"is_licensed\":true,\"is_anonymous\":false}";

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var path = request.RequestUri?.AbsolutePath;
        if (path == "/api/license/validate")
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            ValidateDeviceName = body.RootElement.GetProperty("device_name").GetString();
            ValidateLicenseKey = body.RootElement.GetProperty("license_key").GetString();
            ValidateCalls++;
            return Json("{\"valid\":true,\"customer_id\":\"customer-1\",\"customer_email\":\"ray@example.test\",\"expires_at\":\"2030-01-02T03:04:05Z\"}");
        }
        if (path == "/usage")
        {
            UsageCalls++;
            return Json(UsageBody);
        }
        if (path == "/api/license/deactivate")
            return Json("{\"success\":true}");
        return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
    }

    private static HttpResponseMessage Json(string body) => new(System.Net.HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };
}

file sealed class BlockingCloudAccountHttpHandler : HttpMessageHandler
{
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        Started.TrySetResult();
        await Release.Task.WaitAsync(cancellationToken);
        return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent("{\"valid\":true}", Encoding.UTF8, "application/json"),
        };
    }
}

file sealed class DelayedHttpHandler : HttpMessageHandler
{
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Started.TrySetResult();
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        throw new InvalidOperationException("unreachable");
    }
}

file sealed class SwitchableDevices : IAudioInputDeviceService
{
    public event EventHandler? DevicesChanged { add { } remove { } }
    public IReadOnlyList<AudioInputDevice> Available { get; set; } = [];
    public PlatformResult<IReadOnlyList<AudioInputDevice>> GetAvailableDevices() =>
        PlatformResult<IReadOnlyList<AudioInputDevice>>.Success(Available);
    public void Dispose() { }
}

file sealed class FixedCloud(CloudTranscriptionResult answer) : IBatchCloudTranscriptionClient
{
    public Task<CloudTranscriptionResult> TranscribeAsync(
        CloudTranscriptionRequest request, CancellationToken cancellationToken = default) => Task.FromResult(answer);
}

file sealed class LanguageRecordingCloud : IBatchCloudTranscriptionClient
{
    public CloudTranscriptionRequest? LastRequest { get; private set; }
    public Task<CloudTranscriptionResult> TranscribeAsync(CloudTranscriptionRequest request, CancellationToken cancellationToken = default)
    {
        LastRequest = request;
        return Task.FromResult(CloudTranscriptionResult.Success(new("cloud words", null, null, "upstream"), 1));
    }
}

file sealed class FakeDevices : IAudioInputDeviceService
{
    public event EventHandler? DevicesChanged { add { } remove { } }
    public PlatformResult<IReadOnlyList<AudioInputDevice>> GetAvailableDevices() =>
        PlatformResult<IReadOnlyList<AudioInputDevice>>.Success([new AudioInputDevice("test", "Test microphone", true)]);
    public void Dispose() { }
}

file sealed class FakeRecorder(string outputPath) : IAudioRecorder
{
    public event EventHandler<float>? AudioLevelChanged { add { } remove { } }
    public bool IsRecording { get; private set; }
    public TimeSpan Duration => TimeSpan.FromSeconds(1.5);
    public bool BlockStop { get; init; }
    public int StopCount { get; private set; }
    public TaskCompletionSource StopEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public ManualResetEventSlim ReleaseStop { get; } = new(initialState: false);
    public PlatformResult Start(AudioRecordingOptions options)
    {
        IsRecording = true;
        return PlatformResult.Success();
    }
    public PlatformResult<string> Stop()
    {
        StopCount++;
        StopEntered.TrySetResult();
        if (BlockStop) ReleaseStop.Wait(TimeSpan.FromSeconds(5));
        IsRecording = false;
        return PlatformResult<string>.Success(outputPath);
    }
    public void Dispose()
    {
        ReleaseStop.Set();
        ReleaseStop.Dispose();
    }
}

file sealed class FakeTranscriber(
    Func<string, string?, CancellationToken, Task<PortableTranscriptionResult>> transcribe) : IRecordedAudioTranscriber
{
    public TranscriptionWorkflowRequest? LastRequest { get; private set; }
    public int CallCount { get; private set; }
    public TranscriptionBackendCapability Capability { get; } = new(true, "Test Whisper");
    public Task<PortableTranscriptionResult> TranscribeAsync(
        string audioPath,
        TranscriptionWorkflowRequest request,
        CancellationToken cancellationToken = default)
    {
        CallCount++;
        LastRequest = request;
        return transcribe(audioPath, request.Language, cancellationToken);
    }
    public Task<PortableTranscriptionResult> TranscribeAsync(string audioPath, string? language, CancellationToken cancellationToken = default) =>
        transcribe(audioPath, language, cancellationToken);
}

file sealed class FakePostProcessor(
    Func<string, Mode, CancellationToken, Task<PortablePostProcessingResult>> process) : ITranscriptionPostProcessor
{
    public int CallCount { get; private set; }
    public Task<PortablePostProcessingResult> ProcessAsync(
        string transcript,
        Mode mode,
        CancellationToken cancellationToken = default)
    {
        CallCount++;
        return process(transcript, mode, cancellationToken);
    }
}

file sealed class FalseDeleteHistoryStore(HistoryRepository inner) : ITranscriptionHistoryStore
{
    public Task<Transcript?> GetAsync(Guid id, CancellationToken cancellationToken = default) =>
        inner.GetAsync(id, cancellationToken);
    public Task AddAsync(Transcript transcript, CancellationToken cancellationToken = default) =>
        inner.AddAsync(transcript, cancellationToken);
    public Task<bool> UpdateAsync(Transcript transcript, CancellationToken cancellationToken = default) =>
        inner.UpdateAsync(transcript, cancellationToken);
    public Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);
}

file sealed class FakeTextInjection(TextInjectionOutcome outcome = TextInjectionOutcome.Pasted) : ITextInjectionService
{
    public string? LastText { get; private set; }
    public string? LastCopiedText { get; private set; }
    public int CallCount { get; private set; }
    public int CopyCallCount { get; private set; }
    public bool IsCapturedTargetAvailable => true;
    public void CaptureTarget() { }
    public void StartSession() { }
    public void EndSession() { }
    public void CancelPendingClipboardRestore() { }
    public void ScheduleClipboardRestore(TimeSpan delay) { }
    public ValueTask<PlatformResult> RestoreClipboardImmediatelyAsync(
        CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(PlatformResult.Success());
    public ValueTask<PlatformResult> CopyToClipboardAsync(
        string text,
        CancellationToken cancellationToken = default)
    {
        LastCopiedText = text;
        CopyCallCount++;
        return ValueTask.FromResult(PlatformResult.Success());
    }
    public ValueTask<TextInjectionOutcome> InjectTranscriptAsync(
        string text,
        CancellationToken cancellationToken = default)
    {
        LastText = text;
        CallCount++;
        return ValueTask.FromResult(outcome);
    }
    public void Dispose() { }
}

file sealed class FakeHistoryPlayback : IAudioPlaybackService
{
    public event EventHandler? PlaybackEnded;
    public event EventHandler<TimeSpan>? PositionChanged;
    public event EventHandler<TimeSpan>? DurationReady;
    public event EventHandler<PlatformError>? PlaybackFailed;
    public bool IsPlaying { get; private set; }
    public bool IsLoaded => LoadedFilePath is not null;
    public TimeSpan TotalDuration { get; private set; } = TimeSpan.FromSeconds(8);
    public string? LoadedFilePath { get; private set; }
    public TimeSpan LastSeek { get; private set; }
    public bool RefuseLoad { get; set; }
    public PlatformResult Load(string audioPath)
    {
        if (RefuseLoad) return PlatformResult.Failure("playback.failed", "Playback failed");
        LoadedFilePath = audioPath;
        DurationReady?.Invoke(this, TotalDuration);
        return PlatformResult.Success();
    }
    public void Play() => IsPlaying = true;
    public void Pause() => IsPlaying = false;
    public void Stop() => IsPlaying = false;
    public void Seek(TimeSpan position) => LastSeek = position;
    public void ReportPosition(TimeSpan position) => PositionChanged?.Invoke(this, position);
    public void EndNaturally() { IsPlaying = false; PlaybackEnded?.Invoke(this, EventArgs.Empty); }
    public void Fail() => PlaybackFailed?.Invoke(this, new PlatformError("playback.failed", "Playback failed"));
    public void Dispose() { }
}

sealed class FailingVoiceActivityDetector(int failAfter) : IVoiceActivityDetector
{
    private int _calls;

    public ValueTask<PlatformResult<bool>> ContainsSpeechAsync(ReadOnlyMemory<float> mono16KhzPcm, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(++_calls > failAfter
            ? PlatformResult<bool>.Failure("vad.test_failure", "The test detector failed.")
            : PlatformResult<bool>.Success(true));
}
