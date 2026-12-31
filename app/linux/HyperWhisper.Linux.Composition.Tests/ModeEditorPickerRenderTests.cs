using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using HyperWhisper.Linux;
using HyperWhisper.PortableApplication;
using HyperWhisper.PortableApplication.ViewModels;

// The mode editor's pickers in the real dialog: each shows a name, never a stored id, and keeps
// showing one after the list under it changed.
static class ModeEditorPickerRenderTests
{
    public const string ProbeArgument = "--probe-mode-editor-pickers";

    public static Task RunAsync() =>
        XvfbProbe.RunAsync(ProbeArgument, "the mode editor picker probe", "en", "1280x1024");

    public static Task<int> RunProbeAsync()
    {
        var installed = new HashSet<string> { "small" };
        var environment = new ModeEditorEnvironment(model => installed.Contains(model.Id));
        return ModeEditorProbe.RunAsync("pickers", (modes, window) =>
    {
        var failures = new List<string>();
        T Find<T>(string name) where T : Control =>
            window.FindControl<T>(name) ?? throw new InvalidOperationException($"ModeEditorWindow has no {name}");
        void Expect(string step, string name, string label)
        {
            ModeEditorProbe.Pump(window);
            var combo = Find<ComboBox>(name);
            var shown = combo.IsEffectivelyVisible
                ? string.Join("|", combo.GetVisualDescendants().OfType<TextBlock>().Select(block => block.Text).Where(text => !string.IsNullOrEmpty(text)))
                : "<hidden>";
            Console.WriteLine($"{step}: {name} draws '{shown}'");
            if (shown != label) failures.Add($"{step}: {name} draws '{shown}', expected '{label}'");
        }

        // ---- language
        Expect("Create Mode", "ModeLanguageInput", "Automatic");
        Find<RadioButton>("ModeSourceYourProvider").IsChecked = true;
        Find<ComboBox>("ModeCloudProvider").SelectedItem = "openai";
        ModeEditorProbe.Pump(window);
        Find<ComboBox>("ModeLanguageInput").SelectedItem = "de";
        Expect("German", "ModeLanguageInput", "German");
        Find<ComboBox>("ModeCloudProvider").SelectedItem = "mistral";
        Expect("German on Voxtral", "ModeLanguageInput", "German");
        Find<ComboBox>("ModeCloudProvider").SelectedItem = "openai";
        ModeEditorProbe.Pump(window);
        Find<ComboBox>("ModeLanguageInput").SelectedItem = "cy";
        Find<ComboBox>("ModeCloudProvider").SelectedItem = "mistral";
        Expect("Welsh, which Voxtral lacks", "ModeLanguageInput", "Automatic");
        Find<RadioButton>("ModeSourceOnDevice").IsChecked = true;
        ModeEditorProbe.Pump(window);
        Find<ComboBox>("ModeTranscriptionModel").SelectedItem = "base.en";
        Expect("an English-only model", "ModeLanguageInput", "<hidden>");
        if (!Find<TextBlock>("ModeEnglishOnlyHint").IsEffectivelyVisible) failures.Add("an English-only model does not say so");
        Find<ComboBox>("ModeTranscriptionModel").SelectedItem = "base";
        Expect("a multilingual model again", "ModeLanguageInput", "English");

        // ---- on-device models: only "small" is installed
        Expect("a model that is not here", "ModeTranscriptionModel", "Base (not installed)");
        void Notice(string step, string name, bool expected)
        {
            ModeEditorProbe.Pump(window);
            if (Find<ContentControl>(name).IsEffectivelyVisible != expected) failures.Add($"{step}: {name} is {(expected ? "hidden" : "shown")}");
        }
        Notice("a model that is not here", "ModeLocalModelMissingNotice", true);
        Find<ComboBox>("ModeTranscriptionModel").SelectedItem = "small";
        Expect("the installed model", "ModeTranscriptionModel", "Small");
        Notice("the installed model", "ModeLocalModelMissingNotice", false);
        Find<RadioButton>("ModePpSourceOnDevice").IsChecked = true;
        Expect("on-device clean-up", "ModeLocalPostProcessingModel", "Gemma 4 E2B (Recommended) (not installed)");
        Notice("on-device clean-up", "ModeLocalLlmMissingNotice", true);
        installed.Add(modes.LocalPostProcessingModel);
        environment.NotifyInstalledModelsChanged();
        Expect("the download landed", "ModeLocalPostProcessingModel", "Gemma 4 E2B (Recommended)");
        Notice("the download landed", "ModeLocalLlmMissingNotice", false);

        // ---- clean-up models for the user's own key
        Find<RadioButton>("ModePpSourceYourProvider").IsChecked = true;
        Expect("OpenAI", "ModePostProcessingModel", ModesViewModel.PostProcessingModelLabel(modes.PostProcessingModels[0]));
        Find<ComboBox>("ModePostProcessingProvider").SelectedItem = "anthropic";
        Expect("Anthropic", "ModePostProcessingModel", "Claude Haiku 5.5");

        // ---- the small texts
        void Shows(string name, string? part)
        {
            ModeEditorProbe.Pump(window);
            var block = Find<TextBlock>(name);
            if (part is null ? block.IsEffectivelyVisible : !block.IsEffectivelyVisible || block.Text?.Contains(part, StringComparison.Ordinal) != true)
                failures.Add($"{name} draws '{(block.IsEffectivelyVisible ? block.Text : "<hidden>")}', expected '{part ?? "<hidden>"}'");
        }
        Shows("ModePrivacyNotice", "Anthropic");
        Find<RadioButton>("ModePpSourceHwCloud").IsChecked = true;
        Shows("ModePrivacyNotice", null);
        foreach (var preset in modes.Presets)
        {
            Find<ComboBox>("ModePreset").SelectedItem = preset;
            Shows("ModePresetDescription", " ");
        }
        Shows("ModeUserPromptCounter", null);
        Find<CheckBox>("ModeUserPromptEnabled").IsChecked = true;
        Find<TextBox>("ModeUserSystemPrompt").Text = new string('x', 8000);
        Shows("ModeUserPromptCounter", $"{8000:N0} / {8000:N0}");
        Find<TextBox>("ModeUserSystemPrompt").Text = string.Empty;
        modes.PostProcessingEnabled = false;
        ModeEditorProbe.Pump(window);
        if (!Find<CheckBox>("ModeRemoveTrailingPeriod").IsEffectivelyVisible) failures.Add("without clean-up the last period cannot be removed");

        // ---- the link in the warning
        installed.Clear();
        environment.NotifyInstalledModelsChanged();
        ModeEditorProbe.Pump(window);
        var link = Find<ContentControl>("ModeLocalModelMissingNotice").GetVisualDescendants().OfType<Button>().Single();
        link.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        ModeEditorProbe.Pump(window);
        if (!window.OpenModelLibrary || window.IsVisible) failures.Add("the link did not close the editor for the Model Library");
        return failures;
    }, environment: environment);
    }
}
