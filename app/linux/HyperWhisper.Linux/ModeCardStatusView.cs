using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using HyperWhisper.Data.Entities;
using HyperWhisper.PortableApplication;

namespace HyperWhisper.Linux;

/// <summary>
/// The "Offline" or "Model missing" badge on a mode card. It listens for finished downloads, so a
/// card is right without a reload of the page.
/// </summary>
public sealed class ModeCardStatusView : Border
{
    public static readonly StyledProperty<Mode?> ModeProperty =
        AvaloniaProperty.Register<ModeCardStatusView, Mode?>(nameof(Mode));

    public static readonly StyledProperty<ModeEditorEnvironment?> EnvironmentProperty =
        AvaloniaProperty.Register<ModeCardStatusView, ModeEditorEnvironment?>(nameof(Environment));

    private readonly Avalonia.Controls.Shapes.Path _icon = new()
    {
        Width = 10, Height = 10, Stretch = Stretch.Uniform, VerticalAlignment = VerticalAlignment.Center,
    };
    private readonly TextBlock _text = new() { FontSize = 9, FontWeight = FontWeight.Medium, VerticalAlignment = VerticalAlignment.Center };
    private ModeEditorEnvironment? _followed;

    public Mode? Mode { get => GetValue(ModeProperty); set => SetValue(ModeProperty, value); }
    public ModeEditorEnvironment? Environment { get => GetValue(EnvironmentProperty); set => SetValue(EnvironmentProperty, value); }

    /// <summary>The badge drawn now, for tests.</summary>
    public ModeCardStatus Status { get; private set; }

    public ModeCardStatusView()
    {
        Padding = new Thickness(5, 2);
        CornerRadius = new CornerRadius(4);
        VerticalAlignment = VerticalAlignment.Center;
        IsVisible = false;
        Child = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3, Children = { _icon, _text } };
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == EnvironmentProperty && TopLevel.GetTopLevel(this) is not null) Follow(Environment);
        if (change.Property == ModeProperty || change.Property == EnvironmentProperty) Refresh();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Follow(Environment);
        Refresh();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Follow(null);
        base.OnDetachedFromVisualTree(e);
    }

    private void Follow(ModeEditorEnvironment? environment)
    {
        if (ReferenceEquals(_followed, environment)) return;
        if (_followed is not null) _followed.InstalledModelsChanged -= OnInstalledModelsChanged;
        _followed = environment;
        if (_followed is not null) _followed.InstalledModelsChanged += OnInstalledModelsChanged;
    }

    private void OnInstalledModelsChanged(object? sender, EventArgs args) => Dispatcher.UIThread.Post(Refresh);

    private void Refresh()
    {
        Status = Mode is { } mode ? ModeCardStatuses.For(mode, Environment) : ModeCardStatus.None;
        IsVisible = Status != ModeCardStatus.None;
        if (!IsVisible) return;
        var missing = Status == ModeCardStatus.ModelMissing;
        var tone = missing ? "HwWarning" : "HwSuccess";
        this[!BackgroundProperty] = new DynamicResourceExtension(tone + "BackgroundBrush");
        _icon[!Avalonia.Controls.Shapes.Shape.FillProperty] = new DynamicResourceExtension(tone + "ForegroundBrush");
        _text[!TextBlock.ForegroundProperty] = new DynamicResourceExtension(tone + "ForegroundBrush");
        _icon[!Avalonia.Controls.Shapes.Path.DataProperty] = new DynamicResourceExtension(missing ? "HwIconWarning" : "HwIconChip");
        var key = missing ? "linux.modes.badge.modelMissing" : "modes.badge.offline";
        _text.Text = (Application.Current as App)?.Localization[key] ?? key;
    }
}
