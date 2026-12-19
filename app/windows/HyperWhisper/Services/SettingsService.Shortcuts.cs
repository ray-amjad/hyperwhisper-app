using System.IO;
using HyperWhisper.Data.Entities;
using HyperWhisper.Models;

namespace HyperWhisper.Services;

/// <summary>
/// Shortcut and push-to-talk settings split out for readability.
/// </summary>
public partial class SettingsService
{
    private static readonly KeyboardShortcut DefaultToggleShortcut = KeyboardShortcut.FromPersistedString("Ctrl+Alt");
    private static readonly KeyboardShortcut DefaultCancelShortcut = KeyboardShortcut.FromPersistedString("Esc");
    private static readonly KeyboardShortcut DefaultChangeModeShortcut = KeyboardShortcut.FromPersistedString("Ctrl+Shift+.");
    private static readonly KeyboardShortcut DefaultStreamingShortcut = KeyboardShortcut.FromPersistedString("Ctrl+Shift+Space");

    public KeyboardShortcut ToggleShortcut
    {
        get => GetShortcutOrDefault(_settings.ToggleShortcut, DefaultToggleShortcut);
        set
        {
            string normalized = value.ToPersistedString();
            if (_settings.ToggleShortcut != normalized)
            {
                _settings.ToggleShortcut = normalized;
                Save();
                NotifySettingsChanged();
            }
        }
    }

    public KeyboardShortcut CancelShortcut
    {
        get => GetShortcutOrDefault(_settings.CancelShortcut, DefaultCancelShortcut);
        set
        {
            string normalized = value.ToPersistedString();
            if (_settings.CancelShortcut != normalized)
            {
                _settings.CancelShortcut = normalized;
                Save();
                NotifySettingsChanged();
            }
        }
    }

    public KeyboardShortcut ChangeModeShortcut
    {
        get => GetShortcutOrDefault(_settings.ChangeModeShortcut, DefaultChangeModeShortcut);
        set
        {
            string normalized = value.ToPersistedString();
            if (_settings.ChangeModeShortcut != normalized)
            {
                _settings.ChangeModeShortcut = normalized;
                Save();
                NotifySettingsChanged();
            }
        }
    }

    public KeyboardShortcut StreamingShortcut
    {
        get => GetShortcutOrDefault(_settings.StreamingShortcut, DefaultStreamingShortcut);
        set
        {
            string normalized = value.ToPersistedString();
            if (_settings.StreamingShortcut != normalized)
            {
                _settings.StreamingShortcut = normalized;
                Save();
                NotifySettingsChanged();
            }
        }
    }

    public PushToTalkSettings PushToTalk
    {
        get => _settings.PushToTalk ?? new PushToTalkSettings();
        set
        {
            _settings.PushToTalk = new PushToTalkSettings
            {
                Mode = value.Mode,
                Modifier = value.Modifier,
                DoublePressLock = value.DoublePressLock,
                CustomShortcut = value.CustomShortcut?.Clone()
            };
            Save();
            NotifySettingsChanged();
        }
    }

    private void ApplyDefaults()
    {
        _settings.Version = Math.Max(_settings.Version, 1);

        // STORAGE DEFAULTS
        if (string.IsNullOrWhiteSpace(_settings.RecordingsFolder))
        {
            // Existing users keep legacy LocalAppData\Audio; new installs go to Documents
            var legacyFolder = GetLegacyAudioFolder();
            _settings.RecordingsFolder = _settingsFileExists || Directory.Exists(legacyFolder)
                ? legacyFolder
                : GetDefaultRecordingsFolder();
        }

        // v1.6 -> next-release one-time migration: 1.6 hard-disabled M4A (its getter returned false)
        // but still persisted "StoreAsM4A": true. HEAD now honors the stored value, which would
        // silently enable AAC re-encoding + original-WAV deletion for every upgrader. Existing installs
        // written by settings version < 3 never made a real choice here (the 1.6 setter was a no-op),
        // so reset them to WAV; users can still opt in afterward. New installs keep the M4A-on default.
        if (_settingsFileExists && _settings.Version < 3)
        {
            _settings.StoreAsM4A = false;
        }
        _settings.StoreAsM4A ??= _settingsFileExists ? false : true;
        _settings.UserChoseAlternateStorage ??= false;

        // FIRST-RUN ONBOARDING
        // A genuine fresh install has no settings.json yet and is born owing the
        // flow; every pre-existing file defaults to false. No LatestSettingsVersion
        // bump: the ??= is already correct for both old and new files.
        //
        // Consequence the verification path depends on: settings.json lives under
        // AppPaths.AppDataRoot, so a scratch profile pointed at by
        // HYPERWHISPER_WINDOWS_APPDATA_ROOT has no settings file and is therefore
        // born with OnboardingPending == true.
        _settings.OnboardingPending ??= !_settingsFileExists;

        // GENERAL DEFAULTS
        _settings.AutoPasteEnabled ??= true;
        _settings.KeepMicrophoneWarm ??= false;
        _settings.MediaControlMode = NormalizeMediaControlMode(_settings.MediaControlMode);

        // OUTPUT DEFAULTS
        _settings.RemoveFillerWords ??= true;

        // APPEARANCE DEFAULTS
        _settings.ThemeMode ??= (int)Models.ThemeMode.System;

        _settings.ToggleShortcut ??= DefaultToggleShortcut.ToPersistedString();
        _settings.CancelShortcut ??= DefaultCancelShortcut.ToPersistedString();
        _settings.ChangeModeShortcut ??= DefaultChangeModeShortcut.ToPersistedString();
        _settings.StreamingShortcut ??= DefaultStreamingShortcut.ToPersistedString();
        // Quick Capture has no default chord (macOS parity): unassigned is "".
        _settings.QuickCaptureShortcut ??= string.Empty;

        // #2114: a bare typing key (Tab, K, Shift+Tab) or a single bare modifier saved
        // by an older build would otherwise be registered as a live global shortcut.
        // Reset it to the role's default at load, before anything registers it.
        _settings.ToggleShortcut = ResetIfUnsafe("Toggle", _settings.ToggleShortcut);
        _settings.CancelShortcut = ResetIfUnsafe("Cancel", _settings.CancelShortcut);
        _settings.ChangeModeShortcut = ResetIfUnsafe("ChangeMode", _settings.ChangeModeShortcut);
        _settings.StreamingShortcut = ResetIfUnsafe("Streaming", _settings.StreamingShortcut);
        _settings.QuickCaptureShortcut = ResetIfUnsafe("QuickCapture", _settings.QuickCaptureShortcut);

        // STREAMING DEFAULTS
        _settings.StreamingEnabled ??= false;
        _settings.StreamingProvider = Models.StreamingTranscriptionProviderExtensions.IsValidStorageValue(_settings.StreamingProvider)
            ? _settings.StreamingProvider
            : Models.StreamingTranscriptionProvider.HyperWhisperCloud.StorageValue();
        _settings.StreamingLanguage = string.IsNullOrWhiteSpace(_settings.StreamingLanguage) ? "en" : _settings.StreamingLanguage;

        // Migrate removed Deepgram model IDs (2026-05 catalog cleanup) to
        // nova-3-general. Anything that isn't nova-3-medical collapses to
        // nova-3-general — log when we actually rewrite a known legacy ID
        // (i.e. the alias map maps it to something different from itself).
        var storedDeepgram = _settings.StreamingDeepgramModel;
        var migratedDeepgram = storedDeepgram is "nova-3-medical" ? "nova-3-medical" : "nova-3-general";
        if (!string.IsNullOrWhiteSpace(storedDeepgram)
            && !string.Equals(storedDeepgram, migratedDeepgram, StringComparison.Ordinal)
            && !string.Equals(
                CloudTranscriptionModels.ResolveDeepgramModelAlias(storedDeepgram!),
                storedDeepgram,
                StringComparison.OrdinalIgnoreCase))
        {
            LoggingService.Info(
                $"SettingsService: Migrated removed Deepgram streaming model '{storedDeepgram}' to '{migratedDeepgram}'");
        }
        _settings.StreamingDeepgramModel = migratedDeepgram;
        _settings.StreamingFastFormatting ??= true;

        // Migrate old defaults to Ctrl+Shift+. (Ctrl+Shift+M conflicts with Teams, etc.)
        if (_settings.ChangeModeShortcut is "Ctrl+Alt+M" or "Ctrl+Shift+M")
        {
            _settings.ChangeModeShortcut = DefaultChangeModeShortcut.ToPersistedString();
        }
        _settings.PushToTalk ??= new PushToTalkSettings();

        // Migrate Ctrl PTT modifier — Ctrl conflicts with too many system shortcuts
        if (string.Equals(_settings.PushToTalk.Modifier, "Ctrl", StringComparison.OrdinalIgnoreCase))
            _settings.PushToTalk.Modifier = "LeftAlt";

        _settings.PushToTalk = ResetPushToTalkIfUnsafe(_settings.PushToTalk);

        _settings.Version = LatestSettingsVersion;
    }

    /// <summary>
    /// #2139, the push-to-talk half of #2114: a stored custom key the recorder would
    /// refuse (bare Tab, K, a single bare modifier) must not reach the hook. Push-to-talk
    /// has no per-role default, so Ray (inbox #1811) turns it OFF: a fresh
    /// <see cref="PushToTalkSettings"/>, as <see cref="ResetShortcutsToDefaults"/> does.
    /// A custom key that is stored but not live (Mode is not Custom) is only cleared,
    /// so a working Modifier push-to-talk is not switched off.
    /// </summary>
    private static PushToTalkSettings ResetPushToTalkIfUnsafe(PushToTalkSettings ptt)
    {
        if (ptt.CustomShortcut is not { } custom
            || !ShortcutValidationService.IsUnsafeStoredActionShortcut(custom))
            return ptt;

        if (ptt.Mode != PushToTalkMode.Custom)
        {
            LoggingService.Warn(
                $"SettingsService: Push-to-talk custom key from settings.json ({custom.ToDisplayString()}) would fire while the user types. Cleared it; push-to-talk mode {ptt.Mode} is unchanged.");
            ptt.CustomShortcut = null;
            return ptt;
        }

        LoggingService.Warn(
            $"SettingsService: Push-to-talk custom key from settings.json ({custom.ToDisplayString()}) would fire while the user types. Push-to-talk is turned off.");
        return new PushToTalkSettings();
    }

    private static KeyboardShortcut GetShortcutOrDefault(string? stored, KeyboardShortcut fallback)
    {
        return string.IsNullOrWhiteSpace(stored) ? fallback.Clone() : KeyboardShortcut.FromPersistedString(stored);
    }

    /// <summary>
    /// The default for one of the action roles ("Toggle", "Cancel", "ChangeMode",
    /// "Streaming", "QuickCapture"). Quick Capture has no default chord (macOS
    /// ships it unassigned too), so its default is empty.
    /// </summary>
    internal static KeyboardShortcut DefaultActionShortcut(string role) => role switch
    {
        "Toggle" => DefaultToggleShortcut.Clone(),
        "Cancel" => DefaultCancelShortcut.Clone(),
        "ChangeMode" => DefaultChangeModeShortcut.Clone(),
        "Streaming" => DefaultStreamingShortcut.Clone(),
        "QuickCapture" => new KeyboardShortcut(),
        _ => throw new ArgumentException($"Unknown shortcut role '{role}'", nameof(role)),
    };

    /// <summary>
    /// <paramref name="shortcut"/>, or the role's default when it must not be a live
    /// global shortcut (<see cref="ShortcutValidationService.IsUnsafeStoredActionShortcut"/>).
    /// Settings load and backup import both go through this (#2114).
    /// </summary>
    internal static KeyboardShortcut SafeActionShortcut(string role, KeyboardShortcut shortcut, string source)
    {
        if (!ShortcutValidationService.IsUnsafeStoredActionShortcut(shortcut)) return shortcut;

        var fallback = DefaultActionShortcut(role);
        LoggingService.Warn(
            $"SettingsService: {role} shortcut from {source} ({shortcut.ToDisplayString()}) would fire while the user types. Reset to the default ({fallback.ToDisplayString()}).");
        return fallback;
    }

    // Writes back only when the value is unsafe, so a valid stored string keeps its
    // exact spelling.
    private static string? ResetIfUnsafe(string role, string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored)) return stored;
        var shortcut = KeyboardShortcut.FromPersistedString(stored);
        var safe = SafeActionShortcut(role, shortcut, "settings.json");
        return ReferenceEquals(safe, shortcut) ? stored : safe.ToPersistedString();
    }

    public void ResetShortcutsToDefaults()
    {
        _settings.ToggleShortcut = DefaultToggleShortcut.ToPersistedString();
        _settings.CancelShortcut = DefaultCancelShortcut.ToPersistedString();
        _settings.ChangeModeShortcut = DefaultChangeModeShortcut.ToPersistedString();
        _settings.StreamingShortcut = DefaultStreamingShortcut.ToPersistedString();
        _settings.QuickCaptureShortcut = string.Empty;
        _settings.PushToTalk = new PushToTalkSettings();
        Save();
        NotifySettingsChanged();
    }
}
