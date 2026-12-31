using HyperWhisper.Data.Entities;
using HyperWhisper.ModelManagement;

namespace HyperWhisper.PortableApplication.ModelLibrary;

/// <param name="ModeCount">How many of the restored modes name a model that is not on this computer.</param>
public sealed record MissingRestoredModels(int ModeCount, IReadOnlyList<ManagedModel> Models);

/// <summary>A backup carries modes and not the model files they use, so a restore can leave a mode without its model.</summary>
public static class RestoredLocalModels
{
    public static MissingRestoredModels Missing(IEnumerable<Mode> restored, Func<ManagedModel, bool> isInstalled)
    {
        ArgumentNullException.ThrowIfNull(restored);
        ArgumentNullException.ThrowIfNull(isInstalled);
        var missing = new List<ManagedModel>();
        var modes = 0;
        foreach (var mode in restored)
        {
            var needed = ModelsOf(mode).Where(model => !isInstalled(model)).ToArray();
            if (needed.Length == 0) continue;
            modes++;
            missing.AddRange(needed.Where(model => missing.All(item => item.Id != model.Id)));
        }
        return new(modes, missing);
    }

    // A model id this computer's catalog does not know (Apple's own engine, say) has nothing to download.
    private static IEnumerable<ManagedModel> ModelsOf(Mode mode)
    {
        if (!string.Equals(mode.ProviderType, "cloud", StringComparison.OrdinalIgnoreCase))
        {
            var parakeet = string.Equals(mode.LocalEngine, "parakeet", StringComparison.OrdinalIgnoreCase);
            var id = parakeet && !string.IsNullOrWhiteSpace(mode.LocalParakeetModel) ? mode.LocalParakeetModel : mode.Model;
            if (Find(id, ManagedModelKind.Whisper, ManagedModelKind.Parakeet) is { } voice) yield return voice;
        }
        if (mode.PostProcessingMode == 2
            && string.Equals(mode.PostProcessingProvider, "local_llm", StringComparison.OrdinalIgnoreCase)
            && Find(string.IsNullOrWhiteSpace(mode.LocalPostProcessingModel) ? mode.LanguageModel : mode.LocalPostProcessingModel,
                ManagedModelKind.LocalLlm) is { } language)
            yield return language;
    }

    private static ManagedModel? Find(string? id, params ManagedModelKind[] kinds) =>
        PortableModelCatalog.All.FirstOrDefault(model => kinds.Contains(model.Kind)
            && string.Equals(model.Id, id?.Trim(), StringComparison.Ordinal));
}
