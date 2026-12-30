using System.Text.Json;
using HyperWhisper.Data.Entities;

namespace HyperWhisper.LocalApi;

/// <summary>Handle Linux PATCH clears for cloud settings stored in required columns.</summary>
internal static class ModePatchNulls
{
    // These two columns are required in the shared database. An empty value means no override.
    public static string? ToWire(string value) => string.IsNullOrEmpty(value) ? null : value;

    public static void Apply(Mode mode, JsonElement patch)
    {
        ArgumentNullException.ThrowIfNull(mode);
        bool Clears(string key) => patch.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Null;

        if (Clears("cloudAccuracyTier")) mode.CloudAccuracyTier = string.Empty;
        if (Clears("cloudPostProcessingModel")) mode.CloudPostProcessingModel = string.Empty;
    }
}
