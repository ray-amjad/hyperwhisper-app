using System.Globalization;
using Avalonia.Data.Converters;
using HyperWhisper.PortableApplication.ViewModels;

namespace HyperWhisper.Linux;

/// <summary>"gpt-5.6-luna" becomes "GPT-5.6 Luna", from the list the model picker is built from.</summary>
public sealed class PostProcessingModelLabelConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => ModesViewModel.PostProcessingModelLabel(value as string);

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
