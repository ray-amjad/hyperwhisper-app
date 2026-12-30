using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using HyperWhisper.Linux;
using HyperWhisper.ModelReadiness;
using HyperWhisper.PortableApplication.ModelLibrary;
using HyperWhisper.PortableApplication.ViewModels;

// The mode editor names a "Your provider" vendor whose key is missing, with a link to the key
// manager, as macOS does. The rules are tested on the view model; this opens the real
// ModeEditorWindow under the real App on a real X server and checks what it draws: the wording with
// the picker's own provider name, both places, the live switches, that nothing is clipped, and that
// the link works from the keyboard and discards the edits.
static class ModeEditorKeyNoticeRenderTests
{
    public const string ProbeArgument = "--probe-mode-editor-key-notice";

    public static async Task RunAsync()
    {
        // Greek and Hungarian draw the longest lines; Arabic lays the row out right to left.
        foreach (var culture in (string[])["en", "de", "el", "hu", "ar"])
            await XvfbProbe.RunAsync(ProbeArgument, "the mode editor key notice probe", culture, "1280x1024");
    }

    /// <summary>The child half: runs on the X server xvfb-run started. Exit 0 only if every step showed.</summary>
    public static Task<int> RunProbeAsync()
    {
        var store = new MemoryCredentialStore();
        store.Values["GroqApiKey"] = Encoding.UTF8.GetBytes("test-key");
        var readiness = new ModelReadinessService(
            new SecureStoreProviderCredentialSource(store), new NoProbe(), new NoLocalModels());
        return ModeEditorProbe.RunAsync("key-notice", (modes, window) => Check(modes, window), readiness);
    }

    private static List<string> Check(ModesViewModel modes, ModeEditorWindow window)
    {
        var localization = ((App)Application.Current!).Localization;
        var english = localization.Culture.TwoLetterISOLanguageName == "en";
        var failures = new List<string>();
        T Find<T>(ModeEditorWindow owner, string name) where T : Control =>
            owner.FindControl<T>(name) ?? throw new InvalidOperationException($"ModeEditorWindow has no {name}");

        void Expect(string step, string notice, string? provider, string englishText = "")
        {
            var host = Find<ContentControl>(window, notice);
            // The store is read off the UI thread, so wait for the answer. "Nothing shown" has no
            // event to wait for: give a wrong notice the same chance to land.
            var until = DateTime.UtcNow.AddSeconds(provider is null ? 0.4 : 10);
            do { ModeEditorProbe.Pump(window); Thread.Sleep(20); }
            while (DateTime.UtcNow < until && (provider is null || !host.IsEffectivelyVisible));
            ModeEditorProbe.Pump(window);
            if (provider is null)
            {
                if (host.IsEffectivelyVisible) failures.Add($"{step}: {notice} is shown");
                return;
            }
            if (!host.IsEffectivelyVisible) { failures.Add($"{step}: {notice} is not shown"); return; }

            var link = host.GetVisualDescendants().OfType<Button>().Single();
            var texts = host.GetVisualDescendants().OfType<TextBlock>().ToList();
            var line = texts.Single(text => !link.IsVisualAncestorOf(text));
            var linkText = texts.Single(text => link.IsVisualAncestorOf(text));
            Console.WriteLine($"{step}: '{line.Text}' [{linkText.Text}]");
            var expected = localization.Format("linux.modes.provider.needsKey", localization["provider." + provider]);
            if (line.Text != expected) failures.Add($"{step}: the notice reads '{line.Text}', expected '{expected}'");
            if (english && line.Text != englishText) failures.Add($"{step}: the notice reads '{line.Text}', expected '{englishText}'");
            if (english && linkText.Text != "Manage in Library →") failures.Add($"{step}: the link reads '{linkText.Text}'");
            if (AutomationProperties.GetName(link) != linkText.Text) failures.Add($"{step}: the link's accessible name is '{AutomationProperties.GetName(link)}'");
            if (AutomationProperties.GetHelpText(link) != line.Text) failures.Add($"{step}: the link does not say which provider it is for");
            var box = host.GetVisualDescendants().OfType<Border>().First(border => border.Classes.Contains("notice"));
            window.TryFindResource("HwWarningBackground", window.ActualThemeVariant, out var warning);
            if (box.Background is not ISolidColorBrush fill || !fill.Color.Equals(warning)) failures.Add($"{step}: the box is not in the warning colour");
            foreach (var text in texts)
            {
                if (text.TextLayout.Width > text.Bounds.Width + 0.5) failures.Add($"{step}: '{text.Text}' is clipped");
                var placed = text.TransformToVisual(host) is { } transform
                    ? new Rect(text.Bounds.Size).TransformToAABB(transform) : default;
                if (placed.Left < -0.5 || placed.Right > host.Bounds.Width + 0.5) failures.Add($"{step}: '{text.Text}' spills out of the notice");
            }
        }

        const string transcription = "ModeTranscriptionKeyNotice", postProcessing = "ModePostProcessingKeyNotice";
        Expect("Create Mode", transcription, null);
        Expect("Create Mode", postProcessing, null);

        Find<RadioButton>(window, "ModeSourceYourProvider").IsChecked = true;
        Expect("Your provider", transcription, "openai", "OpenAI needs a working key.");
        var picker = Find<ComboBox>(window, "ModeCloudProvider");
        picker.SelectedItem = "groq";
        Expect("Groq, which has a key", transcription, null);
        picker.SelectedItem = "deepgram";
        Expect("Deepgram", transcription, "deepgram", "Deepgram needs a working key.");
        Expect("Deepgram", postProcessing, null);

        Find<RadioButton>(window, "ModePpSourceYourProvider").IsChecked = true;
        Expect("post-processing, Your provider", postProcessing, "openai", "OpenAI needs a working key.");
        var enabled = Find<CheckBox>(window, "ModePostProcessingEnabled");
        enabled.IsChecked = false;
        Expect("post-processing off", postProcessing, null);
        enabled.IsChecked = true;
        Find<RadioButton>(window, "ModePpSourceYourProvider").IsChecked = true;
        Find<ComboBox>(window, "ModePostProcessingProvider").SelectedItem = "anthropic";
        Expect("Anthropic", postProcessing, "anthropic", "Anthropic needs a working key.");
        Find<RadioButton>(window, "ModeSourceOnDevice").IsChecked = true;
        Expect("On-device", transcription, null);
        window.Close();
        ModeEditorProbe.Pump(window);

        // The link, by keyboard, in a dialog holding an unsaved edit.
        modes.Name = "Before";
        modes.CloudProvider = "geminitranscribe";
        modes.IsYourProviderSource = true;
        window = new ModeEditorWindow(modes, isCreate: false, modes.CaptureEditorState());
        var closed = false;
        window.Closed += (_, _) => closed = true;
        window.Show();
        Expect("reopened", transcription, "geminitranscribe", "Gemini 3.5 Transcribe needs a working key.");
        if (failures.Count > 0) return failures;
        modes.Name = "Abandoned edit";
        var manage = Find<ContentControl>(window, transcription).GetVisualDescendants().OfType<Button>().Single();
        if (!manage.Focus(NavigationMethod.Tab) || !manage.IsFocused || !manage.IsTabStop) failures.Add("the link cannot take the keyboard focus");
        // Enter anywhere else in this window saves; on the link it must follow the link.
        manage.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter, Source = manage });
        ModeEditorProbe.Pump(window);
        if (!closed) failures.Add("the link did not close the editor");
        if (window.ManageKeysProvider != "geminitranscribe") failures.Add($"the link asked for '{window.ManageKeysProvider}'");
        if (modes.Name != "Before") failures.Add($"the edit survived as '{modes.Name}'");
        if (modes.Items.Count != 0) failures.Add("the link saved the mode");
        return failures;
    }

    private sealed class NoProbe : IProviderHealthProbe
    {
        public ValueTask<ProviderHealthResponse> CheckAsync(ProviderHealthRequest request, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("the mode editor must not ask a provider");
    }

    private sealed class NoLocalModels : ILocalModelReadinessSource
    {
        public ValueTask<bool> IsInstalledAsync(ModelCapability model, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(false);
    }
}
