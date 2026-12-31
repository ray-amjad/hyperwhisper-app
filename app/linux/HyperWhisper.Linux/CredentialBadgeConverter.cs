using System.Globalization;
using Avalonia.Data.Converters;
using HyperWhisper.Linux.Localization;
using HyperWhisper.PortableApplication.ViewModels;

namespace HyperWhisper.Linux;

/// <summary>
/// The word at the end of a line in the key list. With a badge name as the parameter it answers
/// whether the line has that badge, which is how the line picks its colour.
/// </summary>
public sealed class CredentialBadgeConverter(AvaloniaLocalizationBridge localization) : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not CredentialBadge badge) return null;
        if (parameter is string name) return badge.ToString() == name;
        return localization[badge switch
        {
            CredentialBadge.NotSet => "linux.credentials.not_stored",
            CredentialBadge.Saved => "linux.credentials.stored",
            // The word the Model Library uses for a key that works.
            CredentialBadge.Valid => "onboarding.configure.test.healthy",
            CredentialBadge.Invalid => "linux.credentials.state.invalid",
            CredentialBadge.Checking => "linux.credentials.state.checking",
            CredentialBadge.Unreachable => "linux.credentials.state.unreachable",
            _ => "linux.credentials.state.untested",
        }];
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
