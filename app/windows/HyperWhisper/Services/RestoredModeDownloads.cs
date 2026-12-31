using HyperWhisper.Data.Entities;
using HyperWhisper.Models;
using HyperWhisper.ViewModels;

namespace HyperWhisper.Services;

/// <summary><see cref="RestoredModeModels"/> with the real modes and the Model Library.</summary>
internal static class RestoredModeDownloads
{
    /// <summary>The library ids of the on-device models a mode uses: speech, then clean-up.</summary>
    internal static IReadOnlyCollection<string> LibraryIds(Mode mode)
    {
        var ids = new List<string>();
        if (MainViewModel.LocalLibraryModelId(mode) is { } speech) ids.Add(speech);
        if (MainViewModel.ModeUsesLocalLlmPostProcessing(mode)
            && PostProcessingService.ResolveModel(
                PostProcessingProvider.LocalLlm,
                PostProcessingService.SelectedModelId(mode, PostProcessingProvider.LocalLlm)) is { } cleanUp)
        {
            ids.Add($"local-llm-{LocalLlmModelInfo.GetByIdOrDefault(cleanUp.Id).Id}");
        }
        return ids;
    }

    /// <summary>What is missing, and the library rows to start. Reads the disk: call it off the UI thread.</summary>
    internal static (int ModeCount, IReadOnlyList<LibraryModel> Models) Find(IReadOnlyCollection<Mode> restored)
    {
        if (restored.Count == 0) return (0, []);

        var library = new ModelLibraryManager(
            new WhisperModelService(),
            new ParakeetModelService(),
            new LocalLlmModelService(),
            ApiKeyService.Instance,
            CloudProviderHealthService.Instance);
        var rows = library.Rebuild(new ApiKeyPresence([], []))
            .Where(row => row.LocationKind == LibraryModelLocationKind.Offline
                          && row.StatusKind == LibraryModelStatusKind.Downloadable
                          && !ModelDownloadService.Instance.IsDownloading(row.Id))
            .ToDictionary(row => row.Id);
        var missing = RestoredModeModels.Missing(restored.Select(LibraryIds), rows.Keys.ToHashSet());
        return (missing.ModeCount, missing.ModelIds.Select(id => rows[id]).ToList());
    }
}
