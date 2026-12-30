using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using HyperWhisper.Models;

namespace HyperWhisper.Services;

public partial class SettingsService
{
    // =========================================================================
    // CUSTOM ENDPOINTS
    // =========================================================================

    /// <summary>
    /// Gets or sets the list of custom OpenAI-compatible endpoints for post-processing.
    /// </summary>
    public List<CustomPostProcessingEndpoint> CustomEndpoints
    {
        get => _settings.CustomEndpoints ?? [];
        set
        {
            _settings.CustomEndpoints = value;
            Save();
            NotifySettingsChanged();
        }
    }

    /// <summary>
    /// The <see cref="CustomEndpoints"/> setter for a backup import, which has to know what
    /// settings.json holds afterwards. A failed save can still have replaced the file, so the
    /// file decides. Unless the answer is true, the old list is back in memory.
    /// </summary>
    /// <returns>
    /// true: settings.json holds <paramref name="endpoints"/>; false: it still holds the old
    /// list; null: neither could be confirmed.
    /// </returns>
    internal bool? SaveImportedCustomEndpoints(List<CustomPostProcessingEndpoint> endpoints)
    {
        bool? saved = true;
        lock (_ioLock)
        {
            var previous = _settings.CustomEndpoints;
            _settings.CustomEndpoints = endpoints;
            if (!TrySave())
            {
                var onDisk = ReadSavedCustomEndpoints();
                if (onDisk != JsonSerializer.Serialize(endpoints))
                {
                    _settings.CustomEndpoints = previous;
                    saved = onDisk == JsonSerializer.Serialize(previous ?? []) ? false : null;
                }
            }
        }

        if (saved == true) NotifySettingsChanged();
        return saved;
    }

    /// <summary>The custom endpoints in settings.json as JSON, null when the file cannot be read.</summary>
    private static string? ReadSavedCustomEndpoints()
    {
        try
        {
            return JsonSerializer.Deserialize<SettingsData>(File.ReadAllText(SettingsFilePath)) is { } saved
                ? JsonSerializer.Serialize(saved.CustomEndpoints ?? [])
                : null;
        }
        catch (Exception ex)
        {
            LoggingService.Warn($"SettingsService: Could not read the saved custom endpoints: {SentryService.RedactUserIdentifiers(ex.Message)}");
            return null;
        }
    }
}
