using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace HyperWhisper.Linux;

/// <summary>The steps of the first-run setup. It holds no state: the view model decides every step.</summary>
internal sealed partial class OnboardingView : UserControl
{
    private LinuxOnboardingViewModel? _shown;

    public OnboardingView() => InitializeComponent();

    // A step opens at its top, not where the longer step before it was scrolled to.
    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_shown is not null) _shown.PropertyChanged -= OnOnboardingChanged;
        _shown = Onboarding;
        if (_shown is not null) _shown.PropertyChanged += OnOnboardingChanged;
    }

    private void OnOnboardingChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LinuxOnboardingViewModel.Step)) OnboardingScroll.Offset = default;
    }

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
