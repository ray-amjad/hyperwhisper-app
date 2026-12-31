using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using HyperWhisper.Data.Entities;
using HyperWhisper.Models;
using HyperWhisper.SharedCore;

namespace HyperWhisper.Services;

/// <summary>
/// SETTINGS SERVICE
///
/// Persists user preferences to a JSON file in %LOCALAPPDATA%\HyperWhisper\settings.json.
/// This keeps settings alongside the logs folder for easy backup and portability.
///
/// STORED SETTINGS:
/// - LastSelectedModel: The model file name that was last selected
/// - LastSelectedMicrophone: The saved microphone (a WaveIn device NAME); null follows the Windows default
///
/// FILE FORMAT:
/// {
///   "lastSelectedModel": "ggml-base.bin",
///   "lastSelectedMicrophone": "device-guid"
/// }
///
/// THREAD SAFETY:
/// - Property setters are intended to be used from the UI thread (the normal usage
///   pattern), but file I/O in Load/Save is guarded by an instance lock (_ioLock) so
///   that background writers (e.g. BackupService.Import, which runs on a Task and
///   triggers Save() via property setters) cannot tear settings.json with the UI thread.
/// - Setters mutate the in-memory <see cref="_settings"/> object graph (which Save()
///   then serializes). That field mutation is NOT guarded by _ioLock, so callers that
///   are not on the UI thread must funnel their setter batch through
///   <see cref="ApplyImport"/>, which marshals the whole batch onto the UI thread. This
///   keeps every _settings mutation single-threaded relative to normal UI usage (so
///   Save()'s serialization never reads a half-mutated object graph) and keeps the
///   UI-affine SettingsChanged handlers (e.g. global-shortcut re-registration) on the
///   UI thread. NotifySettingsChanged() additionally marshals to the UI thread
///   defensively so a stray off-thread setter cannot fire UI-affine handlers off-thread.
///
/// DURABILITY:
/// - Save() writes atomically (temp file + rename) so a crash/force-kill mid-write
///   never leaves a truncated settings.json. Load() falls back to the .bak left by the
///   previous atomic save before resetting to defaults.
///
/// CANONICAL DOCUMENT (Rust-unification piece 5):
/// - settings.json stays the SettingsData file it always was, written on every Save(),
///   so rolling back to an older build finds every setting. After it, Save() writes
///   settings.v2.json: the canonical document the shared core builds from that same
///   text (canonical keys, every other key kept raw, a fingerprint of settings.json).
/// - Load() hands the text of settings.v2.json, settings.json and settings.json.bak to
///   the core, which decides what to read: the document while settings.json is still
///   the one written with it; otherwise settings.json (first launch of this build, or
///   an older build changed it since), then the .bak, then the readable members of a
///   damaged settings.json. SettingsData is filled from the native JSON it returns.
///   Neither file is ever deleted.
/// </summary>
public partial class SettingsService
{
    // =========================================================================
    // CONSTANTS
    // =========================================================================

    private const int LatestSettingsVersion = 3;

    private static readonly string SettingsFolder = AppPaths.AppDataRoot;

    private static readonly string SettingsFilePath = Path.Combine(SettingsFolder, "settings.json");

    // Previous-good copy written by File.Replace during an atomic Save(); Load() falls
    // back to this if the live settings.json is corrupt (e.g. torn by a crash mid-write).
    private static readonly string BackupFilePath = SettingsFilePath + ".bak";

    // The canonical settings document written next to settings.json (piece 5).
    private static readonly string CanonicalFilePath = SettingsDocumentSession.CanonicalPathFor(SettingsFilePath);

    // SettingsData is typed: a key it has no property for is dropped when it is read,
    // so the document carries such keys forward from the previous one.
    private readonly SettingsDocumentSession _document = new(PortableSettingPlatform.Windows, carryUnknown: true);

    // =========================================================================
    // SINGLETON INSTANCE
    // =========================================================================

    private static SettingsService? _instance;
    private static readonly object _lock = new();

    /// <summary>
    /// Gets the singleton instance of SettingsService.
    /// Thread-safe lazy initialization.
    /// </summary>
    public static SettingsService Instance
    {
        get
        {
            if (_instance == null)
            {
                lock (_lock)
                {
                    _instance ??= new SettingsService();
                }
            }
            return _instance;
        }
    }

    // =========================================================================
    // SETTINGS DATA
    // =========================================================================

    /// <summary>
    /// The internal settings data structure.
    /// Properties here are serialized to/from JSON.
    /// </summary>
    private class SettingsData
    {
        public int Version { get; set; } = 1;
        public string? LastSelectedModel { get; set; }
        public string? ModelLibraryLanguageFilter { get; set; }
        public bool UnloadIdleModels { get; set; }
        public string? LastSelectedMicrophone { get; set; }
        public Guid? SelectedModeId { get; set; }
        /// <summary>The main window's last page, by name. Not in the backup: it is about this PC.</summary>
        public string? LastPage { get; set; }
        public string? ToggleShortcut { get; set; }
        public string? CancelShortcut { get; set; }
        public string? ChangeModeShortcut { get; set; }
        public PushToTalkSettings? PushToTalk { get; set; }
        public string? RecordingsFolder { get; set; }
        public bool? StoreAsM4A { get; set; }
        public bool? KeepAudioFiles { get; set; }
        public bool? UserChoseAlternateStorage { get; set; }

        // General settings
        public bool? AutoPasteEnabled { get; set; }
        public bool? LaunchMinimized { get; set; }
        public bool? ShowRecordingWindow { get; set; }
        public bool? MinimizeToTray { get; set; }

        // Output settings
        public bool? RemoveFillerWords { get; set; }
        public bool? AutocapitalizeInsert { get; set; }

        // Clipboard restoration settings
        public bool? RestoreClipboardAfterPaste { get; set; }
        public double? ClipboardRestoreDelaySeconds { get; set; }
        public bool? HideFromClipboardHistory { get; set; }

        // Appearance settings
        public int? ThemeMode { get; set; }

        // Logging & Updates settings
        public bool? EnableErrorLogging { get; set; }
        public bool? ShareAnonymousSpeedData { get; set; }
        public bool? CheckForUpdatesAutomatically { get; set; }

        // Auto-delete settings
        public bool? AutoDeleteEnabled { get; set; }
        // Always the time in whole days, so an older version keeps to it.
        public int? AutoDeleteDaysOld { get; set; }
        // "minutes" or "hours" with its number. Null means days, in AutoDeleteDaysOld.
        public string? AutoDeleteTimeUnit { get; set; }
        public int? AutoDeleteValue { get; set; }

        // Auto-delete RESULT, not a preference: when the last cleanup sweep finished
        // and how many transcripts it removed. Persisted because the Storage page's
        // "last cleanup" line is a fact about the profile, not about this process.
        // Null means no sweep has ever run here. Deliberately NOT carried in the
        // universal backup: a restored backup must not claim a sweep ran on this
        // machine. Always stored in UTC; the page converts for display.
        public DateTime? AutoDeleteLastCleanupUtc { get; set; }
        public int? AutoDeleteLastCleanupDeleted { get; set; }

        // Sound settings
        public bool? EnableSoundEffects { get; set; }
        public bool? AutoIncreaseMicVolume { get; set; }
        public bool? KeepMicrophoneWarm { get; set; }
        public string? MediaControlMode { get; set; }
        // "Remove silence before transcription" (macOS enableVAD). Not in the universal backup:
        // neither the format nor the macOS backup carries it.
        public bool? EnableVAD { get; set; }

        // The streaming (live transcription) settings were removed with the
        // feature. SettingsData has no property for them, so they are dropped on
        // read; see RetiredStreamingKeys for how they leave the files.

        // Recording overlay position (screen ratios)
        public double? RecordingOverlayXRatio { get; set; }
        public double? RecordingOverlayYRatio { get; set; }

        // Getting Started checklist
        public string? GettingStartedCompletedSteps { get; set; }

        // First-run onboarding. NULLABLE IS LOAD-BEARING: null means "this install
        // never wrote it", which ApplyDefaults turns into true only when there was
        // no settings.json at all. Every pre-existing install defaults to false.
        public bool? OnboardingPending { get; set; }

        // Parakeet engine feature flag
        public bool? ParakeetEnabled { get; set; }

        // Custom OpenAI-compatible endpoints for post-processing
        public List<CustomPostProcessingEndpoint>? CustomEndpoints { get; set; }

        // Home stats bar — assumed typing speed used to compute "minutes saved"
        public int? TypingSpeedWPM { get; set; }

        // Recording safety cap, in SECONDS. Read through
        // MaxRecordingDurationSeconds, which clamps it to (0, 1 hour]. The name
        // has no unit suffix because it is also the universal backup key
        // (advanced.maxRecordingDuration) and the WINDOWS_ADVANCED_PAIRS native
        // name; the property is where the unit is stated.
        public int? MaxRecordingDuration { get; set; }

        // Local HTTP API (Settings → Local API)
        public bool? LocalApiServerEnabled { get; set; }
        public int? LocalApiServerPersistedPort { get; set; }

        // ---------------------------------------------------------------------
        // BACKUP ROUND-TRIP BOOKKEEPING — raw JSON, never interpreted
        //
        // Two fields, two shapes, two merge points. Collapsing them into one
        // would re-emit settings keys under platformExtensions, which is a schema
        // violation. Neither is a user preference and neither is shown anywhere.
        // ---------------------------------------------------------------------

        /// Settings keys the last imported backup carried that this build has no
        /// property for, as a MIRROR of the universal `settings` tree so every key
        /// keeps its section: {"textOutput":{"storeWordTimestamps":true}}.
        /// Merged back in UniversalBackupMapper.MapSettings.
        public string? BackupUnknownSettings { get; set; }

        /// The non-"windows" TOP-LEVEL platformExtensions slices of the last
        /// imported backup: {"macos":{...},"linux":{...}}. Merged back in
        /// UniversalBackupMapper.BuildPlatformExtensions.
        public string? BackupForeignPlatformExtensions { get; set; }

        /// Top-level backup keys this build has no property for (never
        /// `platformExtensions`, which has its own field above). Re-emitted at the
        /// `new UniversalBackup` site in BackupService.
        public string? BackupUnknownRootKeys { get; set; }
    }

    private SettingsData _settings;
    private bool _settingsFileExists;

    // Serializes file I/O in Load()/Save(). Distinct from the static singleton-init
    // _lock — BackupService.Import runs on a background Task and mutates settings
    // (each setter calls Save()) concurrently with the UI thread, so writes must be
    // guarded to avoid interleaved/torn writes to settings.json.
    private readonly object _ioLock = new();

    /// <summary>
    /// True if this is a fresh install (no settings file existed when the app started).
    /// Used to apply first-launch defaults like enabling startup registration.
    /// </summary>
    public bool IsFirstLaunch => !_settingsFileExists;

    public event EventHandler? SettingsChanged;

    // =========================================================================
    // CONSTRUCTOR
    // =========================================================================

    private SettingsService()
    {
        _settings = new SettingsData();
        Load();
        ApplyDefaults();
    }






    public bool UnloadIdleModels
    {
        get => _settings.UnloadIdleModels;
        set
        {
            if (_settings.UnloadIdleModels == value) return;
            _settings.UnloadIdleModels = value;
            Save();
            NotifySettingsChanged();
        }
    }

    // =========================================================================
    // AUTO-INCREASE MIC VOLUME
    // =========================================================================


    /// <summary>
    /// Whether to keep a low-overhead idle capture session open between recordings.
    /// This can reduce startup latency for Bluetooth and driver-heavy microphones.
    /// Default: false.
    /// </summary>
    public bool KeepMicrophoneWarm
    {
        get => _settings.KeepMicrophoneWarm ?? false;
        set
        {
            if ((_settings.KeepMicrophoneWarm ?? false) != value)
            {
                _settings.KeepMicrophoneWarm = value;
                Save();
                LoggingService.Debug($"SettingsService: KeepMicrophoneWarm set to: {value}");
                NotifySettingsChanged();
            }
        }
    }

    /// <summary>
    /// Controls how Windows output audio is handled during recording.
    /// Values: "off", "muteAudio" or "muffleAudio" (the macOS raw values). Default: off.
    /// </summary>
    public string MediaControlMode
    {
        get => NormalizeMediaControlMode(_settings.MediaControlMode);
        set
        {
            var normalized = NormalizeMediaControlMode(value);
            if (!NormalizeMediaControlMode(_settings.MediaControlMode).Equals(normalized, StringComparison.Ordinal))
            {
                _settings.MediaControlMode = normalized;
                Save();
                LoggingService.Debug($"SettingsService: MediaControlMode set to: {normalized}");
                NotifySettingsChanged();
            }
        }
    }


    // =========================================================================
    // RECORDING SAFETY CAP
    // =========================================================================

    /// <summary>
    /// How long one live recording may run, in SECONDS, before it is stopped and
    /// transcribed. Default 20 minutes, never more than 1 hour, never off
    /// (<see cref="RecordingDurationLimit"/>). Settings -> Storage -> "Max recording
    /// duration"; read once per recording, by <c>MainViewModel.StartRecordingAsync</c>.
    /// </summary>
    /// <remarks>
    /// Both the getter and the setter CLAMP, so a restored backup or a hand-edited
    /// settings.json cannot loosen or disable the runaway guard. The shared core applies
    /// the same ceiling on the import path (<c>universal_to_windows_settings</c>), where it
    /// additionally reads macOS's <c>0</c> ("no limit") and <c>300</c> (its old
    /// never-exposed default) as "unset" so neither silently rewrites the cap.
    /// </remarks>
    public int MaxRecordingDurationSeconds
    {
        get => RecordingDurationLimit.Clamp(_settings.MaxRecordingDuration ?? RecordingDurationLimit.DefaultSeconds);
        set
        {
            var clamped = RecordingDurationLimit.Clamp(value);
            if (MaxRecordingDurationSeconds != clamped)
            {
                _settings.MaxRecordingDuration = clamped;
                Save();
                LoggingService.Debug($"SettingsService: MaxRecordingDurationSeconds set to: {clamped}");
                NotifySettingsChanged();
            }
        }
    }

    // =========================================================================
    // BACKUP SNAPSHOT
    // =========================================================================

    /// <summary>
    /// A JSON snapshot of the settings that are promoted to the universal backup
    /// <c>settings</c> block, in this class's own NATIVE shape: flat, and
    /// PascalCase because that is how <c>settings.json</c> stores them
    /// (<see cref="Save"/> uses a plain <c>JsonSerializerOptions</c> with no
    /// naming policy — <c>UniversalBackupMapper.CamelCaseOptions</c> is a
    /// different serializer and does not apply here).
    /// </summary>
    /// <remarks>
    /// <para>
    /// ONE method serves BOTH directions. On export it is the input to the shared
    /// core's <c>windows_settings_to_universal</c>; on import it is the BASELINE
    /// the core's answer is deep-merged over, so a key the backup does not carry
    /// cannot clobber a live setting. <c>SettingsData</c> is private and every
    /// value here is read through its public property, so the defaults each
    /// property applies are already resolved.
    /// </para>
    /// <para>
    /// <b>This snapshot is deliberately NOT all of <c>SettingsData</c>, and must
    /// never become that.</b> <c>SettingsData</c> also holds
    /// <c>RecordingsFolder</c> (a real user filesystem path),
    /// <c>LastSelectedMicrophone</c> (a device name),
    /// <c>GettingStartedCompletedSteps</c> and <c>LocalApiServerPersistedPort</c>.
    /// A <c>.hwbackup.json</c> is a file users share. Add a key here only when it
    /// is a cross-platform setting that belongs in the universal block — the
    /// Windows-only settings that DO get exported travel through the curated
    /// <c>WindowsSettingsExtensions</c> list in
    /// <c>UniversalBackupMapper.BuildPlatformExtensions</c> instead.
    /// </para>
    /// <para>
    /// The three backup bookkeeping fields (<see cref="BackupUnknownSettings"/>,
    /// <see cref="BackupForeignPlatformExtensions"/>,
    /// <see cref="BackupUnknownRootKeys"/>) are NOT here either. They are raw
    /// preserved JSON, not settings; each has its own merge point, and putting
    /// them through the pairs tables would re-emit them at the wrong path.
    /// </para>
    /// </remarks>
    public string BuildBackupSettingsSnapshot()
    {
        var snapshot = new JsonObject
        {
            // general
            ["LaunchMinimized"] = LaunchMinimized,
            ["ShowRecordingWindow"] = ShowRecordingWindow,
            ["CheckForUpdatesAutomatically"] = CheckForUpdatesAutomatically,
            ["EnableErrorLogging"] = EnableErrorLogging,
            ["ShareAnonymousSpeedData"] = ShareAnonymousSpeedData,
            ["EnableSoundEffects"] = EnableSoundEffects,

            // textOutput
            ["AutoPasteEnabled"] = AutoPasteEnabled,
            ["RemoveFillerWords"] = RemoveFillerWords,
            ["RestoreClipboardAfterPaste"] = RestoreClipboardAfterPaste,
            ["HideFromClipboardHistory"] = HideFromClipboardHistory,
            ["ClipboardRestoreDelaySeconds"] = ClipboardRestoreDelaySeconds,
            ["AutocapitalizeInsert"] = AutocapitalizeInsert,

            // storage
            ["StoreAsM4A"] = StoreAsM4A,
            ["KeepAudioFiles"] = KeepAudioFiles,

            // streaming — none. The feature was removed, so a new backup carries
            // no streaming block and an old backup's block is ignored on import.

            // advanced
            ["TypingSpeedWPM"] = TypingSpeedWPM,
            // Seconds, already clamped to the 1-hour ceiling by the property.
            ["MaxRecordingDuration"] = MaxRecordingDurationSeconds,
        };

        return snapshot.ToJsonString();
    }

    // =========================================================================
    // PRIVATE METHODS
    // =========================================================================

    /// <summary>
    /// Loads settings from disk. If no file exists, uses defaults. The shared core
    /// decides which of settings.v2.json, settings.json and settings.json.bak to read
    /// (see the class remarks); this method does the I/O and fills SettingsData.
    /// </summary>
    private void Load()
    {
        lock (_ioLock)
        {
            try
            {
                // Until the core answers, any settings file on disk means an existing
                // install: a failure below must never bring first-launch defaults.
                _settingsFileExists = File.Exists(SettingsFilePath) || File.Exists(BackupFilePath) || File.Exists(CanonicalFilePath);

                // An existing settings.json that cannot be read is passed as "" so it is
                // treated as damaged, never as a fresh install.
                var legacyText = ReadSettingsText(SettingsFilePath, unreadableAs: string.Empty);
                var loaded = _document.Load(
                    ReadSettingsText(CanonicalFilePath, unreadableAs: null),
                    legacyText,
                    ReadSettingsText(BackupFilePath, unreadableAs: null));

                foreach (var issue in loaded.Issues)
                {
                    LoggingService.Warn($"SettingsService: {SentryService.RedactUserIdentifiers(issue.Key)} {SentryService.RedactUserIdentifiers(issue.Message)}");
                }

                // A .bak, a damaged settings.json or a document all mean this is not a
                // fresh install. ApplyDefaults() reads _settingsFileExists to pick
                // existing-user defaults (legacy recordings folder, StoreAsM4A=false),
                // which must never be replaced by first-launch ones.
                _settingsFileExists = _settingsFileExists || loaded.Source != PortableSettingsLoadSource.Fresh;
                _settings = loaded.NativeJson == null ? new SettingsData() : ReadSettingsData(loaded.NativeJson);

                LoggingService.Info($"SettingsService: Loaded settings ({loaded.Source}) from {SentryService.RedactUserIdentifiers(SettingsFolder)}");
                ApplyDefaults();
                LogRetiredStreamingKeys(loaded.NativeJson);

                // A damaged settings.json keeps its bytes next to it before anything
                // (the restore below, or a later Save()) replaces it.
                if (SettingsDocumentSession.ShouldKeepDamagedCopy(loaded, legacyText))
                {
                    KeepDamagedCopy(legacyText!);
                }

                if (loaded.RewriteLegacy)
                {
                    RestoreLegacyFile();
                }
                else if (loaded.CanonicalToWrite != null)
                {
                    WriteCanonical(loaded.CanonicalToWrite);
                }
            }
            catch (Exception ex)
            {
                // Nothing above should throw; if it does, keep whatever was read and the
                // defaults. Nothing is written here, so no file is lost.
                LoggingService.Warn($"SettingsService: Failed to load settings: {SentryService.RedactUserIdentifiers(ex.Message)}");
            }
        }
    }

    /// <summary>
    /// The settings.json keys of the removed streaming mode (live transcription).
    /// SettingsData has no property for them, so they are dropped the moment a file
    /// is read and nothing registers the streaming hotkey (Ctrl+Shift+Space by
    /// default) again. The next <see cref="Save"/> writes settings.json and
    /// settings.v2.json without them. Load deliberately does not save on its own:
    /// a first launch never rewrites settings.json (the rollback copy), as with
    /// the Deepgram model migration in <c>ApplyDefaults</c>.
    /// </summary>
    internal static readonly string[] RetiredStreamingKeys =
    [
        "StreamingShortcut",
        "StreamingEnabled",
        "StreamingProvider",
        "StreamingLanguage",
        "StreamingDeepgramModel",
        "StreamingCloudTier",
        "StreamingFastFormatting",
    ];

    /// <summary>
    /// The <see cref="RetiredStreamingKeys"/> present in <paramref name="nativeJson"/>
    /// (the native settings the shared core loaded), in that order. Empty for null,
    /// unreadable JSON or a file that holds none of them.
    /// </summary>
    internal static IReadOnlyList<string> RetiredStreamingKeysIn(string? nativeJson)
    {
        if (string.IsNullOrWhiteSpace(nativeJson))
            return [];

        try
        {
            return JsonNode.Parse(nativeJson) is JsonObject native
                ? RetiredStreamingKeys.Where(native.ContainsKey).ToList()
                : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static void LogRetiredStreamingKeys(string? nativeJson)
    {
        var retired = RetiredStreamingKeysIn(nativeJson);
        if (retired.Count > 0)
        {
            LoggingService.Info(
                $"SettingsService: Dropped the retired streaming settings ({string.Join(", ", retired)}); the next save removes them from disk");
        }
    }

    /// <summary>The file's text, null when it does not exist, <paramref name="unreadableAs"/> when it cannot be read.</summary>
    private static string? ReadSettingsText(string path, string? unreadableAs)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (Exception ex)
        {
            LoggingService.Warn($"SettingsService: Failed to read {SentryService.RedactUserIdentifiers(path)}: {SentryService.RedactUserIdentifiers(ex.Message)}");
            return unreadableAs;
        }
    }

    /// <summary>
    /// SettingsData from the core's native JSON. A property whose value SettingsData
    /// cannot read (a hand edit put text where a number belongs) is left at its default
    /// and logged, instead of losing every other setting with it.
    /// </summary>
    private static SettingsData ReadSettingsData(string nativeJson)
    {
        try
        {
            return JsonSerializer.Deserialize<SettingsData>(nativeJson) ?? new SettingsData();
        }
        catch (JsonException)
        {
            var readable = new JsonObject();
            if (JsonNode.Parse(nativeJson) is JsonObject all)
            {
                foreach (var (key, value) in all)
                {
                    if (Readable(new JsonObject { [key] = value?.DeepClone() }))
                    {
                        readable[key] = value?.DeepClone();
                        continue;
                    }

                    // A nested object (PushToTalk) keeps the members it can read: one bad
                    // member must not reset the push-to-talk mode with it.
                    if (value is JsonObject members)
                    {
                        var kept = new JsonObject();
                        foreach (var (member, memberValue) in members)
                        {
                            if (Readable(new JsonObject { [key] = new JsonObject { [member] = memberValue?.DeepClone() } }))
                            {
                                kept[member] = memberValue?.DeepClone();
                            }
                            else
                            {
                                LoggingService.Warn($"SettingsService: {key}.{member} holds a value this build cannot read; using its default");
                            }
                        }

                        if (Readable(new JsonObject { [key] = kept.DeepClone() }))
                        {
                            readable[key] = kept;
                            continue;
                        }
                    }

                    LoggingService.Warn($"SettingsService: {key} holds a value this build cannot read; using its default");
                }
            }

            return JsonSerializer.Deserialize<SettingsData>(readable.ToJsonString()) ?? new SettingsData();
        }

        static bool Readable(JsonObject probe)
        {
            try
            {
                JsonSerializer.Deserialize<SettingsData>(probe.ToJsonString());
                return true;
            }
            catch (JsonException)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// settings.json is missing or damaged and the settings came from elsewhere (the
    /// document, the .bak or the readable part of the damaged file). Rewrite it so an
    /// older build finds them, then the document. Not through TrySave(): File.Replace
    /// would move the damaged live file over the only good .bak (issue #2096). A
    /// failure is non-fatal: the settings are already in memory.
    /// </summary>
    private void RestoreLegacyFile()
    {
        try
        {
            string restoredJson = JsonSerializer.Serialize(
                _settings,
                new JsonSerializerOptions { WriteIndented = true });

            if (!Directory.Exists(SettingsFolder))
            {
                Directory.CreateDirectory(SettingsFolder);
            }

            string tmpPath = SettingsFilePath + ".tmp";
            File.WriteAllText(tmpPath, restoredJson);
            AppPaths.PrepareForOverwrite(SettingsFilePath, "SettingsService.RestoreLegacyFile");
            File.Move(tmpPath, SettingsFilePath, overwrite: true);
            LoggingService.Warn($"SettingsService: Restored {SentryService.RedactUserIdentifiers(SettingsFilePath)}");
            WriteDocumentFor(restoredJson);
        }
        catch (Exception restoreEx)
        {
            LoggingService.Warn(
                $"SettingsService: Recovered settings into memory but failed to restore {SentryService.RedactUserIdentifiers(SettingsFilePath)}: {SentryService.RedactUserIdentifiers(restoreEx.Message)}");
        }
    }

    private static void KeepDamagedCopy(string damagedText)
    {
        var path = SettingsDocumentSession.DamagedCopyPathFor(SettingsFilePath);
        try
        {
            string tmpPath = path + ".tmp";
            File.WriteAllText(tmpPath, damagedText);
            AppPaths.PrepareForOverwrite(path, "SettingsService.KeepDamagedCopy");
            File.Move(tmpPath, path, overwrite: true);
        }
        catch (Exception ex)
        {
            LoggingService.Warn($"SettingsService: Failed to keep a copy of the damaged settings file: {SentryService.RedactUserIdentifiers(ex.Message)}");
        }
    }

    /// <summary>Writes the canonical document for the settings.json text just written.</summary>
    private void WriteDocumentFor(string legacyJson)
    {
        var document = _document.DocumentFor(legacyJson, out var issues);
        foreach (var issue in issues)
        {
            LoggingService.Debug($"SettingsService: {SentryService.RedactUserIdentifiers(issue.Key)} {SentryService.RedactUserIdentifiers(issue.Message)}");
        }

        if (document != null)
        {
            WriteCanonical(document);
        }
    }

    /// <summary>
    /// Writes settings.v2.json atomically. Best effort: settings.json is already written
    /// and stays the rollback copy, and the next Load() notices a stale document by its
    /// fingerprint.
    /// </summary>
    private static void WriteCanonical(string document)
    {
        try
        {
            if (!Directory.Exists(SettingsFolder))
            {
                Directory.CreateDirectory(SettingsFolder);
            }

            string tmpPath = CanonicalFilePath + ".tmp";
            File.WriteAllText(tmpPath, document);
            AppPaths.PrepareForOverwrite(CanonicalFilePath, "SettingsService.WriteCanonical");
            File.Move(tmpPath, CanonicalFilePath, overwrite: true);
        }
        catch (Exception ex)
        {
            LoggingService.Warn($"SettingsService: Failed to write {SentryService.RedactUserIdentifiers(CanonicalFilePath)}: {SentryService.RedactUserIdentifiers(ex.Message)}");
        }
    }

    /// <summary>
    /// Saves settings to disk.
    /// Creates the settings folder if it doesn't exist.
    /// </summary>
    private void Save() => TrySave();

    /// <summary>
    /// <see cref="Save"/>, reporting whether settings.json was written. Every setter
    /// ignores the answer (a failed save is logged and the in-memory value stands);
    /// <see cref="RestoreImportSnapshot"/> and <see cref="SaveImportedCustomEndpoints"/>
    /// need it to tell their caller the truth.
    /// </summary>
    private bool TrySave()
    {
        lock (_ioLock)
        {
            try
            {
                _settings.Version = LatestSettingsVersion;

                // Ensure directory exists
                if (!Directory.Exists(SettingsFolder))
                {
                    Directory.CreateDirectory(SettingsFolder);
                }

                var options = new JsonSerializerOptions
                {
                    WriteIndented = true  // Human-readable JSON
                };

                string json = JsonSerializer.Serialize(_settings, options);

                // Write atomically: serialize to a sibling .tmp, then rename it over the
                // real file. A rename is atomic on NTFS, so a crash or force-kill (e.g.
                // the installer's /FORCECLOSEAPPLICATIONS) mid-write can never leave a
                // truncated settings.json — the live file is always either the old
                // complete copy or the new complete copy. File.Replace also keeps a .bak
                // of the previous good file, which Load() falls back to on parse failure.
                string tmpPath = SettingsFilePath + ".tmp";
                File.WriteAllText(tmpPath, json);

                // A read-only attribute (backup/restore tools, sync utilities) on
                // either file would make File.Replace throw — and the catch below
                // swallows it, silently losing every subsequent save.
                AppPaths.PrepareForOverwrite(SettingsFilePath, "SettingsService.Save", BackupFilePath);

                if (File.Exists(SettingsFilePath))
                {
                    File.Replace(tmpPath, SettingsFilePath, BackupFilePath);
                }
                else
                {
                    File.Move(tmpPath, SettingsFilePath);
                }

                LoggingService.Debug($"SettingsService: Saved settings to {SentryService.RedactUserIdentifiers(SettingsFilePath)}");

                // The canonical document, from the same text (piece 5).
                WriteDocumentFor(json);
                return true;
            }
            catch (Exception ex)
            {
                LoggingService.Error($"SettingsService: Failed to save settings: {SentryService.RedactUserIdentifiers(ex.Message)}");
                return false;
            }
        }
    }

    /// <summary>
    /// Reloads settings from disk. Used after importing a backup to pick up the new values.
    /// </summary>
    public void Reload()
    {
        Load();
        NotifySettingsChanged();
        LoggingService.Info("SettingsService: Settings reloaded from disk");
    }

    /// <summary>
    /// Fires <see cref="SettingsChanged"/>, marshaling to the UI thread when called from
    /// a background thread. SettingsChanged handlers (e.g. MainViewModel re-registering
    /// global shortcuts via WPF window interop) are UI-affine, so firing them on a worker
    /// thread -- as a backup import on a Task would -- can crash or corrupt window state.
    /// Invoke() (synchronous) preserves the caller's ordering: the import's setter batch
    /// already runs on the UI thread via <see cref="ApplyImport"/>, so this is normally a
    /// no-op marshal; it stays as a defensive guard for any stray off-thread setter.
    /// Event handlers are invoked one at a time so one bad subscriber cannot prevent the
    /// rest from observing the settings change or make a completed setter look failed.
    /// </summary>
    private void NotifySettingsChanged()
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess())
        {
            if (dispatcher.HasShutdownStarted)
            {
                LoggingService.Info("SettingsService: Skipping SettingsChanged notification because the UI dispatcher is shutting down");
                return;
            }

            dispatcher.Invoke(RaiseSettingsChanged);
            return;
        }

        RaiseSettingsChanged();
    }

    private void RaiseSettingsChanged()
    {
        var handler = SettingsChanged;
        if (handler == null)
            return;

        foreach (EventHandler subscriber in handler.GetInvocationList())
        {
            try
            {
                subscriber(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                LoggingService.Error("SettingsService: SettingsChanged subscriber failed", ex);
            }
        }
    }

    /// <summary>
    /// Runs a batch of setter calls (e.g. a backup import applying many settings) on the
    /// UI thread. Property setters mutate the in-memory <see cref="_settings"/> object
    /// graph that Save() serializes; that mutation is not guarded by _ioLock, so running
    /// the batch off-thread (BackupService.ImportSelective runs under Task.Run) races the
    /// UI thread's setters and Save()'s serialization, which can throw or emit
    /// inconsistent JSON. Marshaling onto the UI thread restores the single-threaded
    /// setter invariant and keeps the resulting SettingsChanged handlers UI-affine-safe.
    /// This method blocks the caller while the dispatcher runs <paramref name="apply"/>;
    /// callers must not synchronously wait for the import task from the UI thread.
    /// When already on the UI thread (or no dispatcher exists, e.g. tests), the action
    /// runs inline. If a background import races app shutdown, the action is rejected
    /// instead of falling back to unsafe worker-thread mutation.
    /// </summary>
    internal void ApplyImport(Action apply)
    {
        ArgumentNullException.ThrowIfNull(apply);

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess())
        {
            if (dispatcher.HasShutdownStarted)
                throw new OperationCanceledException("Cannot apply imported settings because the UI dispatcher is shutting down");

            dispatcher.Invoke(apply);
            return;
        }

        apply();
    }

    /// <summary>
    /// An opaque deep copy of every persisted setting, taken before a backup import
    /// applies its settings so a failed database step can put them back (issue #1614,
    /// the Windows twin of Linux's <c>PortableSettingsService.Snapshot</c>/<c>Replace</c>).
    /// It is the JSON <see cref="Save"/> would write, so it holds nothing settings.json
    /// does not already hold.
    /// </summary>
    internal sealed class ImportSnapshot
    {
        internal ImportSnapshot(string json) => Json = json;

        internal string Json { get; }
    }

    /// <summary>
    /// Captures <see cref="ImportSnapshot"/> of the live settings. Call it as the FIRST
    /// statement of the <see cref="ApplyImport"/> batch it guards: that runs on the UI
    /// thread, so no setter can interleave between the copy and the import's own writes.
    /// </summary>
    internal ImportSnapshot CaptureImportSnapshot()
    {
        lock (_ioLock)
        {
            return new ImportSnapshot(JsonSerializer.Serialize(_settings));
        }
    }

    /// <summary>
    /// Puts back the settings captured by <see cref="CaptureImportSnapshot"/> after the
    /// import's database step failed and rolled back. Replaces the whole in-memory graph,
    /// writes settings.json and raises <see cref="SettingsChanged"/> once, all on the UI
    /// thread (through <see cref="ApplyImport"/>) so UI-affine listeners such as the
    /// global-shortcut re-registration re-read the restored values there.
    /// </summary>
    /// <returns>
    /// <c>false</c> when the settings already equal the snapshot (the import changed
    /// nothing), so there is nothing to write and nobody to notify; <c>true</c> when
    /// they were restored.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    /// The settings were restored in memory but settings.json could not be written.
    /// </exception>
    /// <exception cref="OperationCanceledException">The app is shutting down.</exception>
    internal bool RestoreImportSnapshot(ImportSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var restored = false;
        var saved = true;
        ApplyImport(() =>
        {
            lock (_ioLock)
            {
                if (JsonSerializer.Serialize(_settings) == snapshot.Json)
                    return;

                _settings = JsonSerializer.Deserialize<SettingsData>(snapshot.Json)
                    ?? throw new InvalidOperationException("The settings snapshot is empty");
                // Same lock, re-entered: the write cannot interleave with another Save().
                saved = TrySave();
            }

            restored = true;
            NotifySettingsChanged();
        });

        if (!saved)
            throw new InvalidOperationException(
                "Settings were restored in memory but settings.json could not be written");

        return restored;
    }

    // =========================================================================
    // HELPERS
    // =========================================================================

    private static string GetDefaultRecordingsFolder()
    {
        if (AppPaths.IsAppDataRootOverridden)
        {
            return AppPaths.ProfileRecordingsDirectory;
        }

        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        return Path.Combine(documents, "HyperWhisper", "recordings");
    }

    internal static string GetLegacyAudioFolder()
    {
        return AppPaths.LegacyAudioDirectory;
    }

    internal static string NormalizeMediaControlMode(string? value)
    {
        if (string.Equals(value, AudioEnvironmentService.MuteAudioMode, StringComparison.OrdinalIgnoreCase))
        {
            return AudioEnvironmentService.MuteAudioMode;
        }

        return string.Equals(value, AudioEnvironmentService.MuffleAudioMode, StringComparison.OrdinalIgnoreCase)
            ? AudioEnvironmentService.MuffleAudioMode
            : "off";
    }

}
