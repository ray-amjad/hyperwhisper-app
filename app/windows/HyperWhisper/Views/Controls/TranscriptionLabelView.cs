using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using HyperWhisper.PortableApplication;
using WpfBorder = System.Windows.Controls.Border;
using WpfBrush = System.Windows.Media.Brush;
using WpfColorConverter = System.Windows.Media.ColorConverter;
using WpfGrid = System.Windows.Controls.Grid;
using WpfHorizontalAlignment = System.Windows.HorizontalAlignment;
using WpfImage = System.Windows.Controls.Image;
using WpfOrientation = System.Windows.Controls.Orientation;
using WpfSolidColorBrush = System.Windows.Media.SolidColorBrush;
using WpfStackPanel = System.Windows.Controls.StackPanel;
using WpfVerticalAlignment = System.Windows.VerticalAlignment;

namespace HyperWhisper.Views.Controls;

/// <summary>
/// Option A's model label: the logo of the company that made the transcription model, a small
/// corner badge saying where it runs (cloud = HyperWhisper Cloud, key = the user's own API key,
/// chip = on this PC), and the model's display name. The hover text spells it out
/// ("Grok Voice Transcribe 2 · SpaceXAI · via HyperWhisper Cloud").
///
/// One control for the mode card, the status bar and the History rows, all fed from
/// <see cref="TranscriptionLabels"/> in the shared Application project so the three cannot drift
/// from Linux. Built in code (no XAML) because it is a handful of elements redrawn when
/// <see cref="Label"/> changes. A null label draws nothing.
/// </summary>
public sealed class TranscriptionLabelView : WpfUserControl
{
    /// <summary>Windows' catalog key for the machine in the on-device hover text ("on this PC").</summary>
    public const string OnDeviceKey = TranscriptionRoutePhrases.ThisPcKey;

    public static readonly DependencyProperty LabelProperty = DependencyProperty.Register(
        nameof(Label), typeof(TranscriptionLabel), typeof(TranscriptionLabelView),
        new PropertyMetadata(null, (d, _) => ((TranscriptionLabelView)d).Rebuild()));

    public static readonly DependencyProperty OnModeCardProperty = DependencyProperty.Register(
        nameof(OnModeCard), typeof(bool), typeof(TranscriptionLabelView),
        new PropertyMetadata(false, (d, _) => ((TranscriptionLabelView)d).Rebuild()));

    public static readonly DependencyProperty ShowModelNameProperty = DependencyProperty.Register(
        nameof(ShowModelName), typeof(bool), typeof(TranscriptionLabelView),
        new PropertyMetadata(true, (d, _) => ((TranscriptionLabelView)d).Rebuild()));

    public static readonly DependencyProperty UseRouteColorProperty = DependencyProperty.Register(
        nameof(UseRouteColor), typeof(bool), typeof(TranscriptionLabelView),
        new PropertyMetadata(false, (d, _) => ((TranscriptionLabelView)d).Rebuild()));

    public static readonly DependencyProperty MaxTextWidthProperty = DependencyProperty.Register(
        nameof(MaxTextWidth), typeof(double), typeof(TranscriptionLabelView),
        new PropertyMetadata(220.0, (d, _) => ((TranscriptionLabelView)d).Rebuild()));

    public TranscriptionLabelView()
    {
        FontSize = 11;
        VerticalAlignment = WpfVerticalAlignment.Center;
        Focusable = false;
    }

    public TranscriptionLabel? Label
    {
        get => (TranscriptionLabel?)GetValue(LabelProperty);
        set => SetValue(LabelProperty, value);
    }

    /// <summary>
    /// The mode card's larger logo (<see cref="TranscriptionLabelMetrics.CardLogo"/>); otherwise the
    /// inline size. Sizes live in <see cref="TranscriptionLabelMetrics"/>, shared with Linux.
    /// </summary>
    public bool OnModeCard
    {
        get => (bool)GetValue(OnModeCardProperty);
        set => SetValue(OnModeCardProperty, value);
    }

    /// <summary>The logo tile's size in DIPs for this placement.</summary>
    public double LogoSize => TranscriptionLabelMetrics.LogoSize(OnModeCard);

    public bool ShowModelName
    {
        get => (bool)GetValue(ShowModelNameProperty);
        set => SetValue(ShowModelNameProperty, value);
    }

    /// <summary>Draw the model name in the route colour (green on-device, blue cloud), as the mode card does.</summary>
    public bool UseRouteColor
    {
        get => (bool)GetValue(UseRouteColorProperty);
        set => SetValue(UseRouteColorProperty, value);
    }

    public double MaxTextWidth
    {
        get => (double)GetValue(MaxTextWidthProperty);
        set => SetValue(MaxTextWidthProperty, value);
    }

    /// <summary>The Segoe MDL2 glyph of a route's badge: chip, cloud or key.</summary>
    public static string BadgeGlyph(TranscriptionRoute route) => route switch
    {
        TranscriptionRoute.OnDevice => "",
        TranscriptionRoute.HyperWhisperCloud => "",
        _ => "",
    };

    private void Rebuild()
    {
        var label = Label;
        if (label is null)
        {
            Content = null;
            ToolTip = null;
            Visibility = Visibility.Collapsed;
            return;
        }
        Visibility = Visibility.Visible;
        ToolTip = HyperWhisper.Models.WindowsTranscriptionLabels.Tooltip(label);

        var size = LogoSize;
        var tile = new WpfBorder
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(Math.Max(2, size / 4.5)),
            Background = ChipBrush(label.LogoChipColor),
            VerticalAlignment = WpfVerticalAlignment.Center,
        };
        var logoPath = HyperWhisper.Models.ProviderAssets.PathFor(label.LogoAssetName);
        if (logoPath is not null)
        {
            tile.Child = new WpfImage
            {
                Source = LoadLogo(logoPath),
                Stretch = System.Windows.Media.Stretch.Uniform,
                Margin = new Thickness(size / 8),
            };
        }
        else
        {
            tile.Child = new WpfTextBlock
            {
                Text = label.Monogram,
                FontSize = size * 0.6,
                FontWeight = FontWeights.SemiBold,
                Foreground = WpfBrushes.White,
                HorizontalAlignment = WpfHorizontalAlignment.Center,
                VerticalAlignment = WpfVerticalAlignment.Center,
            };
        }

        // The route badge: a white disc ringed in the card colour, the glyph in the route colour.
        const double badgeSize = TranscriptionLabelMetrics.Badge;
        const double overhang = TranscriptionLabelMetrics.BadgeOverhang;
        var badge = new WpfBorder
        {
            Width = badgeSize,
            Height = badgeSize,
            CornerRadius = new CornerRadius(badgeSize / 2),
            BorderThickness = new Thickness(TranscriptionLabelMetrics.BadgeRing),
            Background = ChipBrush(TranscriptionLabelMetrics.BadgeDiscColor),
            HorizontalAlignment = WpfHorizontalAlignment.Right,
            VerticalAlignment = WpfVerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, -overhang, -overhang),
            Child = new WpfTextBlock
            {
                Text = BadgeGlyph(label.Route),
                FontFamily = new WpfFontFamily("Segoe MDL2 Assets"),
                // MDL2 glyphs fill their em box, so the font size is the glyph size.
                FontSize = TranscriptionLabelMetrics.BadgeGlyph,
                Foreground = ChipBrush(TranscriptionLabelMetrics.BadgeGlyphColor(label.Route)),
                HorizontalAlignment = WpfHorizontalAlignment.Center,
                VerticalAlignment = WpfVerticalAlignment.Center,
                TextAlignment = System.Windows.TextAlignment.Center,
            },
        };
        badge.SetResourceReference(WpfBorder.BorderBrushProperty, "CardBackgroundBrush");

        var logo = new WpfGrid
        {
            Width = size,
            Height = size,
            VerticalAlignment = WpfVerticalAlignment.Center,
            Margin = new Thickness(0, 0, overhang, 0),
        };
        logo.Children.Add(tile);
        logo.Children.Add(badge);

        var row = new WpfStackPanel { Orientation = WpfOrientation.Horizontal, VerticalAlignment = WpfVerticalAlignment.Center };
        row.Children.Add(logo);
        if (ShowModelName)
        {
            var text = new WpfTextBlock
            {
                Text = label.ModelName,
                FontSize = FontSize,
                Margin = new Thickness(4, 0, 0, 0),
                VerticalAlignment = WpfVerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = MaxTextWidth,
            };
            text.SetResourceReference(
                WpfTextBlock.ForegroundProperty,
                UseRouteColor
                    ? (label.IsOnDevice ? "SuccessBrush" : "AccentBrush")
                    : "TextSecondaryBrush");
            row.Children.Add(text);
        }
        Content = row;
    }

    private static readonly Dictionary<string, BitmapImage> LogoCache = new(StringComparer.Ordinal);

    private static BitmapImage? LoadLogo(string path)
    {
        if (LogoCache.TryGetValue(path, out var cached)) return cached;
        try
        {
            var image = new BitmapImage(new Uri($"pack://application:,,,{path}", UriKind.Absolute));
            image.Freeze();
            LogoCache[path] = image;
            return image;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static WpfBrush ChipBrush(string hex)
    {
        try
        {
            var brush = new WpfSolidColorBrush((WpfColor)WpfColorConverter.ConvertFromString(hex));
            brush.Freeze();
            return brush;
        }
        catch (Exception)
        {
            return WpfBrushes.DimGray;
        }
    }
}
