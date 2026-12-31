namespace HyperWhisper.Services;

internal enum LocalTextModelStep { Nothing, Load, Unload }

/// <summary>
/// When the on-device clean-up model is loaded and freed (macOS prepareLocalRuntime): it loads
/// as soon as a mode that needs it is selected, and leaves memory when none does.
/// </summary>
internal static class LocalTextModelPreload
{
    /// <param name="modelPath">The downloaded model the selected mode cleans up with, else null.</param>
    /// <param name="loadedPath">The model in memory, else null.</param>
    /// <param name="neededByDictation">A dictation under way still has to use the loaded model.</param>
    /// <param name="lowMemory">Windows is short of memory now.</param>
    internal static LocalTextModelStep Next(
        string? modelPath, string? loadedPath, bool neededByDictation, bool lowMemory)
    {
        if (neededByDictation) return LocalTextModelStep.Nothing;
        if (modelPath == null)
            return loadedPath == null ? LocalTextModelStep.Nothing : LocalTextModelStep.Unload;
        if (string.Equals(modelPath, loadedPath, StringComparison.OrdinalIgnoreCase))
            return LocalTextModelStep.Nothing;
        return lowMemory ? LocalTextModelStep.Nothing : LocalTextModelStep.Load;
    }
}
