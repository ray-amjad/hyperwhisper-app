using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using HyperWhisper.Data.Entities;
using HyperWhisper.Linux;
using HyperWhisper.PortableApplication.ViewModels;

static class ModeCardRenderTests
{
    public const string ProbeArgument = "--probe-mode-card";

    public static Task RunAsync() =>
        XvfbProbe.RunAsync(ProbeArgument, "the Modes page and gear probe", "en", "1440x1024");

    public static int RunProbe() => MainWindowProbe.Run(async probe =>
    {
        probe.GoTo("modes");
        await MainWindowProbeContext.Settle();
        var grid = probe.Named<ListBox>("ModeGrid");
        var active = probe.Shell.Modes.Selected!.Id;

        // Use the window's backend on a worker thread, without starting a listener or refreshing the page.
        var backend = probe.Window.CreateLocalApiBackend();
        var body = JsonSerializer.SerializeToElement(new
        {
            name = "Email", preset = "hyper", language = "en", model = "cloud",
            punctuation = true, capitalization = true, profanityFilter = false
        });
        var created = await Task.Run(async () => await backend.CreateModeAsync(body, default));
        var id = created.GetProperty("id").GetGuid();
        Button? Gear() => grid.GetVisualDescendants().OfType<Button>().SingleOrDefault(button =>
            button.Classes.Contains("cardGear") && button.Tag is Mode mode && mode.Id == id);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (Gear() is null && DateTime.UtcNow < deadline) await MainWindowProbeContext.Settle(50);
        var gear = Gear() ?? throw new InvalidOperationException("The Local API mode never appeared on the open Modes page.");
        probe.Expect("Local API creation reached History retry choices",
            probe.Shell.History.AvailableRetryModes.Any(mode => mode.Id == id), true);

        void ExpectActive(string step)
        {
            probe.Expect($"{step} selected card", (grid.SelectedItem as Mode)?.Id, active);
            probe.Expect($"{step} active mode", probe.Shell.Modes.Selected?.Id, active);
            using var saved = JsonDocument.Parse(File.ReadAllText(Path.Combine(probe.Services.Paths.ConfigDirectory, "settings.json")));
            probe.Expect($"{step} saved mode", saved.RootElement.GetProperty("selectedModeId").GetGuid(), active);
        }

        ExpectActive("Before opening the gear");
        gear.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await MainWindowProbeContext.Settle();
        var editor = probe.Window.OwnedWindows.OfType<ModeEditorWindow>().Single();
        probe.Expect("Mode open in the editor", ((ModesViewModel)editor.DataContext!).Selected?.Id, id);
        ExpectActive("While editing");
        editor.FindControl<Button>("ModeCancelButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await MainWindowProbeContext.Settle();
        probe.Expect("Editor visible after Cancel", editor.IsVisible, false);
        ExpectActive("After Cancel");
    });
}
