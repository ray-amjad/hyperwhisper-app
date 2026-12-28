using System.Reflection;
using System.Text.Json;
using HyperWhisper.SharedCore;

namespace HyperWhisper.CloudPostProcessing;

public sealed record PostProcessingModel(string Id, string DisplayName);

/// <summary>
/// Linux BYOK registry. The rows are the shared core's (<c>hw_catalog::pp_model_list</c>),
/// read from <c>shared-conformance/pp-model-list.json</c> (<c>order.linux</c>); Windows and
/// macOS build their pickers from the same function. To add a model, edit that file.
/// </summary>
public static class PostProcessingModelCatalog
{
    private static readonly IReadOnlyDictionary<CloudPostProcessingProvider, PostProcessingModel[]> Models =
        SharedCoreBridge.PostProcessingModelRows(PostProcessingRedirectHead.Linux)
            .Select(row => (Provider: ToProvider(row.Provider), Model: new PostProcessingModel(row.Id, row.DisplayName)))
            .Where(item => item.Provider is not null)
            .GroupBy(item => item.Provider!.Value)
            .ToDictionary(group => group.Key, group => group.Select(item => item.Model).ToArray());

    // The shared list names providers by their macOS raw value. HyperWhisper Cloud and
    // custom endpoints have no BYOK rows.
    private static CloudPostProcessingProvider? ToProvider(string provider) => provider switch
    {
        "openai" => CloudPostProcessingProvider.OpenAi,
        "anthropic" => CloudPostProcessingProvider.Anthropic,
        "groq" => CloudPostProcessingProvider.Groq,
        "grok" => CloudPostProcessingProvider.Grok,
        "gemini" => CloudPostProcessingProvider.Gemini,
        "cerebras" => CloudPostProcessingProvider.Cerebras,
        "mistral" => CloudPostProcessingProvider.Mistral,
        _ => null,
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
