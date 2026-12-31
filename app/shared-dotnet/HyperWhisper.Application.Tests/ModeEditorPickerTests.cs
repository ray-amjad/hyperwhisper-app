using HyperWhisper.PortableApplication;
using HyperWhisper.PortableApplication.Persistence;
using HyperWhisper.PortableApplication.ViewModels;
using HyperWhisper.Data.Entities;
using HyperWhisper.ModelManagement;

// What the mode editor's pickers offer, and what a change of model does to them.
static class ModeEditorPickerTests
{
    public static async Task RunAsync(ModeRepository repository, string root)
    {
        EveryVendorHasALanguageList(repository);
        LanguageFollowsTheModel(repository);
        await SavedLanguageIsKeptAsync(repository);
        await CleanUpModelFollowsTheProviderAsync(repository);
        Console.WriteLine("Mode editor picker tests passed.");
    }

    // ---- languages -----------------------------------------------------------------------

    private static void EveryVendorHasALanguageList(ModeRepository repository)
    {
        var modes = new ModesViewModel(repository);
        foreach (var id in modes.CloudProviders.Where(id => id != "hyperwhisper"))
            Check(ModeLanguages.VendorForMode(id) is not null, $"the API key provider {id} has no language list");
        foreach (var tier in modes.CloudAccuracyTiers)
            Check(ModeLanguages.VendorForTier(tier) is not null, $"the cloud tier {tier} has no language list");
        Check(ModeLanguages.All.Count > 80 && ModeLanguages.All[0] == "auto" && ModeLanguages.All.Count(code => code == "auto") == 1,
            "the full list does not start with one Automatic row");
        foreach (var model in PortableModelCatalog.Whisper.Concat(PortableModelCatalog.Parakeet))
        {
            var rows = ModeLanguages.ForLocalModel(model.Id);
            Check(model.IsEnglishOnly ? rows is ["en"] : rows[0] == "auto" && rows.Contains("en"),
                $"{model.Id} offers {string.Join(",", rows.Take(4))}");
        }
        var nemotron = ModeLanguages.ForLocalModel("nemotron-3.5-ml-560ms");
        Check(nemotron.Contains("no") && nemotron.Contains("de") && !nemotron.Contains("cy"),
            "Nemotron's locale codes did not become picker rows");
    }

    private static void LanguageFollowsTheModel(ModeRepository repository)
    {
        var modes = new ModesViewModel(repository) { ProviderType = "local", LocalEngine = "whisper", TranscriptionModel = "base" };
        modes.Language = "cy";
        Check(modes.SelectedLanguage == "cy" && modes.ShowLanguagePicker && !modes.IsEnglishOnlyModel, "Whisper did not offer Welsh");
        Check(ReferenceEquals(modes.Languages, modes.Languages), "the picker's list is rebuilt on every read");

        // The list must reach the picker while the old language is still in place.
        string? languageAtListChange = null;
        modes.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ModesViewModel.Languages)) languageAtListChange ??= modes.Language;
        };
        modes.LocalTranscriptionModel = "base.en";
        Check(modes is { Language: "en", IsEnglishOnlyModel: true, ShowLanguagePicker: false }, "an English-only model kept another language");
        Check(languageAtListChange == "cy", "the picker got its new list after the new language");
        modes.SelectedLanguage = "de";
        Check(modes.Language == "en", "a hidden picker changed the language");

        modes.LocalEngine = "parakeet";
        modes.LocalTranscriptionModel = "parakeet-v3";
        Check(modes.Languages.Contains("de") && !modes.Languages.Contains("cy") && modes.Language == "en", "Parakeet v3 does not list its own languages");

        modes.IsYourProviderSource = true;
        modes.CloudProvider = "openai";
        modes.SelectedLanguage = "cy";
        modes.CloudProvider = "mistral";
        Check(modes.Languages.Contains("hi") && !modes.Languages.Contains("cy") && modes.Language == "auto",
            $"a language Voxtral Mini does not know stayed ({modes.Language})");
        modes.CloudTranscriptionModel = "voxtral-small-transcribe-3";
        Check(modes.Languages.Contains("bg"), "the list is the provider's, not the model's");
        modes.CloudProvider = "deepgram";
        modes.CloudTranscriptionModel = "nova-3-medical";
        Check(modes is { Language: "en", IsEnglishOnlyModel: true }, "Nova-3 Medical is English only");

        modes.IsHwCloudSource = true;
        modes.CloudAccuracyTier = "assemblyAI";
        modes.CloudTierModel = "universal-2";
        modes.SelectedLanguage = "ja";
        modes.CloudDomain = "medical";
        Check(modes.Languages.Select(code => code.Split('-')[0]).ToHashSet().SetEquals(["auto", "en", "es", "de", "fr"]),
            $"Medical Mode offers {string.Join(",", modes.Languages)}");
        Check(modes.Language == "auto", "Medical Mode kept Japanese");
        modes.SelectedLanguage = null;
        Check(modes.Language == "auto", "a cleared picker wiped the language");
    }

    private static async Task SavedLanguageIsKeptAsync(ModeRepository repository)
    {
        Mode Local(string model, string language) => new()
        {
            Name = "Languages " + Guid.NewGuid(), ProviderType = "local", LocalEngine = "whisper", Model = model, ModelType = model, Language = language,
        };
        var modes = new ModesViewModel(repository) { Selected = Local("base", "xx") };
        Check(modes.Language == "xx" && modes.SelectedLanguage == "xx" && modes.Languages[^1] == "xx", "an unknown saved language is hidden");
        modes.LocalTranscriptionModel = "small";
        Check(modes.Language == "xx", "a model with the same languages dropped the saved one");
        modes.LocalEngine = "parakeet";
        Check(!modes.Languages.Contains("xx") && modes.Language is "auto" or "en", "an unknown language followed the mode to another model");

        modes.Selected = Local("base", "EN");
        Check(modes.SelectedLanguage == "en" && modes.Languages.Count == ModeLanguages.All.Count, "another spelling of English was listed twice");

        // A mode saved before this change: English-only model, another language.
        var old = Local("base.en", "de");
        await repository.CreateSafelyAsync(old);
        await modes.RefreshAsync();
        modes.Selected = modes.Items.Single(item => item.Id == old.Id);
        await modes.SaveAsync();
        var saved = (await repository.ListAsync()).Single(item => item.Id == old.Id);
        Check(!modes.Status.HasError && saved.Language == "en", $"an English-only mode was saved as {saved.Language} ({modes.Status.Message})");
        await modes.DeleteAsync();
    }

    // ---- clean-up models --------------------------------------------------------------------

    private static async Task CleanUpModelFollowsTheProviderAsync(ModeRepository repository)
    {
        var modes = new ModesViewModel(repository) { PostProcessingMode = "cloud" };
        foreach (var provider in modes.PostProcessingProviders.Where(id => id is not ("hyperwhispercloud" or "custom")))
        {
            modes.PostProcessingProvider = provider;
            Check(modes.PostProcessingModels.Count > 0 && modes.PostProcessingModel == modes.PostProcessingModels[0]
                && modes.SelectedPostProcessingModel == modes.PostProcessingModel,
                $"{provider} opened on {modes.PostProcessingModel}, which it does not offer first");
            Check(ReferenceEquals(modes.PostProcessingModels, modes.PostProcessingModels), $"{provider}: the list is rebuilt on every read");
            foreach (var id in modes.PostProcessingModels)
                Check(ModesViewModel.PostProcessingModelLabel(id) is { Length: > 0 } name && name != id, $"{provider}: {id} has no name");
        }
        modes.PostProcessingProvider = "openai";
        modes.SelectedPostProcessingModel = "gpt-5.4";
        modes.SelectedPostProcessingModel = null;
        Check(modes.PostProcessingModel == "gpt-5.4", "a picker whose list was replaced wiped the model");
        modes.PostProcessingProvider = "custom";
        Check(modes is { ShowPostProcessingModelPanel: false, SelectedPostProcessingModel: null }, "a custom endpoint still shows the API key models");
        modes.PostProcessingProvider = "openai";
        modes.SelectedPostProcessingModel = "gpt-5.4";
        modes.IsPpHwCloudSource = true;
        modes.IsPpYourProviderSource = true;
        Check(modes.PostProcessingModel == "gpt-5.4", "a detour through HyperWhisper Cloud lost the model");

        // A retired id, another spelling, and nothing at all.
        foreach (var (stored, expected) in new[] { ("claude-haiku-4-5", "claude-haiku-5-5"), ("CLAUDE-HAIKU-5-5", "claude-haiku-5-5"), (null, "claude-haiku-5-5") })
        {
            modes.Selected = new Mode { Name = "Clean-up", PostProcessingMode = 1, PostProcessingProvider = "anthropic", LanguageModel = stored };
            Check(modes.SelectedPostProcessingModel == expected, $"a mode saved with {stored ?? "no model"} opened on {modes.PostProcessingModel}");
        }

        modes.NewCommand.Execute(null);
        modes.Name = "Clean-up model " + Guid.NewGuid();
        modes.IsPpYourProviderSource = true;
        modes.PostProcessingProvider = "groq";
        modes.SelectedPostProcessingModel = modes.PostProcessingModels[^1];
        await modes.SaveAsync();
        var saved = (await repository.ListAsync()).Single(item => item.Name == modes.Name);
        Check(!modes.Status.HasError && saved is { PostProcessingProvider: "groq" } && saved.LanguageModel == modes.PostProcessingModels[^1],
            $"the picked model was not saved ({modes.Status.Message})");
        await modes.DeleteAsync();
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Mode editor pickers: " + message);
    }
}
