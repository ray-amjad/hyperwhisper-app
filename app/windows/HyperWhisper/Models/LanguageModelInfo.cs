// LANGUAGE MODEL INFO
// Metadata for available LLM models used in post-processing.
// Each model is associated with a provider and has display information.

using HyperWhisper.SharedCore;

namespace HyperWhisper.Models;

/// <summary>
/// Represents metadata for an LLM model available for post-processing.
/// Includes the model ID (for API calls), display name, provider, and description.
/// </summary>
public class LanguageModelInfo
{
    /// <summary>
    /// The model ID used in API requests (e.g., "gpt-5.6-luna", "claude-3-haiku-20240307").
    /// </summary>
    public string Id { get; }

    /// <summary>
    /// Human-readable name for UI display (e.g., "GPT-5.6 Luna", "Claude 3 Haiku").
    /// </summary>
    public string DisplayName { get; }

    /// <summary>
    /// The provider this model belongs to.
    /// </summary>
    public PostProcessingProvider Provider { get; }

    /// <summary>
    /// Short description of the model's characteristics (e.g., "Fast and affordable").
    /// </summary>
    public string Description { get; }

    public LanguageModelInfo(string id, string displayName, PostProcessingProvider provider, string description)
    {
        Id = id;
        DisplayName = displayName;
        Provider = provider;
        Description = description;
    }

    /// <summary>
    /// Returns the display name for use in ComboBox items.
    /// </summary>
    public override string ToString() => DisplayName;

    // =========================================================================
    // AVAILABLE MODELS
    // The rows are the shared core's (hw_catalog::pp_model_list), read from
    // shared-conformance/pp-model-list.json (order.windows); macOS and Linux build
    // their pickers from the same function. To add or retire a model, edit that file.
    // =========================================================================

    /// <summary>
    /// All available language models for post-processing, in picker order.
    /// </summary>
    public static readonly LanguageModelInfo[] AvailableModels =
        SharedCoreBridge.PostProcessingModelRows(PostProcessingRedirectHead.Windows)
            .Select(row => new LanguageModelInfo(
                row.Id,
                row.DisplayName,
                PostProcessingProviderExtensions.FromString(row.Provider),
                row.Description))
            .ToArray();

    /// <summary>
    /// Migrates legacy model IDs to current model IDs.
    /// Used for backward compatibility when loading saved mode settings.
    /// The table is the shared core's (hw_catalog::model_redirect), read from
    /// shared-conformance/pp-model-redirect-vectors.json; Windows gets its rows
    /// (including the Windows-only local .gguf rename). Null stays null.
    /// </summary>
    public static string? MigrateModelId(string? oldId)
        => SharedCoreBridge.MigratePostProcessingModelId(oldId, PostProcessingRedirectHead.Windows);

    /// <summary>
    /// Gets all models available for a specific provider.
    /// Used to populate the model dropdown when provider changes.
    /// </summary>
    public static LanguageModelInfo[] GetModelsForProvider(PostProcessingProvider provider) =>
        AvailableModels.Where(m => m.Provider == provider).ToArray();

    /// <summary>
    /// Finds a model by its ID.
    /// Used when loading saved mode settings.
    /// </summary>
    public static LanguageModelInfo? GetById(string? id) =>
        string.IsNullOrEmpty(id) ? null : AvailableModels.FirstOrDefault(m => m.Id == id);

    /// <summary>
    /// Gets the default model for a provider.
    /// Used when switching providers to auto-select a reasonable default.
    /// </summary>
    public static LanguageModelInfo? GetDefaultForProvider(PostProcessingProvider provider) =>
        GetModelsForProvider(provider).FirstOrDefault();
}
