using HyperWhisper.Data.Entities;
using HyperWhisper.Linux;
using HyperWhisper.ModelReadiness;
using static OnboardingFlowTests;

static class OnboardingSetupTests
{
    private static string Text(string key) => key switch
    {
        "onboarding.setup.onDevice.error" or "onboarding.setup.cloud.error" or "onboarding.setup.provider.error"
            or "onboarding.setup.onDevice.download" or "onboarding.setup.onDevice.downloading" => key + " {0}",
        _ => key,
    };

    public static async Task CloudKey()
    {
        var backend = new FakeOnboardingBackend { ActivationError = "The account key was rejected." };
        var setup = new LinuxOnboardingSetupViewModel(backend, Text) { IsCloud = true };
        setup.AccountKey = "not a key at all";
        Check(setup.ShowsAccountKeyFormatHint && !setup.CanActivate, "text that cannot be a key could be sent");
        await setup.ActivateAsync();
        Check(backend.Calls.Count == 0, "text that cannot be a key was sent");

        setup.AccountKey = "  HW-1234-5678\n";
        await setup.ActivateAsync();
        Check(backend.Calls.SequenceEqual(["activate HW-1234-5678"]), "the key was not trimmed");
        Check(!setup.IsReady && setup.CloudError == "onboarding.setup.cloud.error The account key was rejected."
            && setup.AccountKey.Contains("HW-1234-5678"), "a refused key was cleared or counted");
        setup.AccountKey = "HW-1234-5679";
        Check(!setup.HasCloudError, "the error stayed under a corrected key");

        backend.ActivationError = null;
        await setup.ActivateAsync();
        Check(setup.IsReady && setup.AccountKey.Length == 0 && setup.CloudCreditsText == "120.0 onboarding.configure.cloud.creditsCaption",
            "an active key did not show its balance, or stayed on screen");
        Check(setup.Choice == new LinuxOnboardingChoice(LinuxOnboardingSource.Cloud), "an active account is not the choice");

        // The account found at start-up arrives after setup opened.
        var late = new FakeOnboardingBackend();
        var waiting = new LinuxOnboardingSetupViewModel(late, Text) { IsCloud = true };
        var raised = 0;
        waiting.Changed += (_, _) => raised++;
        late.SetCloud(true, null);
        Check(waiting.IsReady && raised > 0 && waiting.CloudCreditsText is null, "a late account did not open the step");
    }

    public static async Task LocalModel()
    {
        var backend = new FakeOnboardingBackend();
        var setup = new LinuxOnboardingSetupViewModel(backend, Text) { IsOnDevice = true };
        Check(setup.HasOnDevice && setup.SelectedModel?.Model == FakeOnboardingBackend.Small, "the recommended model is not the pick");
        await setup.RefreshInstalledModelsAsync();
        Check(!setup.IsReady && setup.CanDownload && setup.DownloadLabel.EndsWith("Base"), "a missing model is not offered");

        var finish = new TaskCompletionSource<string?>();
        Action<double>? report = null;
        backend.Download = progress => { report = progress; return finish.Task; };
        var download = setup.DownloadAsync();
        report!(0.427);
        Check(setup.IsDownloading && !setup.CanDownload && setup.DownloadPercent == 42 && setup.DownloadText.EndsWith("42"),
            "the progress is not shown");
        await setup.DownloadAsync();
        Check(backend.Calls.Count == 1, "a second download started beside the first");
        finish.SetResult("No space left.");
        await download;
        Check(!setup.IsReady && setup.CanDownload && setup.DownloadError == "onboarding.setup.onDevice.error No space left.",
            "a failed download was not named, or could not be tried again");

        backend.Download = _ => Task.FromResult<string?>(string.Empty);
        await setup.DownloadAsync();
        Check(!setup.HasDownloadError && !setup.IsReady, "a stopped download read as an error");

        setup.SelectedModel = setup.Models[1];
        backend.Download = _ => Task.FromResult<string?>(null);
        await setup.DownloadAsync();
        Check(setup.IsReady && setup.Choice?.Model == FakeOnboardingBackend.Large, "a downloaded model is not the choice");
        setup.SelectedModel = null;
        Check(setup.SelectedModel is not null, "a list that let go of its selection cleared the choice");

        // Someone who already has a model is not asked for another one.
        var owned = new FakeOnboardingBackend();
        owned.Installed.Add("parakeet-v3");
        var ready = new LinuxOnboardingSetupViewModel(owned, Text) { IsOnDevice = true };
        await ready.RefreshInstalledModelsAsync();
        Check(ready.IsReady && ready.SelectedModel?.Model == FakeOnboardingBackend.Large, "an installed model was not found");
        Check(!new LinuxOnboardingSetupViewModel(new FakeOnboardingBackend { Models = [] }, Text).HasOnDevice,
            "on-device is offered with no local engine");
    }

    public static async Task OwnKey()
    {
        var backend = new FakeOnboardingBackend();
        var setup = new LinuxOnboardingSetupViewModel(backend, Text) { IsOwnKey = true };
        Check(setup.SelectedProvider == FakeOnboardingBackend.OpenAi && !setup.CanTestKey, "the card opens with no company");
        setup.ProviderKey = "for OpenAI";
        setup.SelectedProvider = FakeOnboardingBackend.Groq;
        Check(setup.ProviderKey.Length == 0, "a key typed for one company stayed for another");
        setup.SelectedProvider = FakeOnboardingBackend.OpenAi;

        backend.KeyTest = () => Task.FromResult(ProviderHealthOutcome.Unauthorized);
        setup.ProviderKey = " secret-1 ";
        await setup.TestKeyAsync();
        Check(setup.IsKeyFailure && setup.KeyMessage == "onboarding.configure.test.unauthorized" && !setup.CanSaveKey,
            "a rejected key could be saved");
        backend.KeyTest = () => throw new HttpRequestException();
        await setup.TestKeyAsync();
        Check(setup.KeyMessage == "onboarding.configure.test.unreachable" && !setup.CanSaveKey, "a failed check passed");

        // The answer about a key that is no longer in the box, or about another company, is dropped.
        var answer = new TaskCompletionSource<ProviderHealthOutcome>();
        backend.KeyTest = () => answer.Task;
        var test = setup.TestKeyAsync();
        setup.ProviderKey = "secret-2";
        answer.SetResult(ProviderHealthOutcome.Healthy);
        await test;
        Check(!setup.CanSaveKey && !setup.HasKeyMessage && setup.CanTestKey, "an old answer approved a new key");

        backend.KeyTest = () => Task.FromResult(ProviderHealthOutcome.Healthy);
        await setup.TestKeyAsync();
        Check(setup.CanSaveKey && setup.KeyMessage == "onboarding.configure.test.healthy" && !setup.IsReady, "a good key is not ready to save");
        backend.SaveError = "locked";
        setup.SaveKey();
        Check(!setup.IsReady && setup.KeyMessage == "onboarding.setup.provider.error locked" && setup.ProviderKey == "secret-2",
            "a key that was not stored counted, or was lost");
        backend.SaveError = null;
        setup.SaveKey();
        Check(setup.IsReady && backend.Keys["openai"] == "secret-2" && setup.ProviderKey.Length == 0
            && setup.KeyMessage == "onboarding.setup.provider.saved", "the tested key was not stored, or stayed on screen");
        Check(setup.Choice == new LinuxOnboardingChoice(LinuxOnboardingSource.OwnKey, Provider: FakeOnboardingBackend.OpenAi),
            "the company is not the choice");

        setup.SelectedProvider = FakeOnboardingBackend.Groq;
        Check(!setup.IsReady && !setup.HasKeyMessage, "one company's key counted for another");
        // A company with no way to check a key: stored, and the line says it is not checked yet.
        backend.KeyTest = () => Task.FromResult(ProviderHealthOutcome.Unsupported);
        setup.ProviderKey = "secret-3";
        await setup.TestKeyAsync();
        Check(setup.IsReady && setup.KeyMessage == "onboarding.configure.test.unverified", "an uncheckable key is a dead end");
        setup.SelectedProvider = FakeOnboardingBackend.OpenAi;
        Check(setup.IsReady && setup.KeyMessage == "onboarding.setup.provider.saved", "a stored key was forgotten");
    }

    public static async Task ModeMapping()
    {
        Check(LiveLinuxOnboardingBackend.OfferedModels(true, true).Select(model => model.Id)
            .SequenceEqual(["parakeet-v2", "parakeet-v3", "base", "large-v3-turbo"]), "the shortlist differs from macOS");
        var whisperOnly = LiveLinuxOnboardingBackend.OfferedModels(true, false);
        Check(whisperOnly.Select(model => model.Id).SequenceEqual(["base", "large-v3-turbo"]) && whisperOnly[0].IsRecommended,
            "a model no engine here can run is offered");
        Check(LiveLinuxOnboardingBackend.OfferedModels(false, false).Count == 0, "models are offered with no engine");

        string[] ids = ["openai", "groq", "elevenlabs", "mistral", "grok", "deepgram", "assemblyai", "soniox", "gemini", "geminitranscribe", "meta", "hyperwhisper"];
        var providers = LiveLinuxOnboardingBackend.OfferedProviders(ids, id => id);
        Check(providers.Count >= 10 && providers.All(provider => provider.Id != "hyperwhisper"), "the company list is wrong");
        var stored = providers.Select(provider => (UnifiedModelCatalog.CredentialAccountFor(provider.Id)!, "test-key"))
            .Append(("LicenseKey", "test-key")).ToArray();
        var readiness = new LinuxOnboardingModeReadiness(
            new OnboardingCredentials(stored), new OnboardingLocalModels("base", "large-v3-turbo", "parakeet-v2", "parakeet-v3"));
        Mode Seed() => new() { Name = "Hyper", ProviderType = "cloud", CloudProvider = "hyperwhisper", CloudAccuracyTier = "x", PostProcessingMode = 1, PostProcessingProvider = "hyperwhispercloud" };

        foreach (var provider in providers)
        {
            var mode = Seed();
            LiveLinuxOnboardingBackend.ApplyChoice(mode, new(LinuxOnboardingSource.OwnKey, Provider: provider));
            Check(mode is { ProviderType: "cloud", PostProcessingMode: 0, PostProcessingProvider: "none" } && mode.CloudProvider == provider.Id,
                $"{provider.Id} was not written");
            Check(await readiness.IsReadyAsync(mode), $"a mode on {provider.Id} with its key is not ready");
        }
        foreach (var model in LiveLinuxOnboardingBackend.OfferedModels(true, true))
        {
            var mode = Seed();
            LiveLinuxOnboardingBackend.ApplyChoice(mode, new(LinuxOnboardingSource.OnDevice, model));
            Check(mode.ProviderType == "local" && mode.LocalEngine == (model.IsParakeet ? "parakeet" : "whisper")
                && mode.PostProcessingMode == 0, $"{model.Id} would run on the wrong engine");
            Check(await readiness.IsReadyAsync(mode), $"a mode on {model.Id} is not ready");
        }
        var cloud = Seed();
        cloud.CloudTranscriptionModel = "whisper-1";
        LiveLinuxOnboardingBackend.ApplyChoice(cloud, new(LinuxOnboardingSource.Cloud));
        Check(cloud is { CloudProvider: "hyperwhisper", CloudTranscriptionModel: null, CloudAccuracyTier: "elevenLabsScribeV2", PostProcessingMode: 1 }
            && await readiness.IsReadyAsync(cloud), "HyperWhisper Cloud was not written");
    }
}
