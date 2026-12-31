using HyperWhisper.Models;
using HyperWhisper.Utilities;

namespace HyperWhisper.Services;

/// <summary>The local speech models that are on disk and that this PC can run.</summary>
internal static class InstalledSpeechModels
{
    /// <summary>
    /// Parakeet v3 first and the rest of its family next, then Whisper from small to large:
    /// the order the macOS editor picks a new mode's model in.
    /// </summary>
    internal static List<InstalledSpeechModel> InPickerOrder()
    {
        var installed = new List<InstalledSpeechModel>();
        if (PlatformHelper.SupportsParakeetTranscription)
        {
            var parakeet = new ParakeetModelService();
            installed.AddRange(ParakeetModelInfo.AllModels
                .Where(parakeet.IsModelDownloaded)
                .OrderByDescending(model => model.Id == "parakeet-v3")
                .Select(model => new InstalledSpeechModel("parakeet", model.Id, model.IsEnglishOnly)));
        }
        if (PlatformHelper.SupportsWhisperTranscription)
        {
            var whisper = new WhisperModelService();
            installed.AddRange(WhisperModelInfo.AllModels
                .Where(whisper.IsModelDownloaded)
                .Select(model => new InstalledSpeechModel("whisper", model.Type, model.IsEnglishOnly)));
        }
        return installed;
    }
}
