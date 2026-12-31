using HyperWhisper.ModelManagement;
using HyperWhisper.ModelReadiness;
using HyperWhisper.PortableApplication.Persistence;
using HyperWhisper.PortableApplication.ViewModels;

/// <summary>The language filter: names, every language, each model's own list, and kept over a restart.</summary>
static class LanguageFilterTests
{
    public static void Run(PortableModelManager manager, string root)
    {
        var languages = ModelLanguageFilter.Languages;
        Check(languages.Count > 60 && languages[0].Code == "en", $"the menu has {languages.Count} languages, first '{languages[0].Code}'");
        Check(languages.All(language => !string.IsNullOrWhiteSpace(language.DisplayName) && !language.Code.Contains('-')
            && language.DisplayName != language.Code), "a language has no name or is a region");
        Check(languages.Select(language => language.Code).Distinct().Count() == languages.Count, "a language is there twice");

        var files = new MemoryPrivateFiles();
        PortableSettingsService Settings()
        {
            var settings = new PortableSettingsService(files, Path.Combine(root, "language-settings.json"));
            settings.Load();
            return settings;
        }
        var kept = Settings();
        using (var library = new ModelLibraryViewModel(manager) { Settings = kept })
        {
            library.RestoreLanguageFilter();
            Check(!library.HasLanguageFilter, "a first start already filters");
            var all = library.Items.Count;
            var text = library.Items.Count(row => row.Capability.Workload == ModelWorkload.Text);
            bool Shows(string id) => library.Items.Any(row => row.ModelId == id);

            library.LanguageFilter = "ja";
            Check(library.LanguageFilterLabel == "Japanese" && library.EmptyStateText.Contains("Japanese", StringComparison.Ordinal),
                $"the filter shows '{library.LanguageFilterLabel}'");
            Check(library.Items.Count < all && !Shows("base.en") && Shows("base"), "Japanese kept an English-only model or lost Whisper");
            Check(library.Items.Count(row => row.Capability.Workload == ModelWorkload.Text) == text, "the filter hid text models");
            var speech = library.Items.Count - text;
            Check(library.LanguageCountText == $"{speech} of {all - text} support Japanese", $"the count says '{library.LanguageCountText}'");
            library.DeploymentFilter = ModelDeployment.Local;
            Check(library.LanguageCountText.StartsWith($"{library.Items.Count(row => row.Capability.Workload == ModelWorkload.Voice)} of ", StringComparison.Ordinal),
                $"the count ignores the other filters: '{library.LanguageCountText}'");
            library.DeploymentFilter = null;

            // Both Microsoft models share one provider list; the newer one speaks more.
            var newer = languages.Select(language => language.Code).FirstOrDefault(code =>
            {
                library.LanguageFilter = code;
                return Shows("mai-transcribe-2") && !Shows("mai-transcribe-1.5");
            });
            Check(newer is not null, "a Microsoft model claims the other one's languages");
            library.LanguageFilter = "nb";
            Check(library.LanguageFilter == "no" && Shows("mai-transcribe-2"), "Norwegian lost a provider that writes it as nb");
            library.LanguageFilter = "es-419";
            Check(library.LanguageFilter == "es" && library.LanguageFilterLabel == "Spanish", "a region is not its language");
        }

        using (var restarted = new ModelLibraryViewModel(manager) { Settings = Settings() })
        {
            restarted.RestoreLanguageFilter();
            Check(restarted.LanguageFilterLabel == "Spanish", $"after a restart the filter is '{restarted.LanguageFilterLabel}'");
            restarted.ClearFilters();
        }
        using var cleared = new ModelLibraryViewModel(manager) { Settings = Settings() };
        cleared.RestoreLanguageFilter();
        Check(!cleared.HasLanguageFilter, "a cleared filter came back");
        cleared.LanguageFilter = "klingon";
        Check(!cleared.HasLanguageFilter, "an unknown language filters");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
