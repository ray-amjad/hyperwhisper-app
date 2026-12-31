using System.Globalization;
using HyperWhisper.Services.AppShell;
using static HyperWhisper.AppShell.Tests.TestAssert;

namespace HyperWhisper.AppShell.Tests;

internal static class TextDirectionTests
{
    public static void RunAll(Action<string, Action> run)
    {
        run("only the right-to-left languages the app is translated into turn the layout around", () =>
        {
            var translated = Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Languages"), "Strings.*.resx")
                .Select(f => CultureInfo.GetCultureInfo(Path.GetFileName(f)[8..^5]))
                .ToList();
            True(translated.Count >= 39, $"only {translated.Count} languages found");
            foreach (var culture in translated)
                Equal(culture.TextInfo.IsRightToLeft, TextDirection.IsRightToLeft(culture), culture.Name);

            foreach (var name in new[] { "ar-SA", "he-IL" })
                True(TextDirection.IsRightToLeft(CultureInfo.GetCultureInfo(name)), name);
            // Right to left, but the app shows them in English.
            foreach (var name in new[] { "fa-IR", "ur-PK", "en-US", "de-DE", "" })
                True(!TextDirection.IsRightToLeft(CultureInfo.GetCultureInfo(name)), $"'{name}' was turned around");
        });
    }
}
