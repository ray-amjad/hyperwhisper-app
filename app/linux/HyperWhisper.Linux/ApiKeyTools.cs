using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using HyperWhisper.ModelReadiness;
using HyperWhisper.PortableApplication.ViewModels;

namespace HyperWhisper.Linux;

/// <summary>
/// What macOS puts around an API key field: an eye that shows what was typed, and Test Connection,
/// which asks the provider about the key before it is saved. It serves the key list and the small
/// window for one provider. With nothing typed it tests the saved key.
/// </summary>
public sealed class ApiKeyTools : StackPanel
{
    public static readonly StyledProperty<TextBox?> KeyInputProperty =
        AvaloniaProperty.Register<ApiKeyTools, TextBox?>(nameof(KeyInput));
    public static readonly StyledProperty<CredentialAccount?> AccountProperty =
        AvaloniaProperty.Register<ApiKeyTools, CredentialAccount?>(nameof(Account));
    public static readonly StyledProperty<Func<string, string?, CancellationToken, Task<ReadinessState>>?> TesterProperty =
        AvaloniaProperty.Register<ApiKeyTools, Func<string, string?, CancellationToken, Task<ReadinessState>>?>(nameof(Tester));

    private readonly Button _test = new() { Name = "KeyTestButton" };
    private readonly TextBlock _result = new()
    {
        Name = "KeyTestResult", TextWrapping = TextWrapping.Wrap, FontSize = 12, IsVisible = false,
    };
    private readonly Button _eye = new() { Name = "KeyRevealButton", Width = 30, Height = 26, Padding = new Thickness(0),
        Background = Brushes.Transparent, BorderThickness = new Thickness(0),
    };
    private CancellationTokenSource? _run;

    public ApiKeyTools()
    {
        Spacing = 8;
        Children.Add(_test);
        Children.Add(_result);
        _eye.Classes.Add("iconAction");
        _eye.Content = new Avalonia.Controls.Shapes.Path
        {
            Stretch = Stretch.Uniform, Width = 14, Height = 14,
            [!Avalonia.Controls.Shapes.Path.DataProperty] = _eye.GetResourceObservable("HwIconEye").ToBinding(),
            [!Avalonia.Controls.Shapes.Shape.FillProperty] = _eye.GetResourceObservable("HwTextSecondaryBrush").ToBinding(),
        };
        _eye.Click += (_, _) => { if (KeyInput is { } input) { input.RevealPassword = !input.RevealPassword; } };
        _test.Click += OnTest;
        Forget();
    }

    public TextBox? KeyInput { get => GetValue(KeyInputProperty); set => SetValue(KeyInputProperty, value); }
    public CredentialAccount? Account { get => GetValue(AccountProperty); set => SetValue(AccountProperty, value); }
    public Func<string, string?, CancellationToken, Task<ReadinessState>>? Tester { get => GetValue(TesterProperty); set => SetValue(TesterProperty, value); }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == KeyInputProperty)
        {
            if (change.OldValue is TextBox old) { old.PropertyChanged -= OnInputChanged; old.InnerRightContent = null; }
            if (change.NewValue is TextBox input) { input.PropertyChanged += OnInputChanged; input.InnerRightContent = _eye; }
            Forget();
        }
        else if (change.Property == AccountProperty || change.Property == TesterProperty)
        {
            if (change.Property == AccountProperty && KeyInput is { } input) input.RevealPassword = false;
            Forget();
        }
    }

    private void OnInputChanged(object? sender, AvaloniaPropertyChangedEventArgs change)
    {
        // The field hides the key by itself when it loses the focus.
        if (change.Property == TextBox.RevealPasswordProperty) Refresh();
        if (change.Property != TextBox.TextProperty) return;
        // The next key starts hidden, whatever was done with this one.
        if (string.IsNullOrEmpty(KeyInput?.Text) && KeyInput is { } input) input.RevealPassword = false;
        Forget();
    }

    /// <summary>The answer was about another key, so it goes, and a running question is dropped.</summary>
    private void Forget()
    {
        _run?.Cancel();
        _run = null;
        _result.IsVisible = false;
        Refresh();
    }

    private void Refresh()
    {
        var typed = !string.IsNullOrWhiteSpace(KeyInput?.Text);
        IsVisible = Tester is not null;
        _test.IsVisible = Account?.CanTest == true;
        _test.IsEnabled = _run is null && Account is { } account && (typed || account.IsPresent);
        _test.Content = L(_run is null ? "linux.endpoint.test" : "onboarding.configure.test.testing");
        _eye.IsEnabled = !string.IsNullOrEmpty(KeyInput?.Text);
        var tip = L(KeyInput?.RevealPassword == true ? "settings.localApi.hide" : "settings.localApi.show");
        ToolTip.SetTip(_eye, tip);
        Avalonia.Automation.AutomationProperties.SetName(_eye, tip);
    }

    private async void OnTest(object? sender, RoutedEventArgs e)
    {
        if (Account is not { } account || Tester is not { } tester || _run is not null) return;
        var run = _run = new CancellationTokenSource();
        _result.IsVisible = false;
        Refresh();
        ReadinessState state;
        try { state = await tester(account.Account, string.IsNullOrWhiteSpace(KeyInput?.Text) ? null : KeyInput!.Text, run.Token); }
        catch (Exception) { state = ReadinessState.Unreachable; }
        if (!ReferenceEquals(_run, run)) return;
        _run = null;
        (_result.Text, var brush) = state switch
        {
            ReadinessState.Healthy => (L("onboarding.configure.test.healthy"), "HwSuccessForegroundBrush"),
            ReadinessState.Unauthorized => (L("onboarding.configure.test.unauthorized"), "HwWarningForegroundBrush"),
            ReadinessState.MissingCredential => (L("linux.credentials.not_stored"), "HwWarningForegroundBrush"),
            _ => (L("onboarding.configure.test.unreachable"), "HwWarningForegroundBrush"),
        };
        _result.Foreground = this.TryFindResource(brush, ActualThemeVariant, out var found) ? found as IBrush : null;
        _result.IsVisible = true;
        Refresh();
    }

    private static string L(string key) => (Application.Current as App)?.Localization[key] ?? key;
}
