using HyperWhisper.Data.Entities;
using HyperWhisper.ModelManagement;
using HyperWhisper.TranscriptionRouting;

namespace HyperWhisper.Linux;

/// <summary>
/// What still uses a local model, so the Model Library can refuse to delete it, and the macOS
/// "Cannot Delete Model" text for it (ModelLibraryView.swift <c>removalBlocker</c> and
/// <c>showCannotDeleteAlertIfNeeded</c>). Each mode resolves its model the way the Linux runtime
/// loads it.
/// </summary>
internal static class LinuxModelInUse
{
    /// <param name="savedModes">The user's modes. They are listed by name, and win over a request.</param>
    /// <param name="requestModes">The modes of the Local API requests still running.</param>
    /// <returns>The alert's text, or null when nothing uses the model.</returns>
    public static string? Message(
        ManagedModel model,
        IEnumerable<Mode> savedModes,
        IEnumerable<Mode> requestModes,
        string modelsDirectory,
        Func<string, string> localize)
    {
        var names = savedModes.Where(mode => Uses(mode, model, modelsDirectory))
            .Select(mode => string.Format(
                localize("linux.models.delete.inUse.mode"),
                string.IsNullOrWhiteSpace(mode.Name) ? localize("linux.models.delete.inUse.unnamed") : mode.Name))
            .ToList();
        if (names.Count != 0)
            return string.Format(
                localize(model.Kind == ManagedModelKind.LocalLlm
                    ? "linux.models.delete.inUse.cleanup" : "linux.models.delete.inUse.voice"),
                string.Join('\n', names));
        return requestModes.Any(mode => Uses(mode, model, modelsDirectory))
            ? localize("linux.models.delete.inUse.localApi") : null;
    }

    private static bool Uses(Mode mode, ManagedModel model, string modelsDirectory)
    {
        if (model.Kind == ManagedModelKind.LocalLlm)
            return LinuxPostProcessingRouter.RunsLocally(mode)
                && string.Equals(mode.LocalPostProcessingModel, model.StorageName, StringComparison.OrdinalIgnoreCase);

        if (string.Equals(mode.ProviderType, "cloud", StringComparison.OrdinalIgnoreCase)) return false;
        var parakeet = string.Equals(mode.LocalEngine, "parakeet", StringComparison.OrdinalIgnoreCase);
        if (parakeet != (model.Kind == ManagedModelKind.Parakeet)) return false;
        if (parakeet) return ParakeetDaemonTranscriber.FindModel(mode.LocalParakeetModel)?.Id == model.Id;

        // A mode that names no Whisper model runs the first file in the models folder.
        var id = LinuxLocalWhisperTranscriber.ModelId(mode);
        return string.IsNullOrWhiteSpace(id)
            ? LinuxLocalWhisperTranscriber.DefaultModelFileName(modelsDirectory) == model.StorageName
            : string.Equals(id.Trim(), model.Id, StringComparison.OrdinalIgnoreCase);
    }
}
