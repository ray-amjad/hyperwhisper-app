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
    // This list defines all LLM models available for post-processing.
    // Models are grouped by provider and ordered by capability/cost.
    // =========================================================================

    /// <summary>
    /// All available language models for post-processing.
    /// </summary>
    public static readonly LanguageModelInfo[] AvailableModels =
    [
        // OpenAI Models
        // GPT-4.1 and GPT-5 series - text-focused models optimized for writing tasks
        new("gpt-5.6-luna", "GPT-5.6 Luna", PostProcessingProvider.OpenAI, "Latest generation, fastest"),
        new("gpt-6-luna", "GPT-6 Luna", PostProcessingProvider.OpenAI, "Newest generation, fast"),
        // gpt-4.1 / gpt-4.1-mini rows removed (#1907): OpenAI removes both 2027-01-14 (notice
        // 2026-10-14), and MigrateModelId sends them to gpt-6-luna, OpenAI's named replacement.
        // gpt-5 / gpt-5-mini / gpt-5-nano rows removed (#1018): OpenAI removes them
        // 2026-12-11, and MigrateModelId sends all 3 to gpt-5.6-luna.
        // gpt-5.1 / gpt-5.4-nano rows removed (#1209): OpenAI removes them 2027-04-01.
        new("gpt-5.2", "GPT-5.2", PostProcessingProvider.OpenAI, "Advanced flagship"),
        new("gpt-5.4-mini", "GPT-5.4 Mini", PostProcessingProvider.OpenAI, "Latest generation, balanced"),
        new("gpt-5.4", "GPT-5.4", PostProcessingProvider.OpenAI, "Latest generation, highest quality"),

        // Anthropic Models
        // Claude series - known for nuanced text understanding
        // claude-haiku-4-5 / claude-sonnet-4-5 rows removed (2026-10): MigrateModelId
        // sends both, and every older alias, to their 5.5 successors.
        new("claude-haiku-5-5", "Claude Haiku 5.5", PostProcessingProvider.Anthropic, "Fast and affordable"),
        new("claude-sonnet-5-5", "Claude Sonnet 5.5", PostProcessingProvider.Anthropic, "Latest Sonnet model, highest quality"),
        new("claude-sonnet-4-6", "Claude 4.6 Sonnet", PostProcessingProvider.Anthropic, "High quality, capable Sonnet model"),
        new("claude-sonnet-5", "Claude Sonnet 5", PostProcessingProvider.Anthropic, "Latest, most capable Sonnet model"),

        // Groq Models
        // Ultra-fast inference via specialized hardware
        new("openai/gpt-oss-120b", "GPT OSS 120B", PostProcessingProvider.Groq, "Fast, high quality"),
        new("openai/gpt-oss-20b", "GPT OSS 20B", PostProcessingProvider.Groq, "Fast, lightweight"),
        new("qwen/qwen3.8-27b", "Qwen 3.8 27B", PostProcessingProvider.Groq, "Latest Qwen, strong quality-to-speed ratio"),

        // xAI Grok Models
        new("grok-4.3", "Grok 4.3", PostProcessingProvider.Grok, "SpaceXAI Grok 4.3 with reasoning disabled for low-latency text enhancement"),
        new("grok-4.5", "Grok 4.5", PostProcessingProvider.Grok, "SpaceXAI Grok 4.5 with reasoning disabled for low-latency text enhancement"),
        new("grok-4.6", "Grok 4.6", PostProcessingProvider.Grok, "SpaceXAI Grok 4.6 with a 500k context window and reasoning disabled for low-latency text enhancement"),

        // Google Gemini Models
        // Fast and efficient models via OpenAI-compatible endpoint
        // gemini-3.5-flash / gemini-3.7-flash rows removed: Google deprecated both 2026-10-08
        // and routes them to 3.6 / 3.8 Flash; MigrateModelId does too. 3.8 Flash is first
        // because the first row is the provider default (matches macOS).
        new("gemini-3.8-flash", "Gemini 3.8 Flash", PostProcessingProvider.Gemini, "Latest flash model, frontier performance for agentic tasks"),
        new("gemini-3.6-flash", "Gemini 3.6 Flash", PostProcessingProvider.Gemini, "Capable flash model, frontier performance for agentic tasks"),
        // gemini-2.5-flash / gemini-2.5-pro rows removed: Google deprecated both 2026-11-02 and
        // routes them to 3.5 Flash Lite / 3.8 Flash from 2026-12-01; MigrateModelId does too.
        new("gemini-2.5-flash-lite", "Gemini 2.5 Flash Lite", PostProcessingProvider.Gemini, "Lightweight, fastest"),
        new("gemini-3.5-flash-lite", "Gemini 3.5 Flash Lite", PostProcessingProvider.Gemini, "Latest lightweight flash, fast and cost-efficient"),
        new("gemini-3.1-pro-preview", "Gemini 3.1 Pro", PostProcessingProvider.Gemini, "Latest pro-level intelligence"),
        // gemini-3.1-flash-lite row removed (#798): Google shuts it down 2027-05-07,
        // and MigrateModelId sends it to gemini-3.5-flash-lite.

        // Mistral Models
        // Fast, multilingual models via OpenAI-compatible endpoint
        new("mistral-small-latest", "Mistral Small", PostProcessingProvider.Mistral, "Fast, multilingual"),
        new("mistral-medium-3-5", "Mistral Medium 3.5", PostProcessingProvider.Mistral, "High quality, multilingual, balanced cost"),

        // Cerebras Models
        // Ultra-fast inference on custom silicon
        new("gpt-oss-120b", "GPT OSS 120B", PostProcessingProvider.Cerebras, "Fast, high quality"),
        new("qwen-3.8-27b", "Qwen 3.8 27B", PostProcessingProvider.Cerebras, "Fast, efficient general-purpose model"),

        // Local LLM Models
        // GGUF files managed by the local model catalog; IDs match the macOS local LLM model IDs.
        new("gemma-4-E2B-it-Q4_K_M.gguf", "Gemma 4 E2B (Q4)", PostProcessingProvider.LocalLlm, "Recommended lightweight local model"),
        new("gemma-4-E4B-it-Q4_K_M.gguf", "Gemma 4 E4B (Q4)", PostProcessingProvider.LocalLlm, "Balanced local model"),
        new("gemma-4-12b-it-Q4_K_M.gguf", "Gemma 4 12B (Q4)", PostProcessingProvider.LocalLlm, "Mid-size dense local model"),
        new("gemma-4-26B-A4B-it-UD-Q4_K_M.gguf", "Gemma 4 26B MoE (Q4)", PostProcessingProvider.LocalLlm, "Higher quality mixture-of-experts local model"),
        new("gemma-4-31B-it-Q4_K_M.gguf", "Gemma 4 31B Dense (Q4)", PostProcessingProvider.LocalLlm, "Highest quality dense local model"),
    ];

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
