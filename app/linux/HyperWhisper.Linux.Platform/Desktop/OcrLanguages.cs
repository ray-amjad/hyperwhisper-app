using System.Globalization;

namespace HyperWhisper.Linux.Platform.Desktop;

/// <summary>
/// Tesseract reads only the languages it is told to, unlike the Mac's text reader, which finds them
/// itself. So it gets the language of the mode or of the app, and English, as far as they are installed.
/// </summary>
internal static class OcrLanguages
{
    /// <summary>The <c>-l</c> value, or null when no language at all is installed.</summary>
    public static string? Choose(IEnumerable<string?> wanted, IReadOnlyCollection<string> installed)
    {
        // "osd" finds the page direction. It holds no language.
        var languages = installed.Where(name => name.Length > 0 && name != "osd").ToArray();
        var chosen = wanted.Append("en").Select(ToTesseract).OfType<string>()
            .Where(name => languages.Contains(name, StringComparer.Ordinal)).Distinct(StringComparer.Ordinal).ToArray();
        return chosen.Length > 0 ? string.Join('+', chosen) : languages.FirstOrDefault();
    }

    /// <summary>The names in the output of <c>tesseract --list-langs</c>, whose first line is a heading.</summary>
    public static IReadOnlyList<string> ParseInstalled(string output) =>
        [.. output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(line => !line.Contains(' '))];

    private static string? ToTesseract(string? code)
    {
        var parts = (code ?? string.Empty).Trim().Replace('_', '-').Split('-');
        var language = parts[0].ToLowerInvariant();
        if (language is "" or "auto") return null;
        if (language == "zh")
            return parts.Skip(1).Any(part => part.ToUpperInvariant() is "TW" or "HK" or "MO" or "HANT") ? "chi_tra" : "chi_sim";
        if (language is "no" or "nb" or "nn") return "nor";
        try { return new CultureInfo(language).ThreeLetterISOLanguageName is { Length: 3 } name and not "ivl" ? name : null; }
        catch (CultureNotFoundException) { return null; }
    }
}
