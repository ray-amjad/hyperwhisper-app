using HyperWhisper.PortableApplication;
using HyperWhisper.PortableApplication.Persistence;
using HyperWhisper.PortableApplication.ViewModels;
using HyperWhisper.Data.Entities;
using HyperWhisper.ModelManagement;
using HyperWhisper.SharedCore;
using HyperWhisper.Platform.Abstractions;

// What the mode editor's pickers offer, and what a change of model does to them.
static class ModeEditorPickerTests
{
    public static async Task RunAsync(ModeRepository repository, string root, Func<string, IAppPaths> pathsFor)
    {
        EveryVendorHasALanguageList(repository);
        LanguageFollowsTheModel(repository);
        await SavedLanguageIsKeptAsync(repository);
        await CleanUpModelFollowsTheProviderAsync(repository);
        MissingModelsAreNamed(repository);
        LocalCleanUpListsInstalledModels(repository, root);
        await ShellKnowsTheInstalledModelsAsync(root, pathsFor);
        NewModeRunsWhereItCan(repository);
        CardBadgeFollowsTheMode();
        await SavedEndpointsAreRowsAsync(repository, root);
        CloudModelsStateCostAndLimits(repository);
        CloudModelNotesMatchMacOs();
        await SmallNotesFollowTheFormAsync(repository);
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

    // ---- on-device models ------------------------------------------------------------------

    private static ModeEditorEnvironment Computer(HashSet<string> installed, bool account = true, params string[] files) =>
        new(model => installed.Contains(model.Id), () => files, () => account);

    private static void MissingModelsAreNamed(ModeRepository repository)
    {
        var installed = new HashSet<string> { "small", "parakeet-v2", "parakeet-v3" };
        var modes = new ModesViewModel(repository) { Environment = Computer(installed) };
        modes.NewCommand.Execute(null);
        modes.IsOnDeviceSource = true;
        Check(modes is { LocalEngine: "parakeet", TranscriptionModel: "parakeet-v3", ShowLocalModelMissing: false },
            $"On-device opened on {modes.TranscriptionModel}, not on the installed model macOS offers first");
        modes.LocalEngine = "whisper";
        Check(modes.TranscriptionModel == "small", $"Whisper opened on {modes.TranscriptionModel}, which is not installed");
        modes.LocalTranscriptionModel = "large-v3";
        Check(modes.ShowLocalModelMissing && modes.IsVoiceModelMissing("large-v3") && !modes.IsVoiceModelMissing("small"),
            "a model that is not on the disk is not flagged");
        modes.Name = "Kept";
        Check(modes.CanSave, "a missing model blocks Save, macOS keeps it");

        // The download lands while the dialog is open.
        modes.BeginEditorSession();
        var notified = false;
        modes.PropertyChanged += (_, e) => notified |= e.PropertyName == nameof(ModesViewModel.ShowLocalModelMissing);
        installed.Add("large-v3");
        modes.Environment!.NotifyInstalledModelsChanged();
        Check(notified && !modes.ShowLocalModelMissing, "the warning stayed after the download");
        modes.StopKeyNotices();
        notified = false;
        modes.Environment.NotifyInstalledModelsChanged();
        Check(!notified, "a closed editor still follows the downloads");

        // A saved mode opens on its own model, installed or not.
        modes.Selected = new Mode { Name = "Stored", ProviderType = "local", LocalEngine = "whisper", Model = "medium", ModelType = "medium" };
        Check(modes is { TranscriptionModel: "medium", ShowLocalModelMissing: true }, "opening a mode changed its missing model");
        Check(modes.CreateEditor(modes.Selected).ShowLocalModelMissing, "the dialog does not know the installed models");
        modes.IsHwCloudSource = true;
        Check(!modes.ShowLocalModelMissing, "a cloud mode warns about a download");
    }

    private static void NewModeRunsWhereItCan(ModeRepository repository)
    {
        void Expect(string when, HashSet<string> installed, bool account, string provider, string model, string language, string cleanUp)
        {
            var modes = new ModesViewModel(repository) { Environment = Computer(installed, account) };
            // Over the editor's previous mode, whose values must not leak into the new one.
            modes.Selected = new Mode { Name = "Before", ProviderType = "local", LocalEngine = "whisper", Model = "tiny.en", ModelType = "tiny.en", Language = "en" };
            modes.NewCommand.Execute(null);
            Check(modes.ProviderType == provider && (provider == "cloud" ? modes.IsHwCloudSource : modes.TranscriptionModel == model)
                && modes.Language == language && modes.PostProcessingMode == cleanUp,
                $"{when}: a new mode starts on {modes.ProviderType} {modes.TranscriptionModel} {modes.Language}, clean-up {modes.PostProcessingMode}");
        }
        Expect("account, model", ["base"], true, "cloud", "", "auto", "cloud");
        Expect("no account, no model", [], false, "cloud", "", "auto", "cloud");
        Expect("no account, only a clean-up model", [PortableModelCatalog.LocalLlm[0].Id], false, "cloud", "", "auto", "cloud");
        Expect("no account, Whisper", ["small", "large-v3"], false, "local", "small", "auto", "off");
        Expect("no account, English model", ["base.en"], false, "local", "base.en", "en", "off");
        Expect("no account, Parakeet too", ["base", "parakeet-v3"], false, "local", "parakeet-v3", "auto", "off");
    }

    private static void CardBadgeFollowsTheMode()
    {
        var installed = new HashSet<string> { "base", "parakeet-v3" };
        void Expect(ModeCardStatus expected, string when, Mode mode, ModeEditorEnvironment? environment = null) =>
            Check(ModeCardStatuses.For(mode, environment ?? Computer(installed)) == expected, $"{when}: the card's badge is not {expected}");
        Mode Whisper(string model, int cleanUp) => new() { ProviderType = "local", LocalEngine = "whisper", ModelType = model, Model = model, PostProcessingMode = cleanUp };

        Expect(ModeCardStatus.None, "cloud", new Mode { ProviderType = "cloud", Model = "base", PostProcessingMode = 0 });
        Expect(ModeCardStatus.Offline, "on-device, no clean-up", Whisper("base", 0));
        Expect(ModeCardStatus.Offline, "on-device, on-device clean-up", Whisper("base", 2));
        Expect(ModeCardStatus.None, "on-device, cloud clean-up", Whisper("base", 1));
        Expect(ModeCardStatus.ModelMissing, "missing model, cloud clean-up", Whisper("small", 1));
        Expect(ModeCardStatus.ModelMissing, "a model of another platform", Whisper("apple-speech-analyzer", 0));
        Expect(ModeCardStatus.Offline, "Parakeet", new Mode { ProviderType = "local", LocalEngine = "parakeet", LocalParakeetModel = "parakeet-v3", Model = "small" });
        Check(ModeCardStatuses.For(Whisper("small", 0), null) == ModeCardStatus.Offline, "without a model store a model counts as missing");
    }

    private static void LocalCleanUpListsInstalledModels(ModeRepository repository, string root)
    {
        var recommended = PortableModelCatalog.LocalLlm.Single(model => model.IsRecommended).Id;
        var other = PortableModelCatalog.LocalLlm.First(model => !model.IsRecommended).Id;
        var installed = new HashSet<string>();
        var modes = new ModesViewModel(repository) { Environment = Computer(installed) };
        modes.NewCommand.Execute(null);
        modes.Name = "Local";
        modes.IsPpOnDeviceSource = true;
        Check(modes.LocalPostProcessingModel == recommended && modes.LocalPostProcessingModels.SequenceEqual([recommended])
            && modes is { ShowLocalLlmMissing: true, CanSave: true }, "with nothing installed the recommended model is not offered as missing");

        installed.Add(other);
        modes.Environment = Computer(installed, true, "mine.gguf", other);
        modes.NewCommand.Execute(null);
        modes.IsPpOnDeviceSource = true;
        Check(modes.SelectedLocalPostProcessingModel == other && !modes.ShowLocalLlmMissing
            && modes.LocalPostProcessingModels.SequenceEqual([other, "mine.gguf"]), "the installed models are not what the picker lists");
        modes.SelectedLocalPostProcessingModel = "mine.gguf";
        modes.SelectedLocalPostProcessingModel = null;
        Check(modes is { LocalPostProcessingModel: "mine.gguf", ShowLocalLlmMissing: false }, "the user's own GGUF file cannot be picked");

        modes.Selected = new Mode { Name = "Old", PostProcessingMode = 2, PostProcessingProvider = "local_llm", LocalPostProcessingModel = "gone.gguf" };
        var list = modes.LocalPostProcessingModels;
        Check(modes is { SelectedLocalPostProcessingModel: "gone.gguf", ShowLocalLlmMissing: true } && list.SequenceEqual(["gone.gguf", other, "mine.gguf"]),
            "a mode's missing clean-up model disappeared from the editor");
        modes.SelectedLocalPostProcessingModel = other;
        Check(ReferenceEquals(list, modes.LocalPostProcessingModels), "picking a row shortened the list under the picker");
        modes.IsPpYourProviderSource = true;
        Check(modes is { PostProcessingProviderRow: "openai", SelectedPostProcessingModel.Length: > 0 },
            $"a mode with on-device clean-up opens API key on an empty provider ({modes.PostProcessingProvider}, {modes.SelectedPostProcessingModel})");

        var folder = Path.Combine(root, "llm");
        Check(ModeEditorEnvironment.GgufFiles(folder).Count == 0, "a missing folder is not empty");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "b.gguf"), "x");
        File.WriteAllText(Path.Combine(folder, "a.gguf.partial"), "x");
        File.WriteAllText(Path.Combine(folder, "C.GGUF"), "x");
        Check(ModeEditorEnvironment.GgufFiles(folder).SequenceEqual(["b.gguf", "C.GGUF"]), "the folder's GGUF files are not listed");
    }

    private static async Task ShellKnowsTheInstalledModelsAsync(string root, Func<string, IAppPaths> pathsFor)
    {
        var paths = pathsFor(Path.Combine(root, "shell"));
        var database = new ApplicationDb(paths);
        await database.InitializeAsync();
        using var http = new HttpClient();
        using var shell = new ApplicationShellViewModel(
            database, new PortableSettingsService(new MicrophonePickerTests.DiskPrivateFiles(), paths), modelManager: new PortableModelManager(paths, http));
        Check(shell.Modes.IsVoiceModelMissing("base") && shell.Modes.IsLocalLlmMissing("mine.gguf"), "the Modes page does not ask the model store");
        var folder = Path.Combine(paths.ModelsDirectory, "LLM");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "mine.gguf"), "x");
        shell.Modes.BeginEditorSession();
        shell.Modes.StopKeyNotices();
        Check(!shell.Modes.IsLocalLlmMissing("mine.gguf"), "a GGUF file in the models folder is not found");
    }

    // ---- saved custom endpoints --------------------------------------------------------------

    private static async Task SavedEndpointsAreRowsAsync(ModeRepository repository, string root)
    {
        const string url = "http://127.0.0.1:11434/v1/chat/completions";
        var settings = new PortableSettingsService(new MicrophonePickerTests.DiskPrivateFiles(), Path.Combine(root, "endpoints.json"));
        var keys = new Keys();
        var store = new CustomEndpointStore(settings, keys);
        var first = store.Add("Home server", url, "llama", "first-key", tested: true).Value!;
        var second = store.Add("Work server", url, "qwen", null).Value!;
        string Row(PortableCustomPostProcessingEndpoint endpoint) => $"custom:{endpoint.Id:D}";

        var modes = new ModesViewModel(repository, settings, keys);
        modes.NewCommand.Execute(null);
        modes.Name = "Endpoint " + Guid.NewGuid();
        Check(modes.PostProcessingProviders.TakeLast(3).SequenceEqual([Row(first), Row(second), "custom"])
            && modes.CustomEndpointLabel(Row(second)) == "Work server" && modes.CustomEndpointLabel("openai") is null,
            "the saved endpoints are not in the provider picker");
        modes.IsPpYourProviderSource = true;
        modes.PostProcessingProviderRow = Row(second);
        modes.PostProcessingProviderRow = null;
        Check(modes is { ShowCustomEndpointPanel: true, ShowPostProcessingModelPanel: false, CustomEndpointName: "Work server", CustomEndpointModel: "qwen" },
            "picking an endpoint does not show it");
        modes.PostProcessingProviderRow = Row(first);
        Check(modes.CustomEndpointName == "Home server", "the fields still show the other endpoint");
        await modes.SaveAsync();
        var saved = (await repository.ListAsync()).Single(item => item.Name == modes.Name);
        Check(!modes.Status.HasError && saved.PostProcessingProvider == Row(first) && saved.PostProcessingMode == 1
            && store.List().SequenceEqual([first, second]) && store.ReadApiKey(first.Id).Value == "first-key",
            $"the mode does not use the picked endpoint, or saving changed it ({modes.Status.Message})");

        // The last row still adds one, and the picker then names it.
        modes.PostProcessingProviderRow = "custom";
        Check(modes is { CustomEndpointName: "", CustomEndpointUrl: "" }, "a new endpoint starts with another one's address");
        (modes.CustomEndpointName, modes.CustomEndpointUrl, modes.CustomEndpointModel) = ("Third", url, "gemma");
        await modes.SaveAsync();
        var third = store.List().Single(item => item.Name == "Third");
        Check(store.List().Count == 3 && modes.PostProcessingProviderRow == Row(third) && modes.PostProcessingProviders[^2] == Row(third),
            "the new endpoint is not a row of the picker");

        // Another spelling of the stored id, then an endpoint the user deleted.
        modes.Selected = new Mode { Name = "Upper", PostProcessingMode = 1, PostProcessingProvider = Row(second).ToUpperInvariant() };
        Check(modes.PostProcessingProviderRow == Row(second), "the stored id's spelling hides the endpoint");
        store.Delete(second.Id);
        modes.ReloadCustomEndpoint();
        Check(modes is { PostProcessingProviderRow: "custom", CustomEndpointName: "" } && !modes.PostProcessingProviders.Contains(Row(second)),
            "a deleted endpoint stays in the picker");
        modes.Selected = modes.Items.Single(item => item.Id == saved.Id);
        await modes.DeleteAsync();
    }

    // ---- what a cloud model costs and lacks --------------------------------------------------

    private static void CloudModelsStateCostAndLimits(ModeRepository repository)
    {
        var modes = new ModesViewModel(repository);
        modes.NewCommand.Execute(null);
        Check(ModesViewModel.RecommendedCloudVendor == modes.CloudVendor, "the recommended company is not the one a new mode uses");
        int priced = 0, preview = 0, withoutVocabulary = 0;
        foreach (var group in SharedCoreBridge.CloudSttVendorGroups())
            foreach (var model in group.Models)
            {
                modes.CloudVendor = group.VendorKey;
                modes.CloudTierModel = model.ModelId;
                var expected = SharedCoreBridge.CloudSttCreditsPerMinute(model.TierId, model.ModelId);
                Check(modes.CloudCreditsPerMinute == (expected > 0 ? expected.ToString(expected >= 10 ? "F0" : "F1") : null)
                    && modes.ShowCloudCredits == expected > 0, $"{model.ModelId} shows {modes.CloudCreditsPerMinute} credits, not {expected}");
                Check(modes.CloudModelIsPreview == model.PreviewStatus && modes.CloudModelLacksVocabulary == !model.SupportsCustomVocabulary
                    && modes.ShowVocabularyUnsupportedWarning == !model.SupportsCustomVocabulary, $"{model.ModelId}'s limits are not shown");
                if (expected > 0) priced++;
                if (model.PreviewStatus) preview++;
                if (!model.SupportsCustomVocabulary) withoutVocabulary++;
            }
        Console.WriteLine($"  cloud models: {priced} priced, {preview} preview, {withoutVocabulary} without vocabulary");
        Check(priced > 10, "hardly any cloud model has a price");
        Check(SharedCoreBridge.SharedModelSupportsVocabulary("elevenLabs", "scribe_v1") == false
            && SharedCoreBridge.SharedModelSupportsVocabulary("elevenLabs", "scribe_v2") == true
            && SharedCoreBridge.SharedModelSupportsVocabulary("elevenLabs", "no-such-model") is null, "the catalog's vocabulary column is not read");

        modes.CloudAccuracyTier = "assemblyAI";
        modes.CloudTierModel = "universal-2";
        Check(!modes.ShowMedicalAddOnNote, "the add-on note shows without Medical Mode");
        modes.CloudDomain = "medical";
        Check(modes.ShowMedicalAddOnNote, "Medical Mode does not mention its extra cost");
        modes.CloudDomain = string.Empty;

        // Nova-3 drops vocabulary on auto-detect, on both routes.
        modes.CloudAccuracyTier = "deepgramNova3";
        modes.CloudTierModel = "nova-3-general";
        modes.Language = "auto";
        Check(modes.ShowNova3Warning, "Nova-3 on HyperWhisper Cloud does not warn about auto-detect");
        modes.Language = "de";
        Check(!modes.ShowNova3Warning, "Nova-3 warns although a language is set");
        modes.Language = "auto";
        modes.CloudAccuracyTier = "elevenLabsScribeV2";
        Check(!modes.ShowNova3Warning, "another engine shows the Nova-3 warning");

        modes.IsYourProviderSource = true;
        modes.CloudProvider = "openai";
        modes.CloudTranscriptionModel = "gpt-transcribe";
        Check(modes is { ShowCloudCredits: false, ShowCloudModelNote: true, ShowVocabularyUnsupportedWarning: false }
            && modes.CloudModelNote!.EndsWith("- $0.0045/min", StringComparison.Ordinal) && modes.IsPopularCloudModel("gpt-transcribe")
            && !modes.IsPopularCloudModel("whisper-1"), $"the API key model says '{modes.CloudModelNote}'");
        // Selected as saved: the retired model is the one the catalog marks.
        modes.Selected = new Mode { Name = "Old Scribe", ProviderType = "cloud", CloudProvider = "deepgram", CloudTranscriptionModel = "no-such-model" };
        Check(modes is { ShowVocabularyUnsupportedWarning: false, ShowCloudModelNote: false }, "an unknown model raises a warning or shows a note");
        modes.IsOnDeviceSource = true;
        modes.LocalEngine = "parakeet";
        Check(modes is { ShowVocabularyUnsupportedWarning: false, ShowCloudModelNote: false }, "Parakeet's text is corrected with the vocabulary, but the editor denies it");
    }

    private static void CloudModelNotesMatchMacOs()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "app/macos/hyperwhisper/Models/CloudTranscriptionCatalog.swift")))
            folder = folder.Parent;
        Check(folder is not null, "the macOS catalog was not found above the test");
        var source = File.ReadAllText(Path.Combine(folder!.FullName, "app/macos/hyperwhisper/Models/CloudTranscriptionCatalog.swift"));
        var rows = System.Text.RegularExpressions.Regex.Matches(source,
            @"CloudTranscriptionModel\(\s*id: ""(?<id>[^""]+)"",(?<body>.*?)pricePerSecond: (?<price>[^\n/]+(?:\s*/ [\d.]+)*)",
            System.Text.RegularExpressions.RegexOptions.Singleline);
        var offered = 0;
        foreach (System.Text.RegularExpressions.Match row in rows)
        {
            var body = row.Groups["body"].Value;
            if (body.Contains("isAvailable: false", StringComparison.Ordinal)) continue;
            offered++;
            string Value(string pattern) => System.Text.RegularExpressions.Regex.Match(body, pattern).Groups[1].Value;
            var id = row.Groups["id"].Value;
            var price = row.Groups["price"].Value.Trim() is "nil" ? (double?)null
                : row.Groups["price"].Value.Split('/').Select(part => double.Parse(part, System.Globalization.CultureInfo.InvariantCulture))
                    .Aggregate((left, right) => left / right) * 60;
            var note = CloudModelNotes.All.SingleOrDefault(item => item.ModelId == id && item.Provider == Value(@"provider: \.(\w+)"));
            Check(note is not null && note.Description == Value(@"description: ""([^""]*)""")
                && note.IsPopular == body.Contains("isPopular: true", StringComparison.Ordinal)
                && Math.Abs((note.DollarsPerMinute ?? -1) - (price ?? -1)) < 1e-6, $"{id} differs from macOS");
        }
        // Meta's row is built from the shared catalog on macOS, so it is the one extra here.
        Check(offered > 25 && CloudModelNotes.All.Count == offered + 1, $"macOS offers {offered} models, this list has {CloudModelNotes.All.Count}");
    }

    // ---- the counter, the privacy line and the last period -----------------------------------

    private static async Task SmallNotesFollowTheFormAsync(ModeRepository repository)
    {
        var modes = new ModesViewModel(repository);
        modes.NewCommand.Execute(null);
        modes.Name = "Notes " + Guid.NewGuid();
        modes.UserPromptEnabled = true;
        var notified = false;
        modes.PropertyChanged += (_, e) => notified |= e.PropertyName == nameof(ModesViewModel.UserSystemPromptCounter);
        modes.UserSystemPrompt = new string('x', 7999);
        Check(notified && modes.UserSystemPromptCounter == $"{7999:N0} / {8000:N0}" && !modes.IsUserSystemPromptFull, $"the counter says {modes.UserSystemPromptCounter}");
        modes.UserSystemPrompt += "x";
        Check(modes.IsUserSystemPromptFull, "a full prompt is not marked");
        modes.UserPromptEnabled = false;

        Check(modes.PrivacyNoticeProvider is null, "HyperWhisper Cloud is named as another company");
        modes.IsPpYourProviderSource = true;
        modes.PostProcessingProvider = "groq";
        Check(modes.PrivacyNoticeProvider == "groq", "the company that gets the text is not named");
        modes.PostProcessingProvider = "custom";
        Check(modes.PrivacyNoticeProvider is null, "a custom endpoint is named as a company");
        modes.IsPpOnDeviceSource = true;
        Check(modes.PrivacyNoticeProvider is null, "on-device clean-up names a company");

        modes.Punctuation = false;
        Check(!modes.ShowRemoveTrailingPeriod, "clean-up without punctuation still offers to remove the period");
        modes.PostProcessingEnabled = false;
        Check(modes is { ShowRemoveTrailingPeriod: true, ShowPunctuationOptions: false }, "without clean-up the last period cannot be removed");
        modes.RemoveTrailingPeriod = true;
        await modes.SaveAsync();
        var saved = (await repository.ListAsync()).Single(item => item.Name == modes.Name);
        Check(!modes.Status.HasError && saved is { RemoveTrailingPeriod: true, PostProcessingMode: 0, UserSystemPrompt: null },
            $"the switch was not saved, or the unticked prompt was ({modes.Status.Message})");
        await modes.DeleteAsync();
    }

    private sealed class Keys : ICredentialStore
    {
        private readonly Dictionary<string, byte[]> _values = [];
        public PlatformResult Write(string resource, string account, ReadOnlySpan<byte> secret)
        {
            _values[account] = secret.ToArray();
            return PlatformResult.Success();
        }
        public PlatformResult<byte[]?> Read(string resource, string account) =>
            PlatformResult<byte[]?>.Success(_values.TryGetValue(account, out var value) ? value.ToArray() : null);
        public PlatformResult Delete(string resource, string account)
        {
            _values.Remove(account);
            return PlatformResult.Success();
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Mode editor pickers: " + message);
    }
}
