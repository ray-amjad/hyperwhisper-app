using System.Reflection;
using System.Text.Json;
using HyperWhisper.SharedCore;

namespace HyperWhisper.CloudPostProcessing;

public sealed record PostProcessingModel(string Id, string DisplayName);

/// <summary>Linux BYOK registry kept at feature parity with the Windows model picker.</summary>
public static class PostProcessingModelCatalog
{
    private static readonly IReadOnlyDictionary<CloudPostProcessingProvider, PostProcessingModel[]> Models =
        new Dictionary<CloudPostProcessingProvider, PostProcessingModel[]>
        {
            [CloudPostProcessingProvider.OpenAi] =
            [
                new("gpt-5.6-luna", "GPT-5.6 Luna"), new("gpt-6-luna", "GPT-6 Luna"),
                new("gpt-5.2", "GPT-5.2"), new("gpt-5.4-mini", "GPT-5.4 Mini"),
                new("gpt-5.4", "GPT-5.4"),
            ],
            [CloudPostProcessingProvider.Anthropic] =
            [
                new("claude-haiku-5-5", "Claude Haiku 5.5"), new("claude-sonnet-5-5", "Claude Sonnet 5.5"),
                new("claude-sonnet-4-6", "Claude 4.6 Sonnet"), new("claude-sonnet-5", "Claude Sonnet 5"),
            ],
            [CloudPostProcessingProvider.Groq] =
            [
                new("openai/gpt-oss-120b", "GPT OSS 120B"), new("openai/gpt-oss-20b", "GPT OSS 20B"),
                new("qwen/qwen3.8-27b", "Qwen 3.8 27B"),
            ],
            [CloudPostProcessingProvider.Grok] =
            [new("grok-4.3", "Grok 4.3"), new("grok-4.5", "Grok 4.5"), new("grok-4.6", "Grok 4.6")],
            [CloudPostProcessingProvider.Gemini] =
            [
                // 3.8 Flash first: ResolveModel falls back to the first row (matches macOS's default).
                new("gemini-3.8-flash", "Gemini 3.8 Flash"), new("gemini-3.6-flash", "Gemini 3.6 Flash"),
                new("gemini-2.5-flash-lite", "Gemini 2.5 Flash Lite"), new("gemini-3.5-flash-lite", "Gemini 3.5 Flash Lite"),
                new("gemini-3.1-pro-preview", "Gemini 3.1 Pro"),
            ],
            [CloudPostProcessingProvider.Cerebras] =
            [new("gpt-oss-120b", "GPT OSS 120B"), new("qwen-3.8-27b", "Qwen 3.8 27B")],
            [CloudPostProcessingProvider.Mistral] =
            [new("mistral-small-latest", "Mistral Small"), new("mistral-medium-3-5", "Mistral Medium 3.5")],
        };

    public static IReadOnlyList<PostProcessingModel> ForProvider(CloudPostProcessingProvider provider) =>
        Models.TryGetValue(provider, out var models) ? models : [];

    public static string? ResolveModel(CloudPostProcessingProvider provider, string? model)
    {
        var available = ForProvider(provider);
        if (available.Count == 0) return null;
        var migrated = Migrate(model?.Trim());
        return available.FirstOrDefault(item => string.Equals(item.Id, migrated, StringComparison.Ordinal))?.Id
            ?? available[0].Id;
    }

    // The retired-id table is the shared core's (hw_catalog::model_redirect), read from
    // shared-conformance/pp-model-redirect-vectors.json. Kept as a private method because
    // HyperWhisper.CloudPostProcessing.Tests replays the vectors through it by name.
    private static string? Migrate(string? model) =>
        SharedCoreBridge.MigratePostProcessingModelId(model, PostProcessingRedirectHead.Linux);
}

internal sealed class HyperWhisperCloudCatalog
{
    public CloudCatalogProvider[] Providers { get; init; } = [];

    public static HyperWhisperCloudCatalog Load()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(
            "HyperWhisper.CloudPostProcessing.cloud-pp-catalog.json");
        if (stream is null) return new();
        try
        {
            return JsonSerializer.Deserialize<HyperWhisperCloudCatalog>(stream,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new();
        }
        catch (JsonException)
        {
            return new();
        }
    }

    public (string ProviderHeader, string ModelHeader, string Label)? Resolve(string? storageValue)
    {
        var pieces = storageValue?.Trim().Split(':', 2);
        var provider = pieces is { Length: 2 }
            ? Providers.FirstOrDefault(item => item.Enabled != false && item.Id == pieces[0])
            : null;
        // Preserve the existing Windows/macOS migration behavior for empty or
        // unknown persisted values. Fresh modes explicitly store the currently
        // recommended catalog model, so this only affects legacy/corrupt data.
        provider ??= Providers.FirstOrDefault(item => item.Enabled != false && item.Id == "grok")
            ?? Providers.FirstOrDefault(item => item.Enabled != false && item.IsRecommended == true)
            ?? Providers.FirstOrDefault(item => item.Enabled != false);
        if (provider is null || string.IsNullOrWhiteSpace(provider.LlmProvider)) return null;
        var model = pieces is { Length: 2 }
            ? provider.Models.FirstOrDefault(item => item.Enabled != false && item.Id == pieces[1])
            : null;
        model ??= provider.Models.FirstOrDefault(item => item.Enabled != false && item.IsDefault)
            ?? provider.Models.FirstOrDefault(item => item.Enabled != false);
        if (model is null || string.IsNullOrWhiteSpace(model.Id)) return null;
        return (provider.LlmProvider, model.LlmModelHeader ?? model.Id, $"HyperWhisper Cloud · {provider.DisplayName} · {model.DisplayName}");
    }
}

internal sealed class CloudCatalogProvider
{
    public string Id { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public string LlmProvider { get; init; } = "";
    public bool? Enabled { get; init; }
    public bool? IsRecommended { get; init; }
    public CloudCatalogModel[] Models { get; init; } = [];
}

internal sealed class CloudCatalogModel
{
    public string Id { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public string? LlmModelHeader { get; init; }
    public bool? Enabled { get; init; }
    public bool IsDefault { get; init; }
}
