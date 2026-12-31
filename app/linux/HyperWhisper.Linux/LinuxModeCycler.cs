using HyperWhisper.Data.Entities;

namespace HyperWhisper.Linux;

public static class LinuxModeCycler
{
    /// <param name="online">Without a network the modes that need one are passed over, as on macOS. Null
    /// when none is left.</param>
    public static Mode? Next(IEnumerable<Mode> modes, Mode? selected, bool online = true)
    {
        var ordered = modes
            .Where(mode => online || WorksOffline(mode))
            .OrderBy(mode => mode.SortOrder)
            .ThenBy(mode => mode.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(mode => mode.Id)
            .ToArray();
        if (ordered.Length == 0) return null;
        var current = selected is null ? -1 : Array.FindIndex(ordered, mode => mode.Id == selected.Id);
        return ordered[(current + 1 + ordered.Length) % ordered.Length];
    }

    /// <summary>Transcribed here, and cleaned up here or not at all (macOS isOfflineCapable).</summary>
    private static bool WorksOffline(Mode mode) =>
        !string.Equals(mode.ProviderType, "cloud", StringComparison.OrdinalIgnoreCase) && mode.PostProcessingMode != 1;
}
