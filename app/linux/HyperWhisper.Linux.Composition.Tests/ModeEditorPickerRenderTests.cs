using Avalonia.Controls;
using Avalonia.VisualTree;
using HyperWhisper.Linux;
using HyperWhisper.PortableApplication.ViewModels;

// The mode editor's pickers in the real dialog: each shows a name, never a stored id, and keeps
// showing one after the list under it changed.
static class ModeEditorPickerRenderTests
{
    public const string ProbeArgument = "--probe-mode-editor-pickers";

    public static Task RunAsync() =>
        XvfbProbe.RunAsync(ProbeArgument, "the mode editor picker probe", "en", "1280x1024");

    public static Task<int> RunProbeAsync() => ModeEditorProbe.RunAsync("pickers", (modes, window) =>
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
        return failures;
    });
}
