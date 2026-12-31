using System.Text.Json;

namespace HyperWhisper.Services.Transcription;

/// <summary>The language the server heard in a recording, for a mode set to Automatic.</summary>
internal static class DetectedLanguage
{
    /// <summary>
    /// Reads "language" from a HyperWhisper Cloud response body, as macOS does; the core's
    /// transcript does not carry it. Null when it is missing, blank or not readable.
    /// </summary>
    internal static string? FromResponseBody(ReadOnlyMemory<byte> body)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            if (json.RootElement.ValueKind != JsonValueKind.Object
                || !json.RootElement.TryGetProperty("language", out var language)
                || language.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            var code = language.GetString()?.Trim();
            return string.IsNullOrEmpty(code) ? null : code;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
