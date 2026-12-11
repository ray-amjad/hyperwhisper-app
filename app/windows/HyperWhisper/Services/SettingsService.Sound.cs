// SETTINGS SERVICE - SOUND SETTINGS
// Stores user preferences for sound effects during recording.

namespace HyperWhisper.Services;

public partial class SettingsService
{
    /// <summary>
    /// Whether to play sound effects when recording starts and stops.
    /// Default: true
    /// </summary>
    public bool EnableSoundEffects
    {
        get => _settings.EnableSoundEffects ?? true;
        set
        {
            if ((_settings.EnableSoundEffects ?? true) != value)
            {
                _settings.EnableSoundEffects = value;
                Save();
                LoggingService.Debug($"SettingsService: EnableSoundEffects set to: {value}");
                NotifySettingsChanged();
            }
        }
    }

    /// <summary>
    /// "Remove silence before transcription" (macOS <c>enableVAD</c>): a batch recording, file
    /// import or History retry of 30 s or more is transcribed from a copy with the silence
    /// removed. Streaming sessions are never trimmed.
    /// Default: true. macOS declares <c>@AppStorage("enableVAD") = false</c>, but
    /// <c>registerHyperWhisperDefaults()</c> registers <c>true</c> at launch, before any view
    /// reads it, and a registered default wins over the wrapper's, so a new Mac install has it on.
    /// </summary>
    public bool EnableVAD
    {
        get => _settings.EnableVAD ?? true;
        set
        {
            if ((_settings.EnableVAD ?? true) != value)
            {
                _settings.EnableVAD = value;
                Save();
                LoggingService.Debug($"SettingsService: EnableVAD set to: {value}");
                NotifySettingsChanged();
            }
        }
    }
}
