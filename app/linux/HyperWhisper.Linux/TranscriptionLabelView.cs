using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using HyperWhisper.Data.Entities;
using HyperWhisper.PortableApplication;

namespace HyperWhisper.Linux;

/// <summary>
/// The one control every place that names a mode's transcription model draws (option A): the
/// logo of the company that made the model on its brand tile, a small corner badge saying where
/// it runs (cloud = HyperWhisper Cloud, key = your own API key, chip = on this computer), then
/// the model's display name. The hover text spells all three out. Used by the mode cards, the
/// status bar and the History rows and detail pane; the tray menu is text only and builds its
/// line from the same <see cref="TranscriptionLabel"/> (<see cref="TranscriptionLabelText"/>).
///
/// Bind <see cref="Label"/> to a <see cref="TranscriptionLabel"/>, or bind <see cref="Mode"/> /
/// <see cref="Transcript"/> and the control resolves it through the shared helper.
/// </summary>
public sealed class TranscriptionLabelView : StackPanel
{
    /// <summary>Linux's catalog key for the machine in the on-device hover text ("on this computer").</summary>
    public const string OnDeviceKey = TranscriptionRoutePhrases.ThisComputerKey;

    public static readonly StyledProperty<TranscriptionLabel?> LabelProperty =
        AvaloniaProperty.Register<TranscriptionLabelView, TranscriptionLabel?>(nameof(Label));

    public static readonly StyledProperty<Mode?> ModeProperty =
        AvaloniaProperty.Register<TranscriptionLabelView, Mode?>(nameof(Mode));

    public static readonly StyledProperty<Transcript?> TranscriptProperty =
        AvaloniaProperty.Register<TranscriptionLabelView, Transcript?>(nameof(Transcript));

    /// <summary>
    /// Colour the model name by route (green on-device, accent for cloud), as the mode card does.
    /// Off, it takes the secondary text colour (status bar, History).
    /// </summary>
    public static readonly StyledProperty<bool> UseRouteColorProperty =
        AvaloniaProperty.Register<TranscriptionLabelView, bool>(nameof(UseRouteColor));

    /// <summary>False draws the logo and badge only, for a place that prints the name itself.</summary>
    public static readonly StyledProperty<bool> ShowNameProperty =
        AvaloniaProperty.Register<TranscriptionLabelView, bool>(nameof(ShowName), true);

    public static readonly StyledProperty<bool> OnModeCardProperty =
        AvaloniaProperty.Register<TranscriptionLabelView, bool>(nameof(OnModeCard));

    public TranscriptionLabel? Label { get => GetValue(LabelProperty); set => SetValue(LabelProperty, value); }
    public Mode? Mode { get => GetValue(ModeProperty); set => SetValue(ModeProperty, value); }
    public Transcript? Transcript { get => GetValue(TranscriptProperty); set => SetValue(TranscriptProperty, value); }
    public bool UseRouteColor { get => GetValue(UseRouteColorProperty); set => SetValue(UseRouteColorProperty, value); }
    public bool ShowName { get => GetValue(ShowNameProperty); set => SetValue(ShowNameProperty, value); }
    /// <summary>
    /// The mode card's larger logo; otherwise the inline size. Sizes live in the shared
    /// <see cref="TranscriptionLabelMetrics"/>, the same numbers Windows draws.
    /// </summary>
    public bool OnModeCard { get => GetValue(OnModeCardProperty); set => SetValue(OnModeCardProperty, value); }

    /// <summary>The logo tile's size for this placement.</summary>
    public double LogoSize => TranscriptionLabelMetrics.LogoSize(OnModeCard);

    /// <summary>The label this control currently draws (null draws nothing).</summary>
    public TranscriptionLabel? Effective { get; private set; }

    private static readonly LocalModelLabelConverter LocalNames = new();
    private static readonly ProviderLogoConverter Logos = new();

    public TranscriptionLabelView()
    {
        Orientation = Orientation.Horizontal;
        VerticalAlignment = VerticalAlignment.Center;
        Spacing = 5;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == LabelProperty || change.Property == ModeProperty
            || change.Property == TranscriptProperty || change.Property == UseRouteColorProperty
            || change.Property == OnModeCardProperty || change.Property == ShowNameProperty)
            Rebuild();
    }

    /// <summary>The label for a mode, naming on-device models from the portable model catalog.</summary>
    public static TranscriptionLabel? ForMode(Mode? mode) =>
        TranscriptionLabels.ForMode(mode, id => LocalNames.Convert(id, typeof(string), null, CultureInfo.InvariantCulture) as string);

    private void Rebuild()
    {
        Children.Clear();
        TranscriptionLabel? label;
        try
        {
            label = Label
                ?? (Mode is not null ? ForMode(Mode) : null)
                ?? (Transcript is not null ? TranscriptionLabels.ForHistory(Transcript) : null);
        }
        catch (Exception)
        {
            label = null; // A label is decoration; it must never take a list template down.
        }
        Effective = label;
        IsVisible = label is not null;
        if (label is null)
        {
            ToolTip.SetTip(this, null);
            return;
        }

        var size = LogoSize;
        var tile = new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(size * 0.25),
            Background = Brush.Parse(label.LogoChipColor),
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (label.LogoAssetName is { } asset
            && Logos.Convert(asset, typeof(IImage), null, CultureInfo.InvariantCulture) is Bitmap bitmap)
        {
            tile.Child = new Image { Source = bitmap, Margin = new Thickness(size * 0.14), Stretch = Stretch.Uniform };
        }
        else
        {
            tile.Child = new TextBlock
            {
                Text = label.Monogram,
                FontSize = size * 0.62,
                FontWeight = FontWeight.SemiBold,
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
        }

        // The route badge: a white disc ringed in the card colour, the glyph in the route colour.
        const double badgeSize = TranscriptionLabelMetrics.Badge;
        const double overhang = TranscriptionLabelMetrics.BadgeOverhang;
        var iconKey = label.Route switch
        {
            TranscriptionRoute.HyperWhisperCloud => "HwIconCloud",
            TranscriptionRoute.OwnKey => "HwIconKey",
            _ => "HwIconChip",
        };
        var badge = new Border
        {
            Width = badgeSize,
            Height = badgeSize,
            CornerRadius = new CornerRadius(badgeSize / 2),
            Background = Brush.Parse(TranscriptionLabelMetrics.BadgeDiscColor),
            BorderBrush = Resource("HwCardBackgroundBrush") ?? Brushes.Black,
            BorderThickness = new Thickness(TranscriptionLabelMetrics.BadgeRing),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, -overhang, -overhang),
            Child = Application.Current?.Resources.TryGetResource(iconKey, null, out var geometry) == true
                && geometry is Geometry g
                ? new Avalonia.Controls.Shapes.Path
                {
                    Data = g,
                    Fill = Brush.Parse(TranscriptionLabelMetrics.BadgeGlyphColor(label.Route)),
                    Stretch = Stretch.Uniform,
                    Width = TranscriptionLabelMetrics.BadgeGlyph,
                    Height = TranscriptionLabelMetrics.BadgeGlyph,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                }
                : null,
        };
        var logo = new Panel
        {
            Width = size,
            Height = size,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, overhang, 0),
            Children = { tile, badge },
        };
        Children.Add(logo);

        if (ShowName) Children.Add(new TextBlock
        {
            Text = label.ModelName,
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = UseRouteColor
                ? Resource(label.IsOnDevice ? "HwSuccessBrush" : "HwAccentBrush")
                : Resource("HwTextSecondaryBrush"),
        });
        ToolTip.SetTip(this, TranscriptionLabelText.Tooltip(label));
    }

    private IBrush? Resource(string key) =>
        this.TryFindResource(key, ActualThemeVariant, out var value) && value is IBrush brush ? brush
        : Application.Current?.TryFindResource(key, Application.Current.ActualThemeVariant, out var app) == true && app is IBrush appBrush ? appBrush
        : null;
}

/// <summary>
/// The text form of a <see cref="TranscriptionLabel"/> for places that can only draw a string (the
/// tray's StatusNotifierItem menu): "Grok Voice Transcribe 2 (HyperWhisper Cloud)", and the hover
/// text, both in the UI language. Company and model names stay as the catalog spells them.
/// </summary>
public static class TranscriptionLabelText
{
    /// <summary>A key from the app's catalog, or null before the app has one (English then).</summary>
    private static string? Text(string key) => (Application.Current as App)?.Localization[key];

    /// <summary>"Grok Voice Transcribe 2 · SpaceXAI · via HyperWhisper Cloud".</summary>
    public static string Tooltip(TranscriptionLabel label) =>
        label.Tooltip(TranscriptionLabelView.OnDeviceKey, Text);

    /// <summary>
    /// The route word: the mode editor's own Source label for that route (HyperWhisper Cloud /
    /// API key / On-device), so the tray says it in the language the editor does.
    /// </summary>
    public static string RouteWord(TranscriptionRoute route)
    {
        var (key, english) = route switch
        {
            TranscriptionRoute.HyperWhisperCloud => ("mode.editor.source.hyperwhisperCloud", "HyperWhisper Cloud"),
            TranscriptionRoute.OwnKey => ("mode.editor.source.yourProvider", "API key"),
            _ => ("mode.editor.source.onDevice", "On-device"),
        };
        var value = Text(key);
        return string.IsNullOrWhiteSpace(value) || value == key ? english : value;
    }

    /// <summary>"Default — Grok Voice Transcribe 2 (HyperWhisper Cloud)". The mode name is cut
    /// first so the model survives the tray's 60-character label cap.</summary>
    public static string TrayLine(string? modeName, TranscriptionLabel? label)
    {
        var name = modeName?.Trim() ?? string.Empty;
        if (label is null) return name;
        var suffix = $" — {label.ModelName} ({RouteWord(label.Route)})";
        const int cap = 60;
        var room = cap - suffix.Length;
        if (room < 8) return name;
        if (name.Length > room) name = name[..Math.Max(1, room - 1)].TrimEnd() + "…";
        return name + suffix;
    }
}

/// <summary>Whether a history row has a saved model label (true) or keeps its legacy provider text.</summary>
public sealed class HistoryHasModelLabelConverter : IValueConverter
{
    public static readonly HistoryHasModelLabelConverter Instance = new();
    public static readonly HistoryHasModelLabelConverter Inverse = new() { Invert = true };
    public bool Invert { get; init; }

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var has = value is Transcript t && TranscriptionLabels.ForHistory(t) is not null;
        if (Invert) return !has && value is Transcript legacy && !string.IsNullOrEmpty(legacy.TranscriptionProvider);
        return has;
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
