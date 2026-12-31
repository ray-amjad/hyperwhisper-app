using System.Text.Json;
using HyperWhisper.SharedCore;

namespace HyperWhisper.PortableApplication;

public enum EndpointTestOutcome { Answered, Refused, WrongFormat, TimedOut, Unreachable, Invalid }

/// <param name="Detail">The model's answer, the server's message or the rule's message. May be empty.</param>
/// <param name="Status">The HTTP status of a <see cref="EndpointTestOutcome.Refused"/> answer.</param>
public sealed record EndpointTestResult(EndpointTestOutcome Outcome, string Detail, int Status = 0)
{
    public bool Success => Outcome == EndpointTestOutcome.Answered;
}

/// <summary>
/// Sends the shared core's "say hello" request to an endpoint with the model the user entered, so a
/// pass means clean-up will work. macOS is the reference (CustomPostProcessingManager.testEndpoint).
/// </summary>
public static class CustomEndpointTest
{
    /// <summary>A local server may load the model first.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private const int MaxAnswerBytes = 4 * 1024 * 1024;

    public static async Task<EndpointTestResult> RunAsync(
        HttpClient client, string url, string model, string? apiKey, CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        // Judged like a recording: the button tests the request the app would really send.
        var verdict = LlmPostProcessing.ValidateExistingCustomEndpoint(url, model);
        if (!verdict.IsUsable) return new(EndpointTestOutcome.Invalid, verdict.Message ?? string.Empty);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout ?? Timeout);
        try
        {
            using var request = LlmPostProcessing.BuildCustomEndpointTestRequest(
                verdict.Url, verdict.Model, string.IsNullOrWhiteSpace(apiKey) ? null : apiKey.Trim());
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token);
            await response.Content.LoadIntoBufferAsync(MaxAnswerBytes, limit.Token);
            var body = await response.Content.ReadAsStringAsync(limit.Token);
            if (!response.IsSuccessStatusCode)
                return new(EndpointTestOutcome.Refused, Cut(ErrorMessage(body) ?? string.Empty), (int)response.StatusCode);
            return Answer(body) is { } answer ? new(EndpointTestOutcome.Answered, Cut(answer)) : new(EndpointTestOutcome.WrongFormat, string.Empty);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return new(EndpointTestOutcome.TimedOut, string.Empty); }
        catch (PortableLlmRequestException exception) { return new(EndpointTestOutcome.Invalid, exception.Message); }
        catch (Exception exception) when (exception is HttpRequestException or IOException or FormatException)
        {
            return new(EndpointTestOutcome.Unreachable, exception.Message);
        }
    }

    private static string? Answer(string json) => Read(json, root =>
        root.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array
        && choices.EnumerateArray().FirstOrDefault() is { ValueKind: JsonValueKind.Object } first
        && first.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object ? Text(message, "content") : null);

    /// <summary><c>{"error":{"message"}}</c>, <c>{"error":"…"}</c> or <c>{"message":"…"}</c>.</summary>
    private static string? ErrorMessage(string json) => Read(json, root =>
        root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object
            ? Text(error, "message") : Text(root, "error") ?? Text(root, "message"));

    private static string? Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string? Read(string json, Func<JsonElement, string?> read)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Object ? read(document.RootElement) : null;
        }
        catch (JsonException) { return null; }
    }

    private static string Cut(string text)
    {
        text = text.Trim();
        return text.Length <= 200 ? text : text[..200] + "…";
    }
}
