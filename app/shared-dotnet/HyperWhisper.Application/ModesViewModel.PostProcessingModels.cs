using HyperWhisper.SharedCore;

namespace HyperWhisper.PortableApplication.ViewModels;

// The clean-up models a mode can pick when it uses the user's own API key.
public sealed partial class ModesViewModel
{
    private static readonly ILookup<string, PostProcessingModelRow> PostProcessingRows =
        LoadFromCore(() => SharedCoreBridge.PostProcessingModelRows(PostProcessingRedirectHead.Linux))
            .ToLookup(row => row.Provider, StringComparer.OrdinalIgnoreCase);

    private static readonly Dictionary<string, IReadOnlyList<string>> PostProcessingModelIds =
        PostProcessingRows.ToDictionary(
            group => group.Key,
            group => (IReadOnlyList<string>)[.. group.Select(row => row.Id)],
            StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The chosen provider's models, from the list every platform reads. The same instance for a
    /// provider, so a bound picker keeps its selection.
    /// </summary>
    public IReadOnlyList<string> PostProcessingModels =>
        PostProcessingModelIds.GetValueOrDefault(_postProcessingProvider) ?? [];

    /// <summary>The picked row. Null writes come from a picker whose list is being replaced.</summary>
    public string? SelectedPostProcessingModel
    {
        get => ShowPostProcessingModelPanel ? _postProcessingModel : null;
        set { if (!string.IsNullOrEmpty(value) && ShowPostProcessingModelPanel) PostProcessingModel = value; }
    }

    /// <summary>The model's name, or the id itself when the shared list does not hold it.</summary>
    public static string PostProcessingModelLabel(string? id) =>
        PostProcessingRows.SelectMany(group => group)
            .FirstOrDefault(row => string.Equals(row.Id, id, StringComparison.OrdinalIgnoreCase))?.DisplayName
        ?? id ?? string.Empty;

    /// <summary>
    /// Keeps the model one the provider offers. A retired id becomes its successor and an unknown one
    /// the provider's first row, which is what the request sends for it anyway.
    /// </summary>
    private void NormalizePostProcessingModel()
    {
        var offered = PostProcessingModels;
        if (offered.Count == 0) return;
        var current = SharedCoreBridge.MigratePostProcessingModelId(_postProcessingModel.Trim(), PostProcessingRedirectHead.Linux);
        var next = offered.FirstOrDefault(id => string.Equals(id, current, StringComparison.OrdinalIgnoreCase)) ?? offered[0];
        // The list before the selection, as NormalizeCloudModel explains.
        Notify(nameof(PostProcessingModels));
        PostProcessingModel = next;
    }
}
