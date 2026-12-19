//! The registry table. One row per shared setting.
//!
//! Sources, per platform (read when adding or changing a row):
//!
//! * macOS: `UserDefaults.registerHyperWhisperDefaults()` in
//!   `Managers/SettingsManager.swift`, the `@AppStorage` properties of
//!   `SettingsManager` and its sub-managers in `Managers/Settings/`, the
//!   `KeyboardShortcuts.Name` defaults in `Extensions/KeyboardShortcuts+Names.swift`
//!   and the Keychain accounts in `Utilities/KeychainManager.swift`.
//! * Windows: `SettingsData` in `Services/SettingsService.cs`, with the
//!   effective default from `ApplyDefaults()` (`SettingsService.Shortcuts.cs`) or
//!   the property getter's fallback. A dotted Windows key (`PushToTalk.Mode`) is
//!   a property of a nested object in `settings.json`.
//! * Linux: the `PortableSettingsService` keys `SettingsViewModel.Save()` writes,
//!   with the defaults `SettingsViewModel` reads them with. A Linux key written
//!   `a+b` is two store keys (a shortcut's modifiers and its key), joined by `+`.
//!
//! A default is the value the app acts on when its store has no value. Where
//! the platforms disagree, each keeps its own: see `default_drift`.

use crate::{
    Access, Default as D, PerPlatform, Platform, ReadAlias, SettingGroup as G, SettingSpec,
    SettingType as T, Spelling,
};

const fn spec(key: &'static str, group: G, kind: T) -> SettingSpec {
    SettingSpec {
        key,
        group,
        kind,
        access: Access::Setting,
        nullable: false,
        min: None,
        max: None,
        allowed: &[],
        int_enum_platforms: &[],
        case_insensitive_read: &[],
        trimmed_read: &[],
        read_aliases: &[],
        null_as_false: &[],
        native_keys: PerPlatform {
            macos: None,
            windows: None,
            linux: None,
        },
        defaults: PerPlatform {
            macos: None,
            windows: None,
            linux: None,
        },
        backup: None,
        note: "",
    }
}

impl SettingSpec {
    const fn mac(mut self, key: &'static str, default: D) -> Self {
        self.native_keys.macos = Some(key);
        self.defaults.macos = Some(default);
        self
    }
    const fn win(mut self, key: &'static str, default: D) -> Self {
        self.native_keys.windows = Some(key);
        self.defaults.windows = Some(default);
        self
    }
    const fn linux(mut self, key: &'static str, default: D) -> Self {
        self.native_keys.linux = Some(key);
        self.defaults.linux = Some(default);
        self
    }
    const fn range(mut self, min: f64, max: f64) -> Self {
        self.min = Some(min);
        self.max = Some(max);
        self
    }
    const fn min_only(mut self, min: f64) -> Self {
        self.min = Some(min);
        self
    }
    const fn values(mut self, allowed: &'static [Spelling]) -> Self {
        self.allowed = allowed;
        self
    }
    const fn int_enum_on(mut self, platforms: &'static [Platform]) -> Self {
        self.int_enum_platforms = platforms;
        self
    }
    /// How each platform's reader matches stored text, as two independent lists.
    /// `trimmed`: platforms whose reader trims surrounding whitespace before
    /// matching. `case_insensitive`: platforms whose reader ignores ASCII case
    /// (e.g. Linux `ToLowerInvariant`, Windows `OrdinalIgnoreCase`). A platform
    /// may appear in either list, both, or neither.
    const fn lenient_on(mut self, trimmed: &'static [Platform], case_insensitive: &'static [Platform]) -> Self {
        self.trimmed_read = trimmed;
        self.case_insensitive_read = case_insensitive;
        self
    }
    const fn aliases(mut self, aliases: &'static [ReadAlias]) -> Self {
        self.read_aliases = aliases;
        self
    }
    const fn null_as_false_on(mut self, platforms: &'static [Platform]) -> Self {
        self.null_as_false = platforms;
        self
    }
    const fn nullable(mut self) -> Self {
        self.nullable = true;
        self
    }
    const fn access(mut self, access: Access) -> Self {
        self.access = access;
        self
    }
    const fn backup(mut self, category: &'static str, key: &'static str) -> Self {
        self.backup = Some((category, key));
        self
    }
    const fn note(mut self, note: &'static str) -> Self {
        self.note = note;
        self
    }
}

/// A value every platform spells the same way.
const fn same(v: &'static str) -> Spelling {
    Spelling {
        canonical: v,
        macos: Some(v),
        windows: Some(v),
        linux: Some(v),
    }
}

const fn sp(
    canonical: &'static str,
    macos: Option<&'static str>,
    windows: Option<&'static str>,
    linux: Option<&'static str>,
) -> Spelling {
    Spelling {
        canonical,
        macos,
        windows,
        linux,
    }
}

const fn secret(key: &'static str, macos: &'static str, windows: &'static str) -> SettingSpec {
    spec(key, G::Account, T::String)
        .access(Access::Secret)
        .nullable()
        .mac(macos, D::Null)
        .win(windows, D::Null)
        .linux(windows, D::Null)
}

const MEDIA_WHILE_RECORDING: &[Spelling] = &[
    sp("off", Some("off"), Some("off"), Some("unchanged")),
    sp("muteAudio", Some("muteAudio"), Some("muteAudio"), Some("mute")),
    sp("muffleAudio", Some("muffleAudio"), Some("muffleAudio"), Some("muffle")),
    sp("duck", None, None, Some("duck")),
];

const THEME: &[Spelling] = &[
    sp("system", None, Some("0"), Some("system")),
    sp("light", None, Some("1"), Some("light")),
    sp("dark", None, Some("2"), Some("dark")),
];

const STREAMING_PROVIDER: &[Spelling] = &[
    sp(
        "hyperwhisperCloud",
        Some("hyperwhisperCloud"),
        Some("hyperwhisperCloud"),
        Some("hyperwhisper"),
    ),
    same("deepgram"),
    sp("elevenLabs", Some("elevenLabs"), Some("elevenLabs"), Some("elevenlabs")),
    sp("openAI", Some("openAI"), Some("openAI"), Some("openai")),
    sp("xai", Some("xai"), Some("xai"), Some("grok")),
    same("geminiTranscribe"),
    sp("parakeetLocal", Some("parakeetLocal"), None, Some("parakeetLocal")),
    sp("nemotronLocal", Some("nemotronLocal"), None, Some("nemotronLocal")),
];

const STREAMING_CLOUD_TIER: &[Spelling] = &[same("deepgramNova3"), same("geminiTranscribe")];

const PUSH_TO_TALK_MODE: &[Spelling] = &[
    sp("disabled", Some("disabled"), Some("0"), Some("Disabled")),
    sp("modifier", None, Some("1"), Some("Modifier")),
    sp("custom", Some("custom"), Some("2"), Some("CustomShortcut")),
    sp("fn", Some("fn"), None, None),
    sp("control", Some("control"), None, None),
    sp("leftOption", Some("leftOption"), None, None),
    sp("rightOption", Some("rightOption"), None, None),
    sp("fnControl", Some("fnControl"), None, None),
    sp("fnOption", Some("fnOption"), None, None),
];

const PUSH_TO_TALK_MODIFIER: &[Spelling] = &[
    sp("LeftAlt", None, Some("LeftAlt"), Some("LeftAlt")),
    sp("RightAlt", None, Some("RightAlt"), Some("RightAlt")),
    sp("Shift", None, Some("Shift"), Some("Shift")),
    sp("Control", None, None, Some("Control")),
    sp("Alt", None, None, Some("Alt")),
    sp("Meta", None, None, Some("Meta")),
    sp("LeftControl", None, None, Some("LeftControl")),
    sp("RightControl", None, None, Some("RightControl")),
    sp("LeftShift", None, None, Some("LeftShift")),
    sp("RightShift", None, None, Some("RightShift")),
    sp("LeftMeta", None, None, Some("LeftMeta")),
    sp("RightMeta", None, None, Some("RightMeta")),
];

const LOCAL_WHISPER_BACKEND: &[Spelling] = &[
    sp("auto", None, None, Some("auto")),
    sp("cpu", None, None, Some("cpu")),
    sp("vulkan", None, None, Some("vulkan")),
    sp("cuda12", None, None, Some("cuda12")),
];

const LOCAL_LLM_BACKEND: &[Spelling] = &[
    sp("cpu", None, None, Some("cpu")),
    sp("vulkan", None, None, Some("vulkan")),
    sp("cuda", None, None, Some("cuda")),
];

const WINDOWS: &[Platform] = &[Platform::Windows];
const LINUX: &[Platform] = &[Platform::Linux];
const MACOS: &[Platform] = &[Platform::Macos];
const WINDOWS_LINUX: &[Platform] = &[Platform::Windows, Platform::Linux];
const ALL_PLATFORMS: &[Platform] = &Platform::ALL;

const fn linux_alias(stored: &'static str, canonical: &'static str) -> ReadAlias {
    ReadAlias {
        platform: Platform::Linux,
        stored,
        canonical,
    }
}

/// `SettingsViewModel.NormalizeStreamingProvider` (Linux) accepts these too.
const STREAMING_PROVIDER_LINUX_ALIASES: &[ReadAlias] = &[
    linux_alias("hyperwhispercloud", "hyperwhisperCloud"),
    linux_alias("xai", "xai"),
    linux_alias("gemini-transcribe", "geminiTranscribe"),
    linux_alias("gemini_transcribe", "geminiTranscribe"),
    linux_alias("parakeet_local", "parakeetLocal"),
    linux_alias("nemotron_local", "nemotronLocal"),
];

/// `SettingsViewModel.NormalizeWhisperBackend` (Linux) reads `cuda` as `cuda12`.
/// Linux reads the cloud tier through `hw_backup::migrate_cloud_accuracy_tier`,
/// whose legacy `migrateFrom` aliases also land on a live tier. Only aliases of
/// the live-eligible tiers are listed; the rest fall back to the default there.
const CLOUD_TIER_LINUX_ALIASES: &[ReadAlias] = &[
    linux_alias("high", "deepgramNova3"),
    linux_alias("deepgram", "deepgramNova3"),
    linux_alias("googlespeech", "geminiTranscribe"),
    linux_alias("chirp", "geminiTranscribe"),
    linux_alias("google-chirp", "geminiTranscribe"),
    linux_alias("googlechirp", "geminiTranscribe"),
    linux_alias("googlechirp3", "geminiTranscribe"),
    linux_alias("chirp_3", "geminiTranscribe"),
];
const WHISPER_BACKEND_LINUX_ALIASES: &[ReadAlias] = &[linux_alias("cuda", "cuda12")];

/// Every shared setting.
pub static REGISTRY: &[SettingSpec] = &[
    // ---------------------------------------------------------------- general
    spec("general.launchMinimized", G::General, T::Bool)
        .mac("launchMinimized", D::Bool(false))
        .win("LaunchMinimized", D::Bool(false))
        .linux("general.launchMinimized", D::Bool(false))
        .backup("general", "launchMinimized"),
    spec("general.showRecordingWindow", G::General, T::Bool)
        .mac("showRecordingWindow", D::Bool(true))
        .win("ShowRecordingWindow", D::Bool(true))
        .linux("general.showRecordingWindow", D::Bool(true))
        .backup("general", "showRecordingWindow"),
    spec("general.checkForUpdatesAutomatically", G::General, T::Bool)
        .mac("checkForUpdatesAutomatically", D::Bool(true))
        .win("CheckForUpdatesAutomatically", D::Bool(true))
        .linux("general.checkForUpdatesAutomatically", D::Bool(true))
        .backup("general", "checkForUpdatesAutomatically")
        .note("Linux: only the backup reads and writes this key; the Linux updates switch is `autoUpdateEnabled` (device-local, never in a backup)."),
    spec("general.enableErrorLogging", G::General, T::Bool)
        .mac("enableErrorLogging", D::Bool(true))
        .win("EnableErrorLogging", D::Bool(true))
        .linux("general.enableErrorLogging", D::Bool(true))
        .backup("general", "enableErrorLogging"),
    spec("general.shareAnonymousSpeedData", G::General, T::Bool)
        .mac("shareAnonymousSpeedData", D::Bool(true))
        .win("ShareAnonymousSpeedData", D::Bool(true))
        .linux("general.shareAnonymousSpeedData", D::Bool(true))
        .backup("general", "shareAnonymousSpeedData"),
    spec("general.launchAtLogin", G::General, T::Bool)
        .mac("SMAppService.mainApp", D::Bool(false))
        .linux("autostartEnabled", D::Bool(false))
        .note("macOS keeps no store key: the state is the system login item (SMAppService.mainApp), off until the user turns it on. The registered UserDefaults launchAtLogin=true is never read. Windows keeps no setting for it."),
    spec("general.minimizeToTray", G::General, T::Bool)
        .win("MinimizeToTray", D::Bool(true))
        .linux("minimizeToTray", D::Bool(true)),
    // ------------------------------------------------------------- appearance
    spec("appearance.showInDock", G::Appearance, T::Bool)
        .mac("showInDock", D::Bool(true))
        .note("macOS only. false is menu-bar-only."),
    spec("appearance.theme", G::Appearance, T::Enum)
        .values(THEME)
        .int_enum_on(WINDOWS)
        .lenient_on(LINUX, LINUX)
        .win("ThemeMode", D::Str("system"))
        .linux("themeMode", D::Str("system"))
        .note("Windows and Linux only. Windows stores the ThemeMode enum as an integer (0 System, 1 Light, 2 Dark)."),
    // ------------------------------------------------------------------ sound
    spec("general.enableSoundEffects", G::Sound, T::Bool)
        .mac("enableSoundEffects", D::Bool(true))
        .win("EnableSoundEffects", D::Bool(true))
        .linux("general.enableSoundEffects", D::Bool(true))
        .backup("general", "enableSoundEffects"),
    spec("sound.soundEffectsVolume", G::Sound, T::Float)
        .range(0.0, 1.0)
        .mac("soundEffectsVolume", D::Float(0.5))
        .linux("soundEffectsVolume", D::Float(1.0))
        .note("macOS registers 0.5 (its @AppStorage initial value 1.0 never applies). Windows has no volume setting."),
    spec("sound.mediaWhileRecording", G::Sound, T::Enum)
        .values(MEDIA_WHILE_RECORDING)
        .lenient_on(LINUX, WINDOWS_LINUX)
        .mac("mediaControlMode", D::Str("off"))
        .win("MediaControlMode", D::Str("off"))
        .linux("audioEnvironmentPolicy", D::Str("off"))
        .note("What other audio does while recording. Linux spells the values unchanged/mute/muffle and adds duck. Windows reads its values ignoring case; Linux also trims."),
    spec("sound.voiceActivityTrimming", G::Sound, T::Bool)
        .mac("enableVAD", D::Bool(true))
        .linux("audio.enableVoiceActivityTrimming", D::Bool(true))
        .note("macOS registers true (its @AppStorage initial value false never applies). Windows has no setting."),
    // ------------------------------------------------------------- microphone
    spec("microphone.autoIncreaseMicVolume", G::Microphone, T::Bool)
        .mac("autoIncreaseMicVolume", D::Bool(true))
        .win("AutoIncreaseMicVolume", D::Bool(true))
        .linux("autoIncreaseMicVolume", D::Bool(false)),
    spec("microphone.keepMicrophoneWarm", G::Microphone, T::Bool)
        .mac("keepMicrophoneWarm", D::Bool(false))
        .win("KeepMicrophoneWarm", D::Bool(false))
        .linux("keepMicrophoneWarm", D::Bool(false)),
    spec("microphone.selectedDevice", G::Microphone, T::String)
        .nullable()
        .mac("selectedMicrophoneId", D::Str(""))
        .win("LastSelectedMicrophone", D::Null)
        .linux("audio.inputDeviceName", D::Null)
        .note("Device-local. Empty or absent follows the system default input. macOS stores the CoreAudio device UID; Windows and Linux store the device name."),
    // ----------------------------------------------------------------- output
    spec("textOutput.pasteResultText", G::Output, T::Bool)
        .mac("pasteResultText", D::Bool(true))
        .win("AutoPasteEnabled", D::Bool(true))
        .linux("textOutput.pasteResultText", D::Bool(true))
        .backup("textOutput", "pasteResultText"),
    spec("textOutput.removeFillerWords", G::Output, T::Bool)
        .mac("removeFillerWords", D::Bool(true))
        .win("RemoveFillerWords", D::Bool(true))
        .linux("textOutput.removeFillerWords", D::Bool(true))
        .backup("textOutput", "removeFillerWords"),
    spec("textOutput.restoreClipboardAfterPaste", G::Output, T::Bool)
        .mac("restoreClipboardAfterPaste", D::Bool(true))
        .win("RestoreClipboardAfterPaste", D::Bool(true))
        .linux("textOutput.restoreClipboardAfterPaste", D::Bool(true))
        .backup("textOutput", "restoreClipboardAfterPaste"),
    spec("textOutput.hideFromClipboardHistory", G::Output, T::Bool)
        .mac("hideFromClipboardHistory", D::Bool(true))
        .win("HideFromClipboardHistory", D::Bool(true))
        .linux("textOutput.hideFromClipboardHistory", D::Bool(true))
        .backup("textOutput", "hideFromClipboardHistory"),
    spec("textOutput.clipboardRestoreDelaySeconds", G::Output, T::Float)
        .range(1.0, 60.0)
        .mac("clipboardRestoreDelaySeconds", D::Float(10.0))
        .win("ClipboardRestoreDelaySeconds", D::Float(10.0))
        .linux("textOutput.clipboardRestoreDelaySeconds", D::Float(10.0))
        .backup("textOutput", "clipboardRestoreDelaySeconds")
        .note("Seconds. Windows and Linux clamp writes to 1-60; macOS limits it in the UI stepper only."),
    spec("textOutput.autocapitalizeInsert", G::Output, T::Bool)
        .mac("autocapitalizeInsert", D::Bool(true))
        .win("AutocapitalizeInsert", D::Bool(true))
        .linux("textOutput.autocapitalizeInsert", D::Bool(true))
        .backup("textOutput", "autocapitalizeInsert"),
    spec("textOutput.storeWordTimestamps", G::Output, T::Bool)
        .mac("storeWordTimestamps", D::Bool(true))
        .linux("textOutput.storeWordTimestamps", D::Bool(true))
        .backup("textOutput", "storeWordTimestamps")
        .note("Windows has no setting for it (#288)."),
    // ---------------------------------------------------------------- storage
    spec("storage.keepAudioFiles", G::Storage, T::Bool)
        .mac("keepAudioFiles", D::Bool(false))
        .win("KeepAudioFiles", D::Bool(true))
        .linux("storage.keepAudioFiles", D::Bool(true))
        .backup("storage", "keepAudioFiles")
        .note("Windows stores and round-trips it but does not act on it."),
    spec("storage.storeAsM4A", G::Storage, T::Bool)
        .mac("storeAsM4A", D::Bool(true))
        .win("StoreAsM4A", D::Bool(true))
        .linux("storage.storeAsM4A", D::Bool(false))
        .backup("storage", "storeAsM4A")
        .note("Windows: true on a fresh install, false when an older settings file already existed."),
    spec("storage.recordingsDirectory", G::Storage, T::String)
        .nullable()
        .mac("recordingsFolder", D::Null)
        .win("RecordingsFolder", D::Null)
        .linux("storage.recordingsDirectory", D::Str(""))
        .note("Device-local path. macOS and Windows compute a default folder under Documents when it is unset; Linux stores \"\" and uses its own default."),
    spec("storage.autoDeleteEnabled", G::Storage, T::Bool)
        .mac("autoDeleteEnabled", D::Bool(false))
        .win("AutoDeleteEnabled", D::Bool(false))
        .linux("autoDeleteEnabled", D::Bool(false)),
    spec("storage.autoDeleteDaysOld", G::Storage, T::Int)
        .range(1.0, 365.0)
        .win("AutoDeleteDaysOld", D::Int(30))
        .linux("autoDeleteDaysOld", D::Int(30))
        .note("Days. macOS stores autoDeleteValue (default 30) with a unit, autoDeleteTimeUnit (minutes/hours/days, default days), so it has no single native key for this."),
    // -------------------------------------------------------------- streaming
    spec("streaming.enabled", G::Streaming, T::Bool)
        .mac("streamingEnabled", D::Bool(false))
        .win("StreamingEnabled", D::Bool(false))
        .linux("streaming.enabled", D::Bool(false))
        .backup("streaming", "enabled"),
    spec("streaming.provider", G::Streaming, T::Enum)
        .values(STREAMING_PROVIDER)
        .lenient_on(LINUX, LINUX)
        .aliases(STREAMING_PROVIDER_LINUX_ALIASES)
        .mac("streamingProvider", D::Str("hyperwhisperCloud"))
        .win("StreamingProvider", D::Str("hyperwhisperCloud"))
        .linux("streaming.provider", D::Str("deepgram"))
        .backup("streaming", "provider")
        .note("xAI is `xai` on macOS and Windows, `grok` on Linux. Linux reads the macOS/Windows spellings too (a restored backup leaves them), trimmed and ignoring case, and rewrites them on its next save. Linux's backup export writes null when unset."),
    spec("streaming.language", G::Streaming, T::String)
        .mac("streamingLanguage", D::Str("en"))
        .win("StreamingLanguage", D::Str("en"))
        .linux("streaming.language", D::Str("auto"))
        .backup("streaming", "language")
        .note("A language code or `auto`. Linux's backup export writes null when unset."),
    spec("streaming.deepgramModel", G::Streaming, T::String)
        .mac("streamingDeepgramModel", D::Str("nova-3-general"))
        .win("StreamingDeepgramModel", D::Str("nova-3-general"))
        .linux("streaming.deepgramModel", D::Str("nova-3-general"))
        .backup("streaming", "deepgramModel")
        .note("Known values nova-3-general and nova-3-medical. Free text, because Linux stores any text here (it also reuses the key for the local Parakeet version); Windows reads anything but nova-3-medical as nova-3-general. Linux's backup export writes null when unset."),
    spec("streaming.cloudTier", G::Streaming, T::Enum)
        .values(STREAMING_CLOUD_TIER)
        .lenient_on(ALL_PLATFORMS, ALL_PLATFORMS)
        .aliases(CLOUD_TIER_LINUX_ALIASES)
        .mac("streamingCloudTier", D::Str("deepgramNova3"))
        .win("StreamingCloudTier", D::Str("deepgramNova3"))
        .linux("streaming.cloudTier", D::Str("deepgramNova3"))
        .backup("streaming", "cloudTier")
        .note("The live-eligible HyperWhisper Cloud tiers from the cloud STT catalog. All three apps read it trimmed and ignoring case; Linux also reads the legacy tier aliases that land on a live tier. Linux's backup export writes null when unset."),
    spec("streaming.fastFormatting", G::Streaming, T::Bool)
        .mac("streamingFastFormatting", D::Bool(true))
        .win("StreamingFastFormatting", D::Bool(true))
        .linux("streaming.fastFormatting", D::Bool(false))
        .backup("streaming", "fastFormatting"),
    // -------------------------------------------------------------- shortcuts
    spec("streaming.shortcut", G::Shortcuts, T::String)
        .nullable()
        .null_as_false_on(MACOS)
        .mac("KeyboardShortcuts_startStreaming", D::Str("{\"carbonKeyCode\":49,\"carbonModifiers\":2560}"))
        .win("StreamingShortcut", D::Str("Ctrl+Shift+Space"))
        .linux("streaming.shortcut", D::Null)
        .backup("streaming", "shortcut")
        .note("Each platform's own persisted shortcut form, passed through untranslated. Linux: only the backup uses this key; the live shortcut is streamingShortcutModifiers + streamingShortcutKey (default Control, Shift + Space)."),
    spec("shortcuts.toggleRecording", G::Shortcuts, T::String)
        .nullable()
        .null_as_false_on(MACOS)
        .mac("KeyboardShortcuts_toggleRecordingWithTranscription", D::Str("{\"carbonKeyCode\":49,\"carbonModifiers\":2048}"))
        .win("ToggleShortcut", D::Str("Ctrl+Alt"))
        .linux("toggleShortcutModifiers+toggleShortcutKey", D::Str("Control, Alt+"))
        .note("Each platform's own persisted shortcut form, passed through untranslated. macOS default is Option+Space. Cleared: macOS stores false (read as null), Windows \"\", Linux an empty key."),
    spec("shortcuts.cancelRecording", G::Shortcuts, T::String)
        .nullable()
        .null_as_false_on(MACOS)
        .mac("KeyboardShortcuts_cancelRecording", D::Str("{\"carbonKeyCode\":53,\"carbonModifiers\":0}"))
        .win("CancelShortcut", D::Str("Esc"))
        .linux("cancelShortcutModifiers+cancelShortcutKey", D::Str("None+Escape"))
        .note("Each platform's own persisted shortcut form, passed through untranslated."),
    spec("shortcuts.changeMode", G::Shortcuts, T::String)
        .nullable()
        .null_as_false_on(MACOS)
        .mac("KeyboardShortcuts_changeMode", D::Str("{\"carbonKeyCode\":40,\"carbonModifiers\":4608}"))
        .win("ChangeModeShortcut", D::Str("Ctrl+Shift+."))
        .linux("changeModeShortcutModifiers+changeModeShortcutKey", D::Str("Control, Shift+Period"))
        .note("Each platform's own persisted shortcut form, passed through untranslated. macOS default is Control+Shift+K."),
    spec("shortcuts.pushToTalkMode", G::Shortcuts, T::Enum)
        .values(PUSH_TO_TALK_MODE)
        .int_enum_on(WINDOWS)
        .mac("pushToTalkMode", D::Str("disabled"))
        .win("PushToTalk.Mode", D::Str("disabled"))
        .linux("pushToTalkMode", D::Str("disabled"))
        .note("macOS folds the modifier into the mode (fn, leftOption, ...); Windows and Linux use `modifier` plus shortcuts.pushToTalkModifier. Windows stores PushToTalkMode as an integer."),
    spec("shortcuts.pushToTalkModifier", G::Shortcuts, T::Enum)
        .values(PUSH_TO_TALK_MODIFIER)
        .lenient_on(&[], LINUX)
        .win("PushToTalk.Modifier", D::Str("LeftAlt"))
        .linux("pushToTalkModifier", D::Str("LeftAlt"))
        .note("Windows offers LeftAlt, RightAlt and Shift; Linux every modifier side."),
    spec("shortcuts.pushToTalkDoublePressLock", G::Shortcuts, T::Bool)
        .mac("pushToTalkDoublePressEnabled", D::Bool(true))
        .win("PushToTalk.DoublePressLock", D::Bool(false))
        .linux("pushToTalkDoublePressLock", D::Bool(false)),
    spec("shortcuts.quickCapture", G::Shortcuts, T::String)
        .nullable()
        .null_as_false_on(MACOS)
        .mac("KeyboardShortcuts_quickCapture", D::Null)
        .win("QuickCaptureShortcut", D::Str(""))
        .note("Each platform's own persisted shortcut form, passed through untranslated. No default chord on either platform, so it cannot collide with a shortcut the user already has. Linux has no Quick Capture yet."),
    spec("shortcuts.quickCaptureEnabled", G::Shortcuts, T::Bool)
        .mac("quickCaptureEnabled", D::Bool(false))
        .win("QuickCaptureEnabled", D::Bool(false))
        .note("macOS sends a capture to a new Apple Notes note, Windows to a new text file (its folder, QuickCaptureFolder, is a Windows-only path and not a contract row)."),
    spec("shortcuts.quickCaptureModeId", G::Shortcuts, T::String)
        .mac("quickCaptureModeId", D::Str(""))
        .win("QuickCaptureModeId", D::Str(""))
        .note("Device-local: the id of a mode row in the app's own store. Empty means the mode selected when the shortcut fires."),
    // ----------------------------------------------------------------- models
    spec("models.selectedModeId", G::Models, T::String)
        .nullable()
        .mac("currentModeId", D::Str(""))
        .win("SelectedModeId", D::Null)
        .linux("selectedModeId", D::Null)
        .note("Device-local: the id of a mode row in the app's own store. Empty or absent picks the default mode."),
    spec("models.defaultLanguage", G::Models, T::String)
        .mac("defaultLanguage", D::Str("en"))
        .linux("language", D::Str("auto"))
        .note("A language code or `auto`. A mode's own language overrides it. Windows has no app-wide setting."),
    spec("models.localWhisperBackend", G::Models, T::Enum)
        .values(LOCAL_WHISPER_BACKEND)
        .lenient_on(LINUX, LINUX)
        .aliases(WHISPER_BACKEND_LINUX_ALIASES)
        .linux("localWhisperBackend", D::Str("auto"))
        .note("Linux only: the GPU backend for local Whisper."),
    spec("models.allowLocalWhisperCpuFallback", G::Models, T::Bool)
        .linux("allowLocalWhisperCpuFallback", D::Bool(true))
        .note("Linux only."),
    spec("models.localLlmBackend", G::Models, T::Enum)
        .values(LOCAL_LLM_BACKEND)
        .lenient_on(LINUX, LINUX)
        .linux("localLlmBackend", D::Str("cpu"))
        .note("Linux only: the GPU backend for local post-processing."),
    spec("models.allowLocalLlmCpuFallback", G::Models, T::Bool)
        .linux("allowLocalLlmCpuFallback", D::Bool(true))
        .note("Linux only."),
    // --------------------------------------------------------------- advanced
    spec("advanced.maxRecordingDuration", G::Advanced, T::Int)
        .min_only(0.0)
        .mac("maxRecordingDurationSeconds", D::Int(3600))
        .win("MaxRecordingDuration", D::Int(1200))
        .linux("advanced.maxRecordingDuration", D::Int(3600))
        .backup("advanced", "maxRecordingDuration")
        .note("Seconds. macOS: 0 is no limit. Windows clamps to 1-1200 (0 or less reads as 1200). Linux: only the backup uses this key."),
    spec("advanced.typingSpeedWPM", G::Advanced, T::Int)
        .range(1.0, 300.0)
        .mac("homeStats.typingSpeedWPM", D::Int(40))
        .win("TypingSpeedWPM", D::Int(40))
        .linux("advanced.typingSpeedWPM", D::Int(40))
        .backup("advanced", "typingSpeedWPM")
        .note("Words per minute for the time-saved figure. Linux clamps to 1-300; the menus offer 30-100."),
    // -------------------------------------------------------------- local API
    spec("localApi.enabled", G::LocalApi, T::Bool)
        .access(Access::NotSettable)
        .mac("localAPIServerEnabled", D::Bool(false))
        .win("LocalApiServerEnabled", D::Bool(false))
        .linux("localApiEnabled", D::Bool(false))
        .note("The Local API server switch itself."),
    spec("localApi.port", G::LocalApi, T::Int)
        .range(0.0, 65535.0)
        .mac("localAPIServerPersistedPort", D::Int(0))
        .win("LocalApiServerPersistedPort", D::Int(0))
        .linux("localApiPort", D::Int(51671))
        .note("macOS and Windows persist the port they last bound (0 lets the OS pick); Linux stores the user's chosen port."),
    // -------------------------------------------------------- custom endpoints
    spec("customEndpoints.endpoints", G::CustomEndpoints, T::List)
        .mac("customPostProcessingEndpoints", D::Null)
        .win("CustomEndpoints", D::Null)
        .linux("customEndpoints", D::Null)
        .note("A list of {id, name, endpointURL, modelName}; each endpoint's API key is a secret. Absent is an empty list."),
    // ---------------------------------------------------------------- secrets
    spec("secrets.licenseKey", G::Account, T::String)
        .access(Access::Secret)
        .nullable()
        .mac("license-state-v1", D::Null)
        .win("LicenseKey", D::Null)
        .linux("LicenseKey", D::Null)
        .note("Keychain (macOS) or the credential store (Windows, Linux); never in the settings store."),
    secret("secrets.openaiApiKey", "openai", "OpenAIApiKey"),
    secret("secrets.anthropicApiKey", "anthropic", "AnthropicApiKey"),
    secret("secrets.groqApiKey", "groq", "GroqApiKey"),
    secret("secrets.geminiApiKey", "gemini", "GeminiApiKey"),
    secret("secrets.geminiTranscribeApiKey", "geminitranscribe", "GeminiTranscribeApiKey"),
    secret("secrets.deepgramApiKey", "deepgram", "DeepgramApiKey"),
    secret("secrets.assemblyaiApiKey", "assemblyai", "AssemblyAIApiKey"),
    secret("secrets.elevenlabsApiKey", "elevenlabs", "ElevenLabsApiKey"),
    secret("secrets.mistralApiKey", "mistral", "MistralApiKey"),
    secret("secrets.sonioxApiKey", "soniox", "SonioxApiKey"),
    secret("secrets.cerebrasApiKey", "cerebras", "CerebrasApiKey"),
    secret("secrets.xaiApiKey", "grok", "GrokApiKey"),
    secret("secrets.metaApiKey", "MetaApiKey", "MetaApiKey"),
    spec("secrets.localApiToken", G::LocalApi, T::String)
        .access(Access::Secret)
        .nullable()
        .mac("bearer_token", D::Null)
        .win("local-api-token.bin", D::Null)
        .linux("local-api-token", D::Null)
        .note("The Local API bearer token: Keychain on macOS, a DPAPI file on Windows, a private file in the data directory on Linux."),
    // ------------------------------------------------------------ permissions
    spec("permissions.microphone", G::Permissions, T::Bool)
        .access(Access::OsPermission)
        .nullable()
        .mac("kTCCServiceMicrophone", D::Null)
        .win("privacy-microphone", D::Null)
        .note("Granted by the OS, not held in any settings store."),
    spec("permissions.accessibility", G::Permissions, T::Bool)
        .access(Access::OsPermission)
        .nullable()
        .mac("kTCCServiceAccessibility", D::Null)
        .note("macOS only: needed to paste and for bare-modifier push-to-talk."),
];
