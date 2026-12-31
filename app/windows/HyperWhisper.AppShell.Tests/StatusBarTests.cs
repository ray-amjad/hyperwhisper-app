using static HyperWhisper.AppShell.Tests.TestAssert;

namespace HyperWhisper.AppShell.Tests;

internal static class StatusBarTests
{
    public static void RunAll(Action<string, Action> run)
    {
        run("the status bar offers Download beside a model that is not on this PC, and only then", () =>
        {
            var bar = XamlFile.Load("StatusBarView.xaml");
            var link = XamlFile.All(bar, "Button").Single(b => (string?)b.Attribute(XamlFile.X + "Name") == "DownloadModelLink");
            Equal("settings.models.download", XamlFile.LocKey(XamlFile.Get(link, "Content")), "text");
            Equal("{Binding NavigateToModelLibraryCommand}", XamlFile.Get(link, "Command"), "command");
            var visibility = XamlFile.Get(link, "Visibility") ?? "";
            True(visibility.Contains("IsSelectedModelMissing"), $"visibility is '{visibility}'");
            True(visibility.Contains("FallbackValue=Collapsed"), "the link shows when there is no answer yet");
        });
    }
}
