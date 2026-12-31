using static HyperWhisper.AppShell.Tests.TestAssert;

namespace HyperWhisper.AppShell.Tests;

internal static class MainWindowTests
{
    public static void RunAll(Action<string, Action> run)
    {
        run("Ctrl and comma opens Settings from anywhere in the main window", () =>
        {
            var window = XamlFile.Load("MainWindow.xaml");
            var keys = XamlFile.All(window, "KeyBinding").Where(k => XamlFile.Get(k, "Key") == "OemComma").ToList();
            Equal(1, keys.Count, "bindings on the comma key");
            Equal("Control", XamlFile.Get(keys[0], "Modifiers"), "modifiers");
            Equal("{Binding NavigateToSettingsCommand}", XamlFile.Get(keys[0], "Command"), "command");
            Equal("Window.InputBindings", keys[0].Parent!.Name.LocalName, "place, so it works on every page");
        });
    }
}
