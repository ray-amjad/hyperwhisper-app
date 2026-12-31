using System.Text.Json;

namespace HyperWhisper.PortableApplication;

/// <summary>
/// The models a local server says it has: Ollama's <c>/api/tags</c> and LM Studio's OpenAI-compatible
/// <c>/models</c>. macOS is the reference (LocalModelFetcher.swift).
/// </summary>
public static class LocalModelList
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private const int MaxAnswerBytes = 4 * 1024 * 1024;

    /// <summary>Asks <paramref name="url"/> for its models, in the server's order.</summary>
    /// <returns>The names, or null when the server is away, refuses or answers something else.</returns>
    public static async Task<IReadOnlyList<string>?> FetchAsync(
        HttpClient client, string url, string? apiKey, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var address) || address.Scheme is not ("http" or "https")) return null;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(Timeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            if (!string.IsNullOrWhiteSpace(apiKey)) request.Headers.Authorization = new("Bearer", apiKey.Trim());
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token);
            if (!response.IsSuccessStatusCode) return null;
            await response.Content.LoadIntoBufferAsync(MaxAnswerBytes, limit.Token);
            return Names(await response.Content.ReadAsStringAsync(limit.Token));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return null; }
        catch (Exception exception) when (exception is HttpRequestException or IOException or FormatException) { return null; }
    }

    /// <summary>Reads <c>{"models":[{"name"}]}</c> or <c>{"data":[{"id"}]}</c>. Null for any other body.</summary>
    internal static IReadOnlyList<string>? Names(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement is not { ValueKind: JsonValueKind.Object } root) return null;
            var (rows, field) = root.TryGetProperty("models", out var models) ? (models, "name")
                : root.TryGetProperty("data", out var data) ? (data, "id") : default;
            if (field is null || rows.ValueKind != JsonValueKind.Array) return null;
            return [.. rows.EnumerateArray()
                .Select(row => row.ValueKind == JsonValueKind.Object && row.TryGetProperty(field, out var name)
                    && name.ValueKind == JsonValueKind.String ? name.GetString() : null)
                .Where(name => !string.IsNullOrWhiteSpace(name)).Select(name => name!).Distinct(StringComparer.Ordinal)];
        }
        catch (JsonException) { return null; }
    }
}
