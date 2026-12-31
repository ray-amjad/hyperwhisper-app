using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using HyperWhisper.Linux;
using HyperWhisper.PortableApplication.Persistence;

// The first-run window itself, on an empty profile, driven by its own buttons. The company is Meta:
// its key has no content-free check, so nothing here reaches the network.
static class OnboardingRenderTests
{
    public const string ProbeArgument = "--probe-onboarding";

    public static Task RunAsync() => XvfbProbe.RunAsync(ProbeArgument, "the first-run setup probe", "en", "1280x900");

    public static int RunProbe() => MainWindowProbe.Run(async probe =>
    {
        var onboarding = probe.Private<LinuxOnboardingViewModel>("_onboarding");
        var modes = new ModeRepository(new ApplicationDb(probe.Services.Paths));
        probe.Expect("a fresh profile opens setup", onboarding.IsVisible, true);
        probe.Expect("a quit half way offers setup again", Settings().Contains("onboarding.pending"), true);
        await Next(LinuxOnboardingStep.Permissions);
        // The box this runs in has no hyperwhisper-input group, so the fix is on screen with its command.
        probe.Expect("the missing permission shows its fix", probe.Named<Border>("OnboardingPermissionFix").IsEffectivelyVisible,
            onboarding.Permissions.HasFix);
        probe.Expect("Continue stays on without it", probe.Named<Button>("OnboardingNext").IsEnabled, true);
        await Next(LinuxOnboardingStep.Source);
        probe.Expect("Continue is off before a source is chosen", probe.Named<Button>("OnboardingNext").IsEnabled, false);
        probe.Named<RadioButton>("OnboardingSourceOwnKey").IsChecked = true;
        await MainWindowProbeContext.Settle();
        probe.Expect("only the chosen card is marked", string.Join(' ', ((string[])["Cloud", "OnDevice", "OwnKey"]).Where(name =>
            probe.Named<RadioButton>("OnboardingSource" + name).Parent is Border { BorderBrush: ISolidColorBrush brush }
            && brush.Color == ((ISolidColorBrush)probe.Window.FindResource("HwAccentBrush")!).Color)), "OwnKey");
        await Next(LinuxOnboardingStep.Setup);
        probe.Expect("the own-key step is shown", probe.Named<ComboBox>("OnboardingProvider").IsEffectivelyVisible, true);
        var meta = onboarding.Setup.Providers.First(provider => provider.Id == "meta");
        probe.Named<ComboBox>("OnboardingProvider").SelectedItem = meta;
        probe.Named<TextBox>("OnboardingProviderKey").Text = "test-key";
        await MainWindowProbeContext.Settle();
        probe.Named<Button>("OnboardingTestKey").Command!.Execute(null);
        await MainWindowProbeContext.Settle();
        probe.Expect("the key is stored", probe.Services.CredentialStore.Read("HyperWhisper", "MetaApiKey").Value is { Length: > 0 }, true);
        await Next(LinuxOnboardingStep.Microphone);
        var mode = (await modes.ListAsync()).Single();
        probe.Expect("the mode runs on the company", $"{mode.CloudProvider} {mode.PostProcessingMode}", "meta 0");
        probe.Expect("the selected mode follows", probe.Shell.Modes.Selected?.CloudProvider, "meta");

        await Next(LinuxOnboardingStep.Test);
        probe.Expect("Record follows the gate", probe.Named<Button>("OnboardingRecord").IsEffectivelyEnabled, onboarding.IsTestReady);
        await Next(LinuxOnboardingStep.Done);
        probe.Expect("the summary names the source", onboarding.SourceSummary, "Meta · your own key");
        probe.Expect("the summary is on screen", probe.Named<StackPanel>("OnboardingDoneStep").IsEffectivelyVisible, true);
        probe.Expect("the summary has nothing to skip", probe.Named<Button>("OnboardingSkip").IsEffectivelyVisible, false);
        Click("OnboardingBack");
        await MainWindowProbeContext.Settle();

        Click("OnboardingSkip");
        await MainWindowProbeContext.Settle(700);
        mode = (await modes.ListAsync()).Single();
        probe.Expect("Skip puts the mode back", $"{mode.CloudProvider} {mode.PostProcessingMode}", "hyperwhisper 1");
        probe.Expect("Skip takes the key away", probe.Services.CredentialStore.Read("HyperWhisper", "MetaApiKey").Value is { Length: > 0 }, false);
        probe.Expect("setup is closed", onboarding.IsVisible, false);
        probe.Expect("setup is not offered again", Settings().Contains("onboarding.pending"), false);

        string Settings() => File.ReadAllText(Path.Combine(probe.Services.Paths.ConfigDirectory, "settings.json"));

        async Task Next(LinuxOnboardingStep step)
        {
            Click("OnboardingNext");
            await MainWindowProbeContext.Settle(500);
            probe.Expect("step", onboarding.Step, step);
        }

        void Click(string name) => probe.Named<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }, freshProfile: true);
}
