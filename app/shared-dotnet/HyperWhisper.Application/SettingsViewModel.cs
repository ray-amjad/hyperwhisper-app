using System.Windows.Input;
using HyperWhisper.PortableApplication.Persistence;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.SharedCore;
using HyperWhisper.Storage;

namespace HyperWhisper.PortableApplication.ViewModels;

public sealed class SettingsViewModel : ViewModelBase
{
    private readonly PortableSettingsService _settings;
    private string _language = "auto";
    private string _localLlmBackend = "cpu";
    private bool _allowLocalLlmCpuFallback = true;
    private bool _localApiEnabled;
    private int _localApiPort = 51671;
    private string _toggleShortcutModifiers = "Control, Alt";
    private string _toggleShortcutKey = string.Empty;
    private string _cancelShortcutModifiers = "None";
    private string _cancelShortcutKey = "Escape";
    private string _changeModeShortcutModifiers = "Control, Shift";
    private string _changeModeShortcutKey = "Period";
    private string _pushToTalkMode = "Disabled";
    private string _pushToTalkModifier = "LeftAlt";
    private string _pushToTalkShortcutModifiers = "None";
    private string _pushToTalkShortcutKey = string.Empty;
    private bool _pushToTalkDoublePressLock;
    private bool _pasteResultText = true;
    private bool _removeFillerWords = true;
    private bool _autocapitalizeInsert = true;
    private bool _restoreClipboardAfterPaste = true;
    private bool _hideFromClipboardHistory = true;
    private bool _waylandPasteWithoutFocusCheck;
    private bool _waylandPasteWithoutFocusCheckAvailable;
    private double _clipboardRestoreDelaySeconds = 10;
    private bool _storeWordTimestamps = true;
    private bool _autostartEnabled;
    private bool _launchMinimized;
    private bool _autoUpdateEnabled = true;
    private bool _minimizeToTray = true;
    private bool _enableSoundEffects = true;
    private double _soundEffectsVolume = 1;
    private bool _showRecordingWindow = true;
    private string _themeMode = "system";
    private bool _autoIncreaseMicVolume;
    private bool _keepMicrophoneWarm;
    private bool _keepAudioFiles = true;
    private bool _enableVoiceActivityTrimming = true;
    private bool _storeAsM4A;
    private string _recordingsDirectory = string.Empty;
    private bool _autoDeleteEnabled;
    private int _autoDeleteDaysOld = 30;
    private int _autoDeleteShortValue = 30;
    private StorageRetentionUnit _autoDeleteUnit = StorageRetentionUnit.Days;
    private int _maxRecordingDurationSeconds = DefaultMaxRecordingDurationSeconds;
    private IReadOnlyList<int> _maxRecordingDurationOptions = MaxRecordingDurationPresets;
    private bool _swappingMaxRecordingDurationOptions;
    private string _audioEnvironmentPolicy = "unchanged";
    private string _desktopContextStatus = "Desktop context capability not checked";
    private string _clipboardHistoryPrivacyStatus = "Clipboard-history privacy capability not checked";
    private bool _enableErrorLogging = true;
    private bool _shareAnonymousSpeedData = true;
    private string _localWhisperBackend = "auto";
    private bool _allowLocalWhisperCpuFallback = true;
    private string _processWhisperBackend = "auto";
    private bool _processWhisperCpuFallback = true;
    private bool _whisperBaselineCaptured;
    private readonly string _currentWhisperRuntimeStatus;
    private Func<string, bool, string?>? _localWhisperBackendNotice;
    public SettingsViewModel(
        PortableSettingsService settings,
        string localLlmRuntimeStatus = "Local LLM runtime not connected",
        string localWhisperRuntimeStatus = "Local Whisper runtime not connected")
    {
        _settings = settings;
        SaveCommand = new AsyncCommand(_ => { Save(); return Task.CompletedTask; });
        ResetShortcutsCommand = new AsyncCommand(_ => { ResetShortcuts(); return Task.CompletedTask; });
        LocalLlmRuntimeStatus = localLlmRuntimeStatus;
        _currentWhisperRuntimeStatus = localWhisperRuntimeStatus;
    }
    public string Language { get => _language; set => Set(ref _language, value); }
    /// <summary>
    /// A null is refused, not normalised to "cpu". The Linux Model Library picker binds this
    /// two-way, and leaving the page writes a null selection back as the ComboBox leaves the tree;
    /// saving that as the default dropped the user's GPU choice (#1967). Nothing else assigns null.
    /// </summary>
    public string LocalLlmBackend
    {
        get => _localLlmBackend;
        set { if (value is not null) Set(ref _localLlmBackend, NormalizeBackend(value)); }
    }
    public bool AllowLocalLlmCpuFallback { get => _allowLocalLlmCpuFallback; set => Set(ref _allowLocalLlmCpuFallback, value); }
    public bool LocalApiEnabled { get => _localApiEnabled; set => Set(ref _localApiEnabled, value); }
    public int LocalApiPort { get => _localApiPort; set => Set(ref _localApiPort, Math.Clamp(value, 0, 65535)); }
    public string ToggleShortcutModifiers
    {
        get => _toggleShortcutModifiers;
        set { if (Set(ref _toggleShortcutModifiers, value ?? string.Empty)) Notify(nameof(ToggleShortcutDisplay)); }
    }
    public string ToggleShortcutKey
    {
        get => _toggleShortcutKey;
        set { if (Set(ref _toggleShortcutKey, value ?? string.Empty)) Notify(nameof(ToggleShortcutDisplay)); }
    }

    /// <summary>
    /// The record shortcut as one label, for the status bar and the Home shortcut chip.
    /// Both apps show the shortcut where the user looks for it, not only in Settings.
    /// </summary>
    public string ToggleShortcutDisplay => FormatShortcut(_toggleShortcutModifiers, _toggleShortcutKey);

    /// <summary>
    /// Title-casing the stored names produced "Control+Shift+Period" where Windows shows
    /// "Ctrl+Shift+.". <see cref="ShortcutDisplay"/> is now the single spelling for both apps.
    /// </summary>
    private static string FormatShortcut(string? modifiers, string? key)
        => ShortcutDisplay.Format(modifiers, key);
    public string CancelShortcutModifiers { get => _cancelShortcutModifiers; set => Set(ref _cancelShortcutModifiers, value ?? string.Empty); }
    public string CancelShortcutKey { get => _cancelShortcutKey; set => Set(ref _cancelShortcutKey, value ?? string.Empty); }
    public string ChangeModeShortcutModifiers
    {
        get => _changeModeShortcutModifiers;
        set { if (Set(ref _changeModeShortcutModifiers, value ?? string.Empty)) Notify(nameof(ChangeModeShortcutDisplay)); }
    }
    public string ChangeModeShortcutKey
    {
        get => _changeModeShortcutKey;
        set { if (Set(ref _changeModeShortcutKey, value ?? string.Empty)) Notify(nameof(ChangeModeShortcutDisplay)); }
    }

    /// <summary>
    /// The change-mode shortcut as one label. Windows shows it as a chip on the Home
    /// "Create a Mode" row, next to the record shortcut on the row above it.
    /// </summary>
    public string ChangeModeShortcutDisplay => FormatShortcut(_changeModeShortcutModifiers, _changeModeShortcutKey);

    /// <summary>
    /// True when a shortcut differs from its default (<see cref="ResetShortcuts"/>) or push-to-talk is
    /// on: Windows' rule for the Getting Started shortcuts step (#638). Compared as shown, so two
    /// spellings of one chord are equal.
    /// </summary>
    public bool HasCustomShortcut =>
        PushToTalkMode != "Disabled"
        || ToggleShortcutDisplay != FormatShortcut("Control, Alt", string.Empty)
        || FormatShortcut(CancelShortcutModifiers, CancelShortcutKey) != FormatShortcut("None", "Escape")
        || ChangeModeShortcutDisplay != FormatShortcut("Control, Shift", "Period");
    public string PushToTalkMode
    {
        get => _pushToTalkMode;
        set
        {
            if (!Set(ref _pushToTalkMode, value ?? "Disabled")) return;
            Notify(nameof(PushToTalkUsesModifier));
            Notify(nameof(PushToTalkUsesCustomShortcut));
            Notify(nameof(PushToTalkIsEnabled));
        }
    }

    /// <summary>
    /// Windows shows the modifier, the custom shortcut and the double press rows only once push to
    /// talk is on, and only the row the chosen mode uses.
    /// </summary>
    public bool PushToTalkIsEnabled => !string.Equals(PushToTalkMode, "Disabled", StringComparison.Ordinal);
    public bool PushToTalkUsesModifier => string.Equals(PushToTalkMode, "Modifier", StringComparison.Ordinal);
    public bool PushToTalkUsesCustomShortcut => string.Equals(PushToTalkMode, "CustomShortcut", StringComparison.Ordinal);
    public string PushToTalkModifier { get => _pushToTalkModifier; set => Set(ref _pushToTalkModifier, value ?? "LeftAlt"); }
    public string PushToTalkShortcutModifiers { get => _pushToTalkShortcutModifiers; set => Set(ref _pushToTalkShortcutModifiers, value ?? "None"); }
    public string PushToTalkShortcutKey { get => _pushToTalkShortcutKey; set => Set(ref _pushToTalkShortcutKey, value ?? string.Empty); }
    public bool PushToTalkDoublePressLock { get => _pushToTalkDoublePressLock; set => Set(ref _pushToTalkDoublePressLock, value); }
    public bool PasteResultText { get => _pasteResultText; set => Set(ref _pasteResultText, value); }
    public bool RemoveFillerWords { get => _removeFillerWords; set => Set(ref _removeFillerWords, value); }
    public bool AutocapitalizeInsert { get => _autocapitalizeInsert; set => Set(ref _autocapitalizeInsert, value); }
    public bool RestoreClipboardAfterPaste { get => _restoreClipboardAfterPaste; set => Set(ref _restoreClipboardAfterPaste, value); }
    public bool HideFromClipboardHistory { get => _hideFromClipboardHistory; set => Set(ref _hideFromClipboardHistory, value); }
    /// <summary>
    /// Linux Wayland only, off by default: when AT-SPI cannot see a focused element, paste into
    /// whatever window has focus instead of copying only. Device-local, never in a backup: it trades
    /// a safety check away on this desktop only.
    /// </summary>
    public bool WaylandPasteWithoutFocusCheck { get => _waylandPasteWithoutFocusCheck; set => Set(ref _waylandPasteWithoutFocusCheck, value); }
    /// <summary>Not persisted: the Linux head sets it when the session checks paste targets with AT-SPI (Wayland).</summary>
    public bool WaylandPasteWithoutFocusCheckAvailable { get => _waylandPasteWithoutFocusCheckAvailable; set => Set(ref _waylandPasteWithoutFocusCheckAvailable, value); }
    /// <summary>
    /// Seconds before the clipboard is put back. Windows floors this at 1, not 0: its stepper
    /// disables "-" at 1 and "+" at 60 (OutputSettingsPage.xaml.cs:160-161). The lower bound was
    /// 0 here, which no Windows user can reach.
    /// </summary>
    public double ClipboardRestoreDelaySeconds
    {
        get => _clipboardRestoreDelaySeconds;
        set
        {
            if (!Set(ref _clipboardRestoreDelaySeconds, Math.Clamp(value, MinClipboardRestoreDelaySeconds, MaxClipboardRestoreDelaySeconds))) return;
            Notify(nameof(CanDecreaseClipboardRestoreDelay));
            Notify(nameof(CanIncreaseClipboardRestoreDelay));
        }
    }
    public const double MinClipboardRestoreDelaySeconds = 1;
    public const double MaxClipboardRestoreDelaySeconds = 60;
    /// <summary>Drives the stepper's "-" button, which Windows greys out at the floor.</summary>
    public bool CanDecreaseClipboardRestoreDelay => ClipboardRestoreDelaySeconds > MinClipboardRestoreDelaySeconds;
    /// <summary>Drives the stepper's "+" button, which Windows greys out at the ceiling.</summary>
    public bool CanIncreaseClipboardRestoreDelay => ClipboardRestoreDelaySeconds < MaxClipboardRestoreDelaySeconds;
    public bool StoreWordTimestamps { get => _storeWordTimestamps; set => Set(ref _storeWordTimestamps, value); }
    public bool AutostartEnabled { get => _autostartEnabled; set => Set(ref _autostartEnabled, value); }
    public bool LaunchMinimized { get => _launchMinimized; set => Set(ref _launchMinimized, value); }
    /// <summary>
    /// The Windows General page ends with "Check for updates automatically". The key is flat, not
    /// under "general.", because it is deliberately NOT promoted into the universal backup: it is
    /// per-machine, and a promoted key needs a pairs row in hw-backup or it is dropped silently.
    /// </summary>
    public bool AutoUpdateEnabled { get => _autoUpdateEnabled; set => Set(ref _autoUpdateEnabled, value); }
    public bool MinimizeToTray { get => _minimizeToTray; set => Set(ref _minimizeToTray, value); }
    public bool EnableSoundEffects { get => _enableSoundEffects; set => Set(ref _enableSoundEffects, value); }
    public double SoundEffectsVolume { get => _soundEffectsVolume; set => Set(ref _soundEffectsVolume, Math.Clamp(double.IsFinite(value) ? value : 1, 0, 1)); }
    public bool ShowRecordingWindow { get => _showRecordingWindow; set => Set(ref _showRecordingWindow, value); }
    public string ThemeMode
    {
        get => _themeMode;
        set
        {
            if (!Set(ref _themeMode, NormalizeThemeMode(value))) return;
            Notify(nameof(ThemeIsSystem));
            Notify(nameof(ThemeIsLight));
            Notify(nameof(ThemeIsDark));
        }
    }

    /// <summary>
    /// Windows offers the theme as three rows, each with a title and a description, not as a list.
    /// These three make that shape bindable without a converter.
    /// </summary>
    public bool ThemeIsSystem
    {
        get => ThemeMode == "system";
        set { if (value) ThemeMode = "system"; }
    }

    public bool ThemeIsLight
    {
        get => ThemeMode == "light";
        set { if (value) ThemeMode = "light"; }
    }

    public bool ThemeIsDark
    {
        get => ThemeMode == "dark";
        set { if (value) ThemeMode = "dark"; }
    }
    public IReadOnlyList<string> ThemeModes { get; } = ["system", "light", "dark"];
    public bool AutoIncreaseMicVolume { get => _autoIncreaseMicVolume; set => Set(ref _autoIncreaseMicVolume, value); }
    public bool KeepMicrophoneWarm { get => _keepMicrophoneWarm; set => Set(ref _keepMicrophoneWarm, value); }
    public bool KeepAudioFiles { get => _keepAudioFiles; set => Set(ref _keepAudioFiles, value); }
    public bool EnableVoiceActivityTrimming { get => _enableVoiceActivityTrimming; set => Set(ref _enableVoiceActivityTrimming, value); }
    public bool StoreAsM4A { get => _storeAsM4A; set => Set(ref _storeAsM4A, value); }
    public string RecordingsDirectory
    {
        get => _recordingsDirectory;
        set => Set(ref _recordingsDirectory, value?.Trim() ?? string.Empty);
    }
    public bool AutoDeleteEnabled { get => _autoDeleteEnabled; set => Set(ref _autoDeleteEnabled, value); }
    /// <summary>The age in days, which is <see cref="AutoDeleteValue"/> while that counts days.</summary>
    public int AutoDeleteDaysOld
    {
        get => _autoDeleteDaysOld;
        set
        {
            if (Set(ref _autoDeleteDaysOld, Math.Clamp(value, 1, 365)) && AutoDeleteUnit == StorageRetentionUnit.Days)
                Notify(nameof(AutoDeleteValue));
        }
    }
    /// <summary>Recordings older than this many <see cref="AutoDeleteUnit"/>s are deleted.</summary>
    public int AutoDeleteValue
    {
        get => AutoDeleteUnit == StorageRetentionUnit.Days ? _autoDeleteDaysOld : _autoDeleteShortValue;
        set
        {
            if (AutoDeleteUnit == StorageRetentionUnit.Days) AutoDeleteDaysOld = value;
            else Set(ref _autoDeleteShortValue, Math.Clamp(value, 1, StorageRetentionPolicy.MaximumFor(AutoDeleteUnit)));
        }
    }
    /// <summary>As on macOS, the number stays when the unit changes, within what the new unit allows.</summary>
    public StorageRetentionUnit AutoDeleteUnit
    {
        get => _autoDeleteUnit;
        set
        {
            var number = AutoDeleteValue;
            if (!Set(ref _autoDeleteUnit, value)) return;
            AutoDeleteValue = number;
            Notify(nameof(AutoDeleteValue));
            Notify(nameof(AutoDeleteUnitIndex));
        }
    }
    /// <summary>The unit for the list on the Storage page. A list that is taken down selects nothing, which is no choice.</summary>
    public int AutoDeleteUnitIndex
    {
        get => (int)AutoDeleteUnit;
        set { if (Enum.IsDefined((StorageRetentionUnit)value)) AutoDeleteUnit = (StorageRetentionUnit)value; }
    }

    /// <summary>
    /// The settings key, shared with the backup: <c>hw-backup</c>'s <c>LINUX_ADVANCED_PAIRS</c> maps
    /// it to the universal <c>advanced.maxRecordingDuration</c>, which macOS writes from
    /// <c>maxRecordingDurationSeconds</c>. Seconds on every platform.
    /// </summary>
    public const string MaxRecordingDurationKey = "advanced.maxRecordingDuration";

    /// <summary>macOS <c>maxRecordingDurationSeconds</c>' default, one hour, and the backup export default.</summary>
    public const int DefaultMaxRecordingDurationSeconds = 3600;

    /// <summary>
    /// The value macOS wrote as <c>advanced.maxRecordingDuration</c> before the setting existed: a
    /// never-exposed default, not a user choice. macOS treats it as unset on import
    /// (<c>BackupManager+Settings.swift</c>). This head treats it as unset when it LOADS settings,
    /// which an import is followed by: the shared core still stores it verbatim (the linuxSettings
    /// backup vectors pin that), and a store can already hold it from a legacy backup imported while
    /// Linux enforced nothing. No picker option produces it.
    /// </summary>
    public const int LegacyUnsetMaxRecordingDurationSeconds = 300;

    /// <summary>macOS <c>StorageSettingsSection.maxDurationPresets</c>: 20 minutes, 1 hour, 2 hours, Off.</summary>
    public static IReadOnlyList<int> MaxRecordingDurationPresets { get; } = [20 * 60, 60 * 60, 120 * 60, 0];

    /// <summary>
    /// Settings → Storage → Max recording duration, in seconds; 0 is Off (no limit). A negative value,
    /// which only a hand-edited file can hold, is Off too.
    /// </summary>
    public int MaxRecordingDurationSeconds
    {
        get => _maxRecordingDurationSeconds;
        set
        {
            if (!Set(ref _maxRecordingDurationSeconds, Math.Max(0, value))) return;
            // The items first, then the selection. Swapping a ComboBox's items makes it write a
            // selection back through the two-way binding, the OLD value when that is still listed or
            // null when it is not, so writes are refused while the swap is announced and the new
            // selection is announced after it.
            var options = MaxRecordingDurationOptionsFor(_maxRecordingDurationSeconds);
            if (!options.SequenceEqual(_maxRecordingDurationOptions))
            {
                _maxRecordingDurationOptions = options;
                _swappingMaxRecordingDurationOptions = true;
                try { Notify(nameof(MaxRecordingDurationOptions)); }
                finally { _swappingMaxRecordingDurationOptions = false; }
            }
            Notify(nameof(MaxRecordingDurationChoice));
            Notify(nameof(MaxRecordingDuration));
        }
    }

    /// <summary>The cap the recording coordinator arms, or null when it is Off.</summary>
    public TimeSpan? MaxRecordingDuration => _maxRecordingDurationSeconds > 0
        ? TimeSpan.FromSeconds(_maxRecordingDurationSeconds)
        : null;

    /// <summary>The picker's items: see <see cref="MaxRecordingDurationOptionsFor"/>.</summary>
    public IReadOnlyList<int> MaxRecordingDurationOptions => _maxRecordingDurationOptions;

    /// <summary>
    /// The picker's two-way selection. Object-typed so a null — what a ComboBox writes back while its
    /// items are swapped or it leaves the tree — is refused, never read as Off (the #1967 trap); any
    /// write made during an items swap is refused too (see <see cref="MaxRecordingDurationSeconds"/>).
    /// </summary>
    public object? MaxRecordingDurationChoice
    {
        get => _maxRecordingDurationSeconds;
        set { if (value is int seconds && !_swappingMaxRecordingDurationOptions) MaxRecordingDurationSeconds = seconds; }
    }

    /// <summary>
    /// macOS <c>maxDurationOptions</c>: the presets, plus the current value in front when it is not one
    /// of them (imported from another platform's backup, say), so the picker still shows it.
    /// </summary>
    public static IReadOnlyList<int> MaxRecordingDurationOptionsFor(int currentSeconds) =>
        MaxRecordingDurationPresets.Contains(currentSeconds)
            ? MaxRecordingDurationPresets
            : [currentSeconds, .. MaxRecordingDurationPresets];

    /// <summary>The stored value as the picker holds it: the legacy 300 is unset, so the default.</summary>
    public static int NormalizeStoredMaxRecordingDuration(int storedSeconds) =>
        storedSeconds == LegacyUnsetMaxRecordingDurationSeconds ? DefaultMaxRecordingDurationSeconds : Math.Max(0, storedSeconds);
    public string AudioEnvironmentPolicy { get => _audioEnvironmentPolicy; set => Set(ref _audioEnvironmentPolicy, NormalizeAudioPolicy(value)); }
    public string DesktopContextStatus { get => _desktopContextStatus; set => Set(ref _desktopContextStatus, value ?? string.Empty); }
    public string ClipboardHistoryPrivacyStatus { get => _clipboardHistoryPrivacyStatus; set => Set(ref _clipboardHistoryPrivacyStatus, value ?? string.Empty); }
    public bool EnableErrorLogging { get => _enableErrorLogging; set => Set(ref _enableErrorLogging, value); }
    public bool ShareAnonymousSpeedData { get => _shareAnonymousSpeedData; set => Set(ref _shareAnonymousSpeedData, value); }
    public string LocalWhisperBackend
    {
        get => _localWhisperBackend;
        set
        {
            // A null is the Model Library picker leaving the tree, never a choice: see LocalLlmBackend (#1967).
            if (value is null) return;
            if (Set(ref _localWhisperBackend, NormalizeWhisperBackend(value)))
            {
                Notify(nameof(WhisperRestartRequired));
                Notify(nameof(LocalWhisperRuntimeStatus));
            }
        }
    }
    public bool AllowLocalWhisperCpuFallback
    {
        get => _allowLocalWhisperCpuFallback;
        set
        {
            if (Set(ref _allowLocalWhisperCpuFallback, value))
            {
                Notify(nameof(WhisperRestartRequired));
                Notify(nameof(LocalWhisperRuntimeStatus));
            }
        }
    }
    public string LocalLlmRuntimeStatus { get; }
    public bool WhisperRestartRequired => _whisperBaselineCaptured
        && (LocalWhisperBackend != _processWhisperBackend
            || AllowLocalWhisperCpuFallback != _processWhisperCpuFallback);
    public string LocalWhisperRuntimeStatus
    {
        get
        {
            var status = WhisperRestartRequired
                ? $"Current process capability: {_currentWhisperRuntimeStatus}. Restart HyperWhisper to activate this Whisper backend change."
                : $"Current process capability: {_currentWhisperRuntimeStatus}.";
            var notice = _localWhisperBackendNotice?.Invoke(LocalWhisperBackend, AllowLocalWhisperCpuFallback);
            return string.IsNullOrEmpty(notice) ? status : $"{status} {notice}";
        }
    }
    /// <summary>
    /// A head's note on the picked Whisper backend and CPU-fallback choice, appended to
    /// <see cref="LocalWhisperRuntimeStatus"/>; null when there is nothing to say. Linux
    /// names the missing hyperwhisper-cuda package and the backend used instead (#1002).
    /// </summary>
    public Func<string, bool, string?>? LocalWhisperBackendNotice
    {
        get => _localWhisperBackendNotice;
        set
        {
            _localWhisperBackendNotice = value;
            Notify(nameof(LocalWhisperRuntimeStatus));
        }
    }
    public IReadOnlyList<string> LocalWhisperBackends { get; } = ["auto", "cpu", "vulkan", "cuda12"];
    public IReadOnlyList<string> LocalLlmBackends { get; } = ["cpu", "vulkan", "cuda"];
    public IReadOnlyList<string> PushToTalkModes { get; } = ["Disabled", "Modifier", "CustomShortcut"];
    public IReadOnlyList<string> PushToTalkModifiers { get; } = Enum.GetNames<ModifierSide>();
    public IReadOnlyList<string> AudioEnvironmentPolicies { get; } = ["unchanged", "duck", "mute", "muffle"];
    public UiStatus Status { get; } = new();
    public ICommand SaveCommand { get; }
    public ICommand ResetShortcutsCommand { get; }
    public event EventHandler? LocalApiSettingsChanged;
    public event EventHandler? DesktopSettingsChanged;
    public event EventHandler? TelemetrySettingsChanged;
    public event EventHandler? StorageSettingsChanged;
    public void Load()
    {
        var result = _settings.Load();
        if (result.IsFailure) { Status.Failure(result.Error!.Code, result.Error.Message); return; }
        RemoveRetiredStreamingSettings();
        Language = _settings.Get("language", "auto") ?? "auto";
        LocalLlmBackend = _settings.Get("localLlmBackend", "cpu") ?? "cpu";
        AllowLocalLlmCpuFallback = _settings.Get("allowLocalLlmCpuFallback", true);
        LocalApiEnabled = _settings.Get("localApiEnabled", false);
        LocalApiPort = _settings.Get("localApiPort", 51671);
        LoadShortcuts();
        PushToTalkDoublePressLock = _settings.Get("pushToTalkDoublePressLock", false);
        PasteResultText = _settings.Get("textOutput.pasteResultText", true);
        RemoveFillerWords = _settings.Get("textOutput.removeFillerWords", true);
        AutocapitalizeInsert = _settings.Get("textOutput.autocapitalizeInsert", true);
        RestoreClipboardAfterPaste = _settings.Get("textOutput.restoreClipboardAfterPaste", true);
        HideFromClipboardHistory = _settings.Get("textOutput.hideFromClipboardHistory", true);
        WaylandPasteWithoutFocusCheck = _settings.Get("linux.waylandPasteWithoutFocusCheck", false);
        ClipboardRestoreDelaySeconds = _settings.Get("textOutput.clipboardRestoreDelaySeconds", 10d);
        StoreWordTimestamps = _settings.Get("textOutput.storeWordTimestamps", true);
        AutostartEnabled = _settings.Get("autostartEnabled", false);
        LaunchMinimized = _settings.Get("general.launchMinimized", false);
        // Older versions kept an unused copy of this switch under a local key.
        AutoUpdateEnabled = _settings.Get("general.checkForUpdatesAutomatically", _settings.Get("autoUpdateEnabled", true));
        MinimizeToTray = _settings.Get("minimizeToTray", true);
        EnableSoundEffects = _settings.Get("general.enableSoundEffects", true);
        SoundEffectsVolume = _settings.Get("soundEffectsVolume", 1d);
        ShowRecordingWindow = _settings.Get("general.showRecordingWindow", true);
        ThemeMode = _settings.Get("themeMode", "system") ?? "system";
        AutoIncreaseMicVolume = _settings.Get("autoIncreaseMicVolume", false);
        KeepMicrophoneWarm = _settings.Get("keepMicrophoneWarm", false);
        KeepAudioFiles = _settings.Get("storage.keepAudioFiles", true);
        EnableVoiceActivityTrimming = _settings.Get("audio.enableVoiceActivityTrimming", true);
        StoreAsM4A = _settings.Get("storage.storeAsM4A", false);
        RecordingsDirectory = _settings.Get("storage.recordingsDirectory", string.Empty) ?? string.Empty;
        AutoDeleteEnabled = _settings.Get("autoDeleteEnabled", false);
        LoadAutoDeleteAge();
        MaxRecordingDurationSeconds = NormalizeStoredMaxRecordingDuration(ReadMaxRecordingDurationSeconds());
        AudioEnvironmentPolicy = _settings.Get("audioEnvironmentPolicy", "unchanged") ?? "unchanged";
        EnableErrorLogging = _settings.Get("general.enableErrorLogging", true);
        ShareAnonymousSpeedData = _settings.Get("general.shareAnonymousSpeedData", true);
        LocalWhisperBackend = _settings.Get("localWhisperBackend", "auto") ?? "auto";
        AllowLocalWhisperCpuFallback = _settings.Get("allowLocalWhisperCpuFallback", true);
        if (!_whisperBaselineCaptured)
        {
            _processWhisperBackend = LocalWhisperBackend;
            _processWhisperCpuFallback = AllowLocalWhisperCpuFallback;
            _whisperBaselineCaptured = true;
            Notify(nameof(WhisperRestartRequired));
            Notify(nameof(LocalWhisperRuntimeStatus));
        }
        Status.Success("Settings loaded", "settings.loaded");
    }
    public void Save()
    {
        if (RecordingsDirectory.Length > 0 && !Path.IsPathFullyQualified(RecordingsDirectory))
        {
            Status.Failure("settings.recordings_directory_relative", "Choose an absolute recordings directory.");
            return;
        }
        _settings.Set("language", Language);
        _settings.Set("localLlmBackend", NormalizeBackend(LocalLlmBackend));
        _settings.Set("allowLocalLlmCpuFallback", AllowLocalLlmCpuFallback);
        _settings.Set("localApiEnabled", LocalApiEnabled);
        _settings.Set("localApiPort", LocalApiPort);
        // A refused shortcut set holds back only the shortcuts, so the last valid set stays on disk;
        // every other setting is still written (#2934).
        var shortcutValidation = ValidateShortcuts();
        if (shortcutValidation.IsSuccess)
        {
            _settings.Set("toggleShortcutModifiers", ToggleShortcutModifiers);
            _settings.Set("toggleShortcutKey", ToggleShortcutKey);
            _settings.Set("cancelShortcutModifiers", CancelShortcutModifiers);
            _settings.Set("cancelShortcutKey", CancelShortcutKey);
            _settings.Set("changeModeShortcutModifiers", ChangeModeShortcutModifiers);
            _settings.Set("changeModeShortcutKey", ChangeModeShortcutKey);
            _settings.Set("pushToTalkMode", PushToTalkMode);
            _settings.Set("pushToTalkModifier", PushToTalkModifier);
            _settings.Set("pushToTalkShortcutModifiers", PushToTalkShortcutModifiers);
            _settings.Set("pushToTalkShortcutKey", PushToTalkShortcutKey);
        }
        _settings.Set("pushToTalkDoublePressLock", PushToTalkDoublePressLock);
        _settings.Set("textOutput.pasteResultText", PasteResultText);
        _settings.Set("textOutput.removeFillerWords", RemoveFillerWords);
        _settings.Set("textOutput.autocapitalizeInsert", AutocapitalizeInsert);
        _settings.Set("textOutput.restoreClipboardAfterPaste", RestoreClipboardAfterPaste);
        _settings.Set("textOutput.hideFromClipboardHistory", HideFromClipboardHistory);
        _settings.Set("linux.waylandPasteWithoutFocusCheck", WaylandPasteWithoutFocusCheck);
        _settings.Set("textOutput.clipboardRestoreDelaySeconds", ClipboardRestoreDelaySeconds);
        _settings.Set("textOutput.storeWordTimestamps", StoreWordTimestamps);
        _settings.Set("autostartEnabled", AutostartEnabled);
        _settings.Set("general.launchMinimized", LaunchMinimized);
        _settings.Set("general.checkForUpdatesAutomatically", AutoUpdateEnabled);
        _settings.Set("minimizeToTray", MinimizeToTray);
        _settings.Set("general.enableSoundEffects", EnableSoundEffects);
        _settings.Set("soundEffectsVolume", SoundEffectsVolume);
        _settings.Set("general.showRecordingWindow", ShowRecordingWindow);
        _settings.Set("themeMode", NormalizeThemeMode(ThemeMode));
        _settings.Set("autoIncreaseMicVolume", AutoIncreaseMicVolume);
        _settings.Set("keepMicrophoneWarm", KeepMicrophoneWarm);
        _settings.Set("storage.keepAudioFiles", KeepAudioFiles);
        _settings.Set("audio.enableVoiceActivityTrimming", EnableVoiceActivityTrimming);
        _settings.Set("storage.storeAsM4A", StoreAsM4A);
        _settings.Set("storage.recordingsDirectory", RecordingsDirectory);
        _settings.Set("autoDeleteEnabled", AutoDeleteEnabled);
        _settings.Set("autoDeleteDaysOld", Math.Clamp(AutoDeleteDaysOld, 1, 365));
        _settings.Set("autoDeleteTimeUnit", AutoDeleteUnit.ToString().ToLowerInvariant());
        _settings.Set("autoDeleteValue", AutoDeleteValue);
        _settings.Set(MaxRecordingDurationKey, MaxRecordingDurationSeconds);
        _settings.Set("audioEnvironmentPolicy", NormalizeAudioPolicy(AudioEnvironmentPolicy));
        _settings.Set("general.enableErrorLogging", EnableErrorLogging);
        _settings.Set("general.shareAnonymousSpeedData", ShareAnonymousSpeedData);
        _settings.Set("localWhisperBackend", NormalizeWhisperBackend(LocalWhisperBackend));
        _settings.Set("allowLocalWhisperCpuFallback", AllowLocalWhisperCpuFallback);
        var result = _settings.Save();
        if (result.IsSuccess) { Status.Success("Settings saved", "settings.saved"); LocalApiSettingsChanged?.Invoke(this, EventArgs.Empty); DesktopSettingsChanged?.Invoke(this, EventArgs.Empty); TelemetrySettingsChanged?.Invoke(this, EventArgs.Empty); StorageSettingsChanged?.Invoke(this, EventArgs.Empty); }
        else Status.Failure(result.Error!.Code, result.Error.Message);
        if (result.IsSuccess && shortcutValidation.IsFailure)
            Status.Failure(shortcutValidation.Error!.Code, shortcutValidation.Error.Message);
    }

    /// <summary>
    /// The days stay under their own key, which older versions and backups have alone. A unit or a number
    /// that cannot be read means days: read as minutes, it would delete almost everything.
    /// </summary>
    private void LoadAutoDeleteAge()
    {
        var (unit, number) = (StorageRetentionUnit.Days, 0);
        try
        {
            number = _settings.Get("autoDeleteValue", 0);
            unit = _settings.Get("autoDeleteTimeUnit", "days") switch
            {
                "minutes" when number > 0 => StorageRetentionUnit.Minutes,
                "hours" when number > 0 => StorageRetentionUnit.Hours,
                _ => StorageRetentionUnit.Days,
            };
        }
        catch (Exception exception) when (exception is System.Text.Json.JsonException or InvalidOperationException or FormatException) { }
        AutoDeleteUnit = unit;
        AutoDeleteDaysOld = _settings.Get("autoDeleteDaysOld", 30);
        if (unit != StorageRetentionUnit.Days) AutoDeleteValue = number;
    }

    /// <summary>
    /// The backup import stores only whole Int32 values under this key (#2115, #2616), but a
    /// hand-edited file can hold anything; a value no Int32 read accepts falls back to the default
    /// instead of failing the whole settings load.
    /// </summary>
    private int ReadMaxRecordingDurationSeconds()
    {
        try { return _settings.Get(MaxRecordingDurationKey, DefaultMaxRecordingDurationSeconds); }
        catch (Exception exception) when (exception is System.Text.Json.JsonException or InvalidOperationException or FormatException)
        {
            return DefaultMaxRecordingDurationSeconds;
        }
    }

    /// <summary>
    /// The settings of the removed streaming mode (its page, its hotkey and its provider choice).
    /// A profile that still carries any of them is cleaned once, here, and saved straight away, so
    /// the old Ctrl+Shift+Space binding is gone for good and the keys never reach a later save or an
    /// export. A profile without them is not rewritten.
    /// </summary>
    internal static readonly string[] RetiredStreamingSettingKeys =
    [
        "streamingShortcutModifiers", "streamingShortcutKey",
        "streaming.enabled", "streaming.provider", "streaming.cloudTier",
        "streaming.language", "streaming.deepgramModel", "streaming.fastFormatting",
        "streaming.shortcut",
    ];

    private void RemoveRetiredStreamingSettings()
    {
        var removed = false;
        foreach (var key in RetiredStreamingSettingKeys) removed |= _settings.Remove(key);
        if (removed) _ = _settings.Save();
    }

    public void ResetShortcuts()
    {
        ToggleShortcutModifiers = "Control, Alt";
        ToggleShortcutKey = string.Empty;
        CancelShortcutModifiers = "None";
        CancelShortcutKey = "Escape";
        ChangeModeShortcutModifiers = "Control, Shift";
        ChangeModeShortcutKey = "Period";
        PushToTalkMode = "Disabled";
        PushToTalkModifier = "LeftAlt";
        PushToTalkShortcutModifiers = "None";
        PushToTalkShortcutKey = string.Empty;
        PushToTalkDoublePressLock = false;
        Status.Success("Shortcut defaults restored; save settings to apply them", "settings.shortcuts_reset");
    }

    private void LoadShortcuts()
    {
        ToggleShortcutModifiers = _settings.Get("toggleShortcutModifiers", "Control, Alt") ?? "Control, Alt";
        ToggleShortcutKey = _settings.Get("toggleShortcutKey", string.Empty) ?? string.Empty;
        CancelShortcutModifiers = _settings.Get("cancelShortcutModifiers", "None") ?? "None";
        CancelShortcutKey = _settings.Get("cancelShortcutKey", "Escape") ?? "Escape";
        ChangeModeShortcutModifiers = _settings.Get("changeModeShortcutModifiers", "Control, Shift") ?? "Control, Shift";
        ChangeModeShortcutKey = _settings.Get("changeModeShortcutKey", "Period") ?? "Period";
        PushToTalkMode = _settings.Get("pushToTalkMode", "Disabled") ?? "Disabled";
        PushToTalkModifier = _settings.Get("pushToTalkModifier", "LeftAlt") ?? "LeftAlt";
        PushToTalkShortcutModifiers = _settings.Get("pushToTalkShortcutModifiers", "None") ?? "None";
        PushToTalkShortcutKey = _settings.Get("pushToTalkShortcutKey", string.Empty) ?? string.Empty;
    }

    // Validate the merged settings in memory before a backup can replace the saved shortcuts.
    internal static PlatformResult ValidateStoredShortcuts(PortableSettingsService settings)
    {
        var candidate = new SettingsViewModel(settings);
        candidate.LoadShortcuts();
        // An inactive custom chord can be enabled later without recording it again.
        if (!candidate.PushToTalkUsesCustomShortcut
            && ParseShortcut(candidate.PushToTalkShortcutModifiers, candidate.PushToTalkShortcutKey).Error is { } error)
            return PlatformResult.Failure(error.Code, error.Message);
        return candidate.ValidateShortcuts();
    }

    private PlatformResult ValidateShortcuts()
    {
        if (PushToTalkMode is not ("Disabled" or "Modifier" or "CustomShortcut"))
            return PlatformResult.Failure("settings.push_to_talk_mode_invalid", "Select a valid push-to-talk mode.");
        var configured = new List<(string Name, GlobalShortcut Shortcut)>();
        foreach (var item in new[]
        {
            ("toggle", ToggleShortcutModifiers, ToggleShortcutKey),
            ("cancel", CancelShortcutModifiers, CancelShortcutKey),
            ("change mode", ChangeModeShortcutModifiers, ChangeModeShortcutKey),
        })
        {
            var parsed = ParseShortcut(item.Item2, item.Item3);
            if (parsed.IsFailure) return PlatformResult.Failure(parsed.Error!.Code, $"{item.Item1}: {parsed.Error.Message}");
            if (parsed.Value is { } shortcut) configured.Add((item.Item1, shortcut));
        }

        if (PushToTalkMode == "CustomShortcut")
        {
            var parsed = ParseShortcut(PushToTalkShortcutModifiers, PushToTalkShortcutKey);
            if (parsed.IsFailure || parsed.Value is null)
                return PlatformResult.Failure("settings.shortcut_invalid", "push-to-talk: enter a valid assigned shortcut.");
            configured.Add(("push-to-talk", parsed.Value));
        }
        else if (PushToTalkMode == "Modifier")
        {
            if (!Enum.TryParse<ModifierSide>(PushToTalkModifier, true, out var modifier))
                return PlatformResult.Failure("settings.push_to_talk_modifier_invalid", "Select a valid push-to-talk modifier.");
            configured.Add(("push-to-talk", modifier switch
            {
                ModifierSide.Control => new GlobalShortcut(ShortcutModifiers.Control),
                ModifierSide.Alt => new GlobalShortcut(ShortcutModifiers.Alt),
                ModifierSide.Shift => new GlobalShortcut(ShortcutModifiers.Shift),
                ModifierSide.Meta => new GlobalShortcut(ShortcutModifiers.Meta),
                _ => new GlobalShortcut(ShortcutModifiers.None, new ShortcutKeyCode(modifier.ToString())),
            }));
        }

        for (var left = 0; left < configured.Count; left++)
        for (var right = left + 1; right < configured.Count; right++)
            if (configured[left].Shortcut.Modifiers == configured[right].Shortcut.Modifiers
                && string.Equals(configured[left].Shortcut.Key.Value, configured[right].Shortcut.Key.Value, StringComparison.OrdinalIgnoreCase))
                return PlatformResult.Failure("settings.shortcut_conflict",
                    $"{configured[left].Name} and {configured[right].Name} must use different shortcuts.");
        if (configured.Any(item => item.Name == "cancel" && item.Shortcut.IsModifierOnly))
            return PlatformResult.Failure("settings.cancel_key_required", "Include a key in the cancel shortcut.");

        return PlatformResult.Success();
    }

    public static PlatformResult<GlobalShortcut?> ParseShortcut(string? modifiersText, string? keyText)
    {
        var text = string.IsNullOrWhiteSpace(modifiersText) ? "None" : modifiersText.Trim();
        if (!Enum.TryParse<ShortcutModifiers>(text, true, out var modifiers)
            || (modifiers & ~(ShortcutModifiers.Control | ShortcutModifiers.Alt | ShortcutModifiers.Shift | ShortcutModifiers.Meta)) != 0)
            return PlatformResult<GlobalShortcut?>.Failure("settings.shortcut_modifiers_invalid", "Use only Control, Alt, Shift, or Meta modifiers.");
        var key = keyText?.Trim() ?? string.Empty;
        if (modifiers == ShortcutModifiers.None && key.Length == 0)
            return PlatformResult<GlobalShortcut?>.Success(null);
        if (modifiers == ShortcutModifiers.None && SharedCoreBridge.ShortcutVerdict(0, key) != PortableShortcutVerdict.Accept)
            return PlatformResult<GlobalShortcut?>.Failure("settings.shortcut_typing_key", "Use F1–F24 or Escape for a shortcut without modifiers.");
        if (key.Length == 0 && CountModifiers(modifiers) == 1)
            return PlatformResult<GlobalShortcut?>.Failure("settings.shortcut_bare_modifier", "A modifier-only shortcut needs at least two modifiers.");
        return PlatformResult<GlobalShortcut?>.Success(key.Length == 0
            ? new GlobalShortcut(modifiers)
            : new GlobalShortcut(modifiers, new ShortcutKeyCode(key)));
    }

    private static int CountModifiers(ShortcutModifiers modifiers)
    {
        var value = (uint)modifiers;
        var count = 0;
        while (value != 0) { count += (int)(value & 1); value >>= 1; }
        return count;
    }

    private static string NormalizeBackend(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "vulkan" => "vulkan",
        "cuda" => "cuda",
        _ => "cpu",
    };
    private static string NormalizeThemeMode(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "light" => "light",
        "dark" => "dark",
        _ => "system",
    };

    private static string NormalizeWhisperBackend(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "cpu" => "cpu",
        "vulkan" => "vulkan",
        "cuda" or "cuda12" => "cuda12",
        _ => "auto",
    };

    private static string NormalizeAudioPolicy(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "duck" => "duck", "mute" => "mute", "muffle" => "muffle", _ => "unchanged",
    };
}
