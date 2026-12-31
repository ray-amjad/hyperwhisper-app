using System.Security.Cryptography;
using System.Text;
using HyperWhisper.PortableApplication.Persistence;

namespace HyperWhisper.PortableApplication.ViewModels;

// The inline custom OpenAI-compatible post-processing endpoint: its fields and its secure storage.
public sealed partial class ModesViewModel
{
    private string _customEndpointName = string.Empty;
    private string _customEndpointUrl = string.Empty;
    private string _customEndpointModel = string.Empty;
    private string _customEndpointApiKey = string.Empty;
    private Guid? _customEndpointId;

    public string CustomEndpointName { get => _customEndpointName; set => Set(ref _customEndpointName, value ?? string.Empty); }
    public string CustomEndpointUrl { get => _customEndpointUrl; set => Set(ref _customEndpointUrl, value ?? string.Empty); }
    public string CustomEndpointModel { get => _customEndpointModel; set => Set(ref _customEndpointModel, value ?? string.Empty); }
    public string CustomEndpointApiKey { get => _customEndpointApiKey; set => Set(ref _customEndpointApiKey, value ?? string.Empty); }

    // ---- the provider picker's rows: the built-in providers, the saved endpoints, then "add one" ----

    private const string CustomPrefix = "custom:";
    private const string NewCustomEndpoint = "custom";
    private static readonly string[] BuiltInPostProcessingProviders =
        ["hyperwhispercloud", "openai", "anthropic", "groq", "grok", "gemini", "cerebras", "mistral"];

    private IReadOnlyList<string> _postProcessingProviders = [.. BuiltInPostProcessingProviders, NewCustomEndpoint];

    /// <summary>
    /// Every saved endpoint is its own row, <c>custom:&lt;id&gt;</c>, the value a mode stores. The last
    /// row, <c>custom</c>, enters a new one. The same instance until the endpoints change.
    /// </summary>
    public IReadOnlyList<string> PostProcessingProviders => _postProcessingProviders;

    /// <summary>The picked row. Null writes come from a picker whose list is being replaced.</summary>
    public string? PostProcessingProviderRow
    {
        get => _postProcessingProviders.FirstOrDefault(row => string.Equals(row, _postProcessingProvider, StringComparison.OrdinalIgnoreCase));
        set { if (!string.IsNullOrEmpty(value)) PostProcessingProvider = value; }
    }

    private static string EndpointProvider(Guid id) => $"{CustomPrefix}{id:D}";

    private static Guid? EndpointId(string? provider) =>
        provider?.StartsWith(CustomPrefix, StringComparison.OrdinalIgnoreCase) == true
        && Guid.TryParse(provider[CustomPrefix.Length..], out var id) ? id : null;

    private bool UsesCustomEndpoint => _postProcessingProvider == NewCustomEndpoint || EndpointId(_postProcessingProvider) is not null;

    private IReadOnlyList<PortableCustomPostProcessingEndpoint> SavedEndpoints()
    {
        try { return _settings?.Get<PortableCustomPostProcessingEndpoint[]>("customEndpoints", []) ?? []; }
        catch (System.Text.Json.JsonException) { return []; } // The Model Library reports a damaged list.
    }

    /// <summary>The name of a saved endpoint's row, or null for a row that is not one.</summary>
    public string? CustomEndpointLabel(string? provider) => EndpointId(provider) is { } id
        ? SavedEndpoints().FirstOrDefault(item => item.Id == id)?.Name : null;

    private void RefreshPostProcessingProviders()
    {
        string[] rows = [.. BuiltInPostProcessingProviders, .. SavedEndpoints().Select(item => EndpointProvider(item.Id)), NewCustomEndpoint];
        if (rows.SequenceEqual(_postProcessingProviders, StringComparer.Ordinal)) return;
        _postProcessingProviders = rows;
        Notify(nameof(PostProcessingProviders));
    }

    /// <summary>The row a stored provider opens on. An endpoint that is gone opens on "add one".</summary>
    private string PickerProvider(string? stored) => EndpointId(stored) is { } id
        ? SavedEndpoints().Any(item => item.Id == id) ? EndpointProvider(id) : NewCustomEndpoint
        : stored ?? "openai";

    private bool ValidateCustomEndpoint()
    {
        // The URL and model rules come from the shared core (#282), the same
        // strict verdict the runtime and the Windows editor use. This method used
        // to spell out its own third variant of them.
        if (string.IsNullOrWhiteSpace(CustomEndpointName)
            || HyperWhisper.SharedCore.LlmPostProcessing.NormalizeCustomEndpoint(
                   CustomEndpointUrl ?? string.Empty, CustomEndpointModel ?? string.Empty).Status
               != HyperWhisper.SharedCore.PortableEndpointStatus.Valid)
        {
            Status.Failure("modes.custom_endpoint_invalid", "Enter a name, HTTP(S) endpoint URL without embedded credentials, and model.");
            return false;
        }
        if (_settings is null || _credentials is null)
        {
            Status.Failure("modes.custom_endpoint_unavailable", "Secure custom endpoint storage is unavailable.");
            return false;
        }
        return true;
    }

    private void PersistCustomEndpoint(Guid id)
    {
        var endpoints = (_settings!.Get<PortableCustomPostProcessingEndpoint[]>("customEndpoints", []) ?? []).ToList();
        var configured = new PortableCustomPostProcessingEndpoint(
            id, CustomEndpointName.Trim(), CustomEndpointUrl.Trim(), CustomEndpointModel.Trim());
        var index = endpoints.FindIndex(item => item.Id == id);
        // A test result stays only while everything it tested does.
        if (index >= 0 && endpoints[index] is var old && string.IsNullOrWhiteSpace(CustomEndpointApiKey)
            && old.EndpointUrl == configured.EndpointUrl && old.ModelName == configured.ModelName)
            configured = configured with { LastTestedAt = old.LastTestedAt, LastTestSuccess = old.LastTestSuccess };
        if (index < 0) endpoints.Add(configured); else endpoints[index] = configured;
        _settings.Set("customEndpoints", endpoints);
        if (!string.IsNullOrWhiteSpace(CustomEndpointApiKey))
        {
            var bytes = Encoding.UTF8.GetBytes(CustomEndpointApiKey.Trim());
            try
            {
                var saved = _credentials!.Write("HyperWhisper", $"CustomEndpoint_{id:D}", bytes);
                if (saved.IsFailure) throw new InvalidOperationException(saved.Error!.Message);
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        var persisted = _settings.Save();
        if (persisted.IsFailure) throw new InvalidOperationException(persisted.Error!.Message);
    }

    private void LoadCustomEndpoint(string? provider)
    {
        ClearCustomEndpointEditor();
        if (EndpointId(provider) is not { } id
            || SavedEndpoints().FirstOrDefault(item => item.Id == id) is not { } configured) return;
        _customEndpointId = id;
        CustomEndpointName = configured.Name;
        CustomEndpointUrl = configured.EndpointUrl;
        CustomEndpointModel = configured.ModelName;
    }

    /// <summary>
    /// Re-reads the selected mode's endpoint after the Model Library edited or deleted one. The fields
    /// are loaded when the mode is selected, so without this the next Save of that mode would write the
    /// old name and URL back, or bring a deleted endpoint back without its key.
    /// </summary>
    public void ReloadCustomEndpoint()
    {
        RefreshPostProcessingProviders();
        if (_isCreating || _selected is not { } mode) return;
        _loadingEditor = true;
        try
        {
            if (EndpointId(mode.PostProcessingProvider) is not null) PostProcessingProvider = PickerProvider(mode.PostProcessingProvider);
            LoadCustomEndpoint(mode.PostProcessingProvider);
        }
        finally { _loadingEditor = false; }
    }

    private void ClearCustomEndpointEditor()
    {
        _customEndpointId = null;
        CustomEndpointName = CustomEndpointUrl = CustomEndpointModel = CustomEndpointApiKey = string.Empty;
    }
}
