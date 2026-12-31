namespace HyperWhisper.SpeechOutput;

/// <summary>
/// The language an engine reports, as the two-letter code the shared text rules read. Engines answer
/// "en", "en-US", "eng" or "English" for the same thing.
/// </summary>
public static class SpokenLanguageCodes
{
    public static string? ToCode(string? reported)
    {
        var value = reported?.Trim().ToLowerInvariant().Replace('_', '-');
        if (string.IsNullOrEmpty(value) || value is "auto" or "und" or "unknown") return null;
        return value is "eng" or "english" ? "en" : value;
    }
}
