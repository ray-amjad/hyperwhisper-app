using Avalonia.Controls;
using Avalonia.Interactivity;

namespace HyperWhisper.Linux;

/// <summary>The steps of the first-run setup. It holds no state: the view model decides every step.</summary>
internal sealed partial class OnboardingView : UserControl
{
    public OnboardingView() => InitializeComponent();

    /// <summary>The test button; the window owns the recorder.</summary>
    public event EventHandler? TestRequested;

    private LinuxOnboardingViewModel? Onboarding => DataContext as LinuxOnboardingViewModel;

    private void OnBackClick(object? sender, RoutedEventArgs e) => Onboarding?.Back();
    private void OnTestClick(object? sender, RoutedEventArgs e) => TestRequested?.Invoke(this, EventArgs.Empty);

    private async void OnNextClick(object? sender, RoutedEventArgs e)
    {
        if (Onboarding is { } onboarding) await onboarding.NextAsync();
    }

    private async void OnSkipClick(object? sender, RoutedEventArgs e)
    {
        if (Onboarding is { } onboarding) await onboarding.SkipAsync();
    }
}
