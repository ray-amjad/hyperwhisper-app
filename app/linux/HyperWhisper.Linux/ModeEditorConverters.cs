using System.Globalization;
using Avalonia.Data.Converters;
using HyperWhisper.Linux.Localization;
using HyperWhisper.PortableApplication.ViewModels;

namespace HyperWhisper.Linux;

/// <summary>
/// A provider id becomes macOS' "Your transcription is ONLY sent to OpenAI for post-processing.",
/// with the name the provider picker above it shows.
/// </summary>
public sealed class PrivacyNoticeConverter(AvaloniaLocalizationBridge localization, OptionLabelConverter labels) : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is string id
            ? localization.Format("linux.modes.postProcessing.privacyNotice", labels.Convert(id, typeof(string), "provider.", culture))
            : string.Empty;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>"gpt-5.6-luna" becomes "GPT-5.6 Luna", from the list the model picker is built from.</summary>
public sealed class PostProcessingModelLabelConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => ModesViewModel.PostProcessingModelLabel(value as string);

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
