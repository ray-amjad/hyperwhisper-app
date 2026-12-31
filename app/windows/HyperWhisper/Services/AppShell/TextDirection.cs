using System.Globalization;

namespace HyperWhisper.Services.AppShell;

/// <summary>Which languages turn the whole layout around.</summary>
public static class TextDirection
{
    /// <summary>
    /// The right-to-left languages the app is translated into. Another one, such as Persian,
    /// shows English texts, and those must stay left to right.
    /// </summary>
    private static readonly string[] TranslatedRightToLeft = ["ar", "he"];

    public static bool IsRightToLeft(CultureInfo culture) =>
        TranslatedRightToLeft.Contains(culture.TwoLetterISOLanguageName);
}
