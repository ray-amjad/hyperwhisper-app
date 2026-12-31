using static HyperWhisper.AppShell.Tests.TestAssert;

namespace HyperWhisper.AppShell.Tests;

/// <summary>What a screen reader says about the windows that float above other apps.</summary>
internal static class SmallWindowNamesTests
{
    private static readonly string[] Windows =
    [
        "RecordingOverlayWindow.xaml", "ErrorToastWindow.xaml", "FileTranscriptionProgressWindow.xaml",
        "ModeChangeToastWindow.xaml", "MicSilenceWarningWindow.xaml",
    ];

    public static void RunAll(Action<string, Action> run)
    {
        foreach (var file in Windows)
        {
            run($"{file}: the window and every button have a translated name", () =>
            {
                var known = XamlFile.KnownKeys();
                var window = XamlFile.Load(file);
                Named(known, file, XamlFile.Get(window, "Title") ?? XamlFile.Get(window, "AutomationProperties.Name"));

                foreach (var button in XamlFile.All(window, "Button"))
                {
                    var name = (string?)button.Attribute(XamlFile.X + "Name") ?? "a button";
                    Named(known, $"{file} {name}", XamlFile.Get(button, "AutomationProperties.Name") ?? XamlFile.Get(button, "Content"));
                }
            });
        }

        run("an error is read out at once and a silent microphone after the current sentence", () =>
        {
            Equal("Assertive", LiveSetting("ErrorToastWindow.xaml", "ErrorMessage"), "error");
            Equal("Polite", LiveSetting("MicSilenceWarningWindow.xaml", "WarningText"), "silent microphone");
        });
    }

    private static void Named(HashSet<string> known, string what, string? value)
    {
        var key = XamlFile.LocKey(value);
        True(key != null, $"{what} has no translated name: '{value}'");
        True(known.Contains(key!), $"{what}: no text for {key}");
    }

    private static string? LiveSetting(string file, string element) =>
        XamlFile.Get(
            XamlFile.All(XamlFile.Load(file), "TextBlock").Single(e => (string?)e.Attribute(XamlFile.X + "Name") == element),
            "AutomationProperties.LiveSetting");
}
