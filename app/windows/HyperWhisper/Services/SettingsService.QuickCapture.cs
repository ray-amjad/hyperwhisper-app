using HyperWhisper.Models;

namespace HyperWhisper.Services;

/// <summary>
/// Quick Capture (macOS parity, SettingsManager.quickCapture*): a shortcut that
/// records from anywhere and saves the transcript to a new text file instead of
/// pasting it. Off by default, and the shortcut has no default chord, as on macOS,
/// so it cannot collide with an app the user already has.
/// </summary>
public partial class SettingsService
{
    public bool QuickCaptureEnabled
    {
        get => _settings.QuickCaptureEnabled ?? false;
        set
        {
            if ((_settings.QuickCaptureEnabled ?? false) == value) return;
            _settings.QuickCaptureEnabled = value;
            Save();
            LoggingService.Debug($"SettingsService: QuickCaptureEnabled set to: {value}");
            NotifySettingsChanged();
        }
    }

    /// <summary>Empty (unassigned) until the user records one.</summary>
    public KeyboardShortcut QuickCaptureShortcut
    {
        get => KeyboardShortcut.FromPersistedString(_settings.QuickCaptureShortcut);
        set
        {
            var normalized = value.ToPersistedString();
            if ((_settings.QuickCaptureShortcut ?? string.Empty) == normalized) return;
            _settings.QuickCaptureShortcut = normalized;
            Save();
            NotifySettingsChanged();
        }
    }

    /// <summary>
    /// The Mode a Quick Capture records with, as a Mode id. Empty means the
    /// selected mode at the moment the shortcut fires ("Selected mode").
    /// </summary>
    public string QuickCaptureModeId
    {
        get => _settings.QuickCaptureModeId ?? string.Empty;
        set
        {
            var normalized = value ?? string.Empty;
            if ((_settings.QuickCaptureModeId ?? string.Empty) == normalized) return;
            _settings.QuickCaptureModeId = normalized;
            Save();
            NotifySettingsChanged();
        }
    }

    /// <summary>
    /// The folder captures are saved to. Empty means the default,
    /// <see cref="QuickCaptureFileWriter.DefaultFolder"/>. A real user path, so it
    /// stays out of the backup snapshot (see BuildBackupSettingsSnapshot).
    /// </summary>
    public string QuickCaptureFolder
    {
        get => QuickCaptureFileWriter.ResolveFolder(_settings.QuickCaptureFolder);
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            if (_settings.QuickCaptureFolder == normalized) return;
            _settings.QuickCaptureFolder = normalized;
            Save();
            NotifySettingsChanged();
        }
    }
}
