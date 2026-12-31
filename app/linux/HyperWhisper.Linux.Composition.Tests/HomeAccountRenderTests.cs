using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using HyperWhisper.Data.Entities;
using HyperWhisper.Diagnostics;
using HyperWhisper.Linux;
using HyperWhisper.PortableApplication.Persistence;
using HyperWhisper.PortableApplication.Releases;
using HyperWhisper.PortableApplication.ViewModels;

/// <summary>The two public places, answered here. Every window of this harness reads this and no server.</summary>
sealed class FakeReleases : HttpMessageHandler
{
    public static string Latest { get; set; } = """{"version":"0.0.1"}""";
    /// <summary>Null answers 503.</summary>
    public static string? Notes { get; set; } = "[]";
    public static Task NotesGate { get; set; } = Task.CompletedTask;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var text = request.RequestUri == ReleaseFeedClient.LatestVersionUri ? Latest
            : request.RequestUri == ReleaseFeedClient.ReleaseNotesUri ? Notes : null;
        if (request.RequestUri == ReleaseFeedClient.ReleaseNotesUri) await NotesGate;
        return text is null ? new(HttpStatusCode.ServiceUnavailable)
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8) };
    }
}

// Home, the update check, a restore and the signed-out Account page in the real window.
static class HomeAccountRenderTests
{
    public const string ProbePrefix = "--probe-home-account:";

    public static Task ReleaseNotesAsync() => Probe("notes");
    public static Task MissingKeyAsync() => Probe("key");
    public static async Task PagesAsync() { await Probe("pages"); await Probe("reopen"); }
    public static async Task UpdatesAsync() { await Probe("updates"); await Probe("busy"); }
    public static Task RestoredModelsAsync() => Probe("restore");
    public static Task LostKeyAsync() => Probe("lost-key");

    private static Task Probe(string name) =>
        XvfbProbe.RunAsync(ProbePrefix + name, $"the Home and account probe ({name})", "en", "1440x900");

    public static int RunProbe(string argument) => argument[ProbePrefix.Length..] switch
    {
        "notes" => Notes(),
        "key" => MainWindowProbe.Run(Key),
        "pages" => MainWindowProbe.Run(Pages),
        "reopen" => MainWindowProbe.Run(Reopen, settings: new() { [MainWindow.LastPageKey] = "sound" }),
        "updates" => Updates(),
        "busy" => BecomesBusy(),
        "restore" => MainWindowProbe.Run(Restore),
        "lost-key" => MainWindowProbe.Run(LostKey),
        _ => 2,
    };

    private const string TwoReleases = """
        [{"tag_name":"linux/v99.0.0","published_at":"2026-12-01T10:00:00Z","body":"- **Bold part**: and the rest"},
         {"tag_name":"linux/v98.0.0","published_at":"2026-11-01T10:00:00Z","body":""}]
        """;

    private static int Notes()
    {
        FakeReleases.Notes = null;
        return MainWindowProbe.Run(async probe =>
        {
            probe.Expect("offline: Retry shown", probe.Named<Button>("HomeReleasesRetry").IsEffectivelyVisible, true);
            FakeReleases.Notes = TwoReleases;
            probe.Named<Button>("HomeReleasesRetry").Command!.Execute(null);
            await MainWindowProbeContext.Settle(700);
            probe.Expect("after Retry: Retry shown", probe.Named<Button>("HomeReleasesRetry").IsEffectivelyVisible, false);
            var texts = probe.Named<StackPanel>("HomeReleases").GetVisualDescendants().OfType<TextBlock>()
                .Where(text => text.IsEffectivelyVisible).ToArray();
            var words = string.Join('|', texts.Select(text => text.Inlines is { Count: > 0 } runs
                ? string.Concat(runs.OfType<Run>().Select(run => (run.FontWeight == Avalonia.Media.FontWeight.SemiBold ? "*" : "") + run.Text)) : text.Text));
            probe.Expect("the cards", words, "Recent Updates|Version 99.0.0|NEW|Dec 1, 2026|•|*Bold part: and the rest|Version 98.0.0|Nov 1, 2026|No release notes available");
        });
    }

    private static async Task Key(MainWindowProbeContext probe)
    {
        var banner = probe.Named<Border>("HomeKeyPrompt");
        probe.Expect("a fresh profile: banner", banner.IsVisible, false);
        var modes = new ModeRepository(new ApplicationDb(probe.Services.Paths));
        var mode = new Mode { Name = "Own key", ProviderType = "cloud", CloudProvider = "openai" };
        await modes.CreateSafelyAsync(mode);
        await probe.Shell.ReloadModesAsync();
        probe.Shell.Modes.Selected = probe.Shell.Modes.Items.Single(item => item.Name == "Own key");
        await MainWindowProbeContext.Settle(700);
        probe.Expect("no key: banner", banner.IsVisible, true);
        probe.Expect("its words", banner.GetVisualDescendants().OfType<TextBlock>().ElementAt(1).Text,
            "Add your OpenAI API key to enable the selected mode.");
        probe.Named<Button>("HomeAddKeyButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await MainWindowProbeContext.Settle(700);
        probe.Expect("Add API Key opens", probe.Window.OwnedWindows.SingleOrDefault()?.GetType().Name, nameof(ProviderApiKeyWindow));
        // The key is saved while the dialog is open; closing it takes the banner away.
        _ = probe.Services.CredentialStore.Write("HyperWhisper", "OpenAIApiKey", "test"u8);
        probe.Window.OwnedWindows.Single().Close();
        await MainWindowProbeContext.Settle(700);
        probe.Expect("key saved: banner", banner.IsVisible, false);
    }

    private static string? SavedPage(MainWindowProbeContext probe) => (string?)JsonNode.Parse(File.ReadAllText(
        Path.Combine(probe.Services.Paths.ConfigDirectory, "settings.json")))![MainWindow.LastPageKey];

    private static async Task Pages(MainWindowProbeContext probe)
    {
        probe.Expect("nothing saved: opens on Home", ReferenceEquals(probe.Shell.CurrentPage, probe.Shell.Home), true);
        probe.GoTo("history");
        await MainWindowProbeContext.Settle(700);
        probe.Expect("saved after History", SavedPage(probe), "history");
        probe.GoTo("credentials");
        await MainWindowProbeContext.Settle(700);
        probe.Expect("the key page is not remembered", SavedPage(probe), "history");
        Press(Key: Avalonia.Input.Key.OemComma, KeyModifiers.None);
        probe.Expect("a plain comma", ReferenceEquals(probe.Shell.CurrentPage, probe.Shell.Credentials), true);
        Press(Key: Avalonia.Input.Key.OemComma, KeyModifiers.Control);
        await MainWindowProbeContext.Settle(700);
        probe.Expect("Ctrl+comma", probe.Private<string>("_currentPageId"), "settings");
        probe.Expect("saved after Ctrl+comma", SavedPage(probe), "settings");

        void Press(Key Key, KeyModifiers modifiers) => probe.Window.RaiseEvent(
            new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key, KeyModifiers = modifiers });
    }

    private static Task Reopen(MainWindowProbeContext probe)
    {
        probe.Expect("opens on the page it was left on", probe.Private<string>("_currentPageId"), "sound");
        return Task.CompletedTask;
    }

    private static int Updates()
    {
        FakeReleases.Latest = """{"version":"99.0.0"}""";
        FakeReleases.Notes = TwoReleases;
        return MainWindowProbe.Run(async probe =>
        {
            var field = (string name) => typeof(MainWindow).GetField(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            probe.GoTo("about");
            await MainWindowProbeContext.Settle(700);
            probe.Click("OnCheckForUpdates");
            await MainWindowProbeContext.Settle(900);
            var dialog = probe.Window.OwnedWindows.OfType<UpdateWindow>().Single();
            probe.Expect("the version", dialog.FindControl<TextBlock>("UpdateVersionText")!.Text, "Version 99.0.0");
            probe.Expect("what is new", dialog.FindControl<ReleaseNotesView>("UpdateNotesList")!.Bullets!.Count, 1);
            dialog.FindControl<Button>("UpdateSkipButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await MainWindowProbeContext.Settle();
            await Automatic("skipped: offered by itself", null);
            FakeReleases.Latest = """{"version":"99.0.1"}""";
            probe.Shell.Settings.AutoUpdateEnabled = false;
            await Automatic("switched off: offered by itself", null);
            probe.Shell.Settings.AutoUpdateEnabled = true;
            await Automatic("the next version: offered by itself", new Version(99, 0, 1));

            async Task Automatic(string label, Version? expected)
            {
                field("_lastUpdateCheckUtc").SetValue(probe.Window, null);
                probe.Click("OnUpdateTimer");
                await MainWindowProbeContext.Settle(700);
                // Waiting for the window to be in front, or already on screen: this display has no window manager.
                var shown = probe.Window.OwnedWindows.OfType<UpdateWindow>().SingleOrDefault();
                var offered = (Version?)field("_updateToShow").GetValue(probe.Window)
                    ?? (shown is null ? null : ReleaseFeedParser.ParseVersion(shown.FindControl<TextBlock>("UpdateVersionText")!.Text!["Version ".Length..]));
                probe.Expect(label, offered, expected);
                shown?.Close();
            }
        });
    }

    /// <summary>The notes take a while, and meanwhile the user opens something.</summary>
    private static int BecomesBusy()
    {
        FakeReleases.Latest = """{"version":"99.0.0"}""";
        var notes = new TaskCompletionSource();
        FakeReleases.NotesGate = notes.Task;
        return MainWindowProbe.Run(async probe =>
        {
            // This display has no window manager to bring the window to the front.
            void ToFront() => typeof(WindowBase).GetProperty(nameof(WindowBase.IsActive))!.SetValue(probe.Window, true);
            ToFront();
            probe.Click("OnUpdateTimer");
            await MainWindowProbeContext.Settle();
            var other = ConfirmWindow.ShowNoticeAsync(probe.Window, "Another dialog", "Open");
            notes.SetResult();
            await MainWindowProbeContext.Settle(700);
            probe.Expect("over another dialog", probe.Window.OwnedWindows.OfType<UpdateWindow>().Count(), 0);
            probe.Window.OwnedWindows.OfType<ConfirmWindow>().Single().Close();
            await other;
            ToFront();
            probe.Click("OnUpdateTimer");
            await MainWindowProbeContext.Settle(700);
            probe.Expect("once it is closed", probe.Window.OwnedWindows.OfType<UpdateWindow>().Count(), 1);
        });
    }

    private static async Task Restore(MainWindowProbeContext probe)
    {
        var backup = probe.Shell.Backup;
        await new ModeRepository(new ApplicationDb(probe.Services.Paths)).CreateSafelyAsync(new Mode
        {
            Name = "On this computer", ProviderType = "local", LocalEngine = "whisper", Model = "tiny",
        });
        backup.Path = Path.Combine(probe.Services.Paths.DataDirectory, "test.hwbackup");
        await backup.ExportAsync();
        await backup.InspectAsync();
        await backup.PreviewAsync();
        backup.ImportConfirmed = true;
        await backup.ImportAsync();
        await MainWindowProbeContext.Settle(900);
        probe.Expect("the import", backup.Status.ErrorCode, null);
        var dialog = probe.Window.OwnedWindows.OfType<ConfirmWindow>().Single();
        probe.Expect("the offer", dialog.Title, "Download local models?");
        probe.Expect("names the model", dialog.FindControl<TextBlock>("ConfirmMessage")!.Text!.EndsWith("\n\nTiny", StringComparison.Ordinal), true);
        probe.Expect("its buttons", $"{dialog.FindControl<Button>("ConfirmNoButton")!.Content}/{dialog.FindControl<Button>("ConfirmYesButton")!.Content}", "Dismiss/Download All");
        dialog.Close();
        await MainWindowProbeContext.Settle();
        probe.Expect("Dismiss stays on the page", ReferenceEquals(probe.Shell.CurrentPage, probe.Shell.Home), true);
    }

    private static async Task LostKey(MainWindowProbeContext probe)
    {
        probe.GoTo("account");
        await MainWindowProbeContext.Settle(700);
        var button = probe.Named<Button>("AccountRecoverKeyButton");
        probe.Expect("signed out: the way to a lost key", button.IsEffectivelyVisible, true);
        probe.Expect("its command", ReferenceEquals(button.Command, probe.Shell.Account!.ManageCommand), true);
        // The failures the page shows also reach the log support reads.
        probe.Shell.Status.Failure("test.code", "The word \"Private\" failed");
        var log = File.ReadAllText(Path.Combine(probe.Services.Paths.LogsDirectory, "diagnostics", DiagnosticTextLog.FileName));
        probe.Expect("the log has the failure", log.Contains("Error Application: test.code: The word [name] failed", StringComparison.Ordinal), true);
        // This display has no sound server, so listing the microphones has failed.
        probe.Expect("the log has the recorder's code", !probe.Shell.Recording!.HasError
            || log.Contains($"Error Recording: {probe.Shell.Recording.ErrorCode}", StringComparison.Ordinal), true);
        probe.Expect("the log has the start line", log.Contains("Information Application: HyperWhisper ", StringComparison.Ordinal), true);
    }
}
