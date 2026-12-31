using HyperWhisper.Data.Entities;

namespace HyperWhisper.Services.FileJobs;

/// <summary>
/// Whether a dictation can run while a file is transcribed. The app keeps one on-device
/// speech model loaded, and loading another one would end the file's transcription.
/// </summary>
internal static class DictationBesideFile
{
    /// <summary>
    /// True when one of the two runs in the cloud, or both use the model that is loaded. Two
    /// jobs on one model take turns in the engine.
    /// </summary>
    internal static bool CanRun(Mode file, Mode dictation)
    {
        if (IsCloud(file) || IsCloud(dictation)) return true;
        if (IsParakeet(file) != IsParakeet(dictation)) return false;
        // The daemon starts for one model and one language.
        return IsParakeet(file)
            ? file.LocalParakeetModel == dictation.LocalParakeetModel && file.Language == dictation.Language
            : file.ModelType == dictation.ModelType;
    }

    private static bool IsCloud(Mode mode) =>
        string.Equals(mode.ProviderType, "cloud", StringComparison.OrdinalIgnoreCase);

    private static bool IsParakeet(Mode mode) => mode.LocalEngine == "parakeet";
}
