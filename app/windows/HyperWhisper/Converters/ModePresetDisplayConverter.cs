using System.Globalization;
using System.Windows.Data;
using HyperWhisper.Localization;
using HyperWhisper.Services;

namespace HyperWhisper.Converters;

/// <summary>Converts Mode.Preset to the preset's name for the mode card.</summary>
public class ModePresetDisplayConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        Loc.S(PresetLabel.KeyFor(value as string));

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
