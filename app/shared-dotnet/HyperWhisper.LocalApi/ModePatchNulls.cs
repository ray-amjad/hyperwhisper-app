using System.Text.Json;
using HyperWhisper.Data.Entities;

namespace HyperWhisper.LocalApi;

/// <summary>Apply explicit PATCH clears on both .NET heads. All other nulls act like omission.</summary>
public static class ModePatchNulls
{
    // These two columns are required in the shared database. An empty value means no override.
    public static string? ToWire(string value) => string.IsNullOrEmpty(value) ? null : value;

    public static void Apply(Mode mode, JsonElement patch)
    {
        ArgumentNullException.ThrowIfNull(mode);
        bool Clears(string key) => patch.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Null;

        if (Clears("customInstructions")) mode.CustomInstructions = null;
        if (Clears("userSystemPrompt")) mode.UserSystemPrompt = null;
        if (Clears("languageModel")) mode.LanguageModel = null;
        if (Clears("cloudTranscriptionModel")) mode.CloudTranscriptionModel = null;
        if (Clears("cloudTranscriptionDomain")) mode.CloudTranscriptionDomain = null;
        if (Clears("cloudProvider")) mode.CloudProvider = null;
        if (Clears("postProcessingProvider")) mode.PostProcessingProvider = null;
        if (Clears("englishSpelling")) mode.EnglishSpelling = null;
        if (Clears("cloudAccuracyTier")) mode.CloudAccuracyTier = string.Empty;
        if (Clears("geminiCustomPrompt")) mode.GeminiCustomPrompt = null;
        if (Clears("cloudPostProcessingModel")) mode.CloudPostProcessingModel = string.Empty;
    }
}
