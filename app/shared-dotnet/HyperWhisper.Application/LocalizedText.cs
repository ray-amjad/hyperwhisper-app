using System.Globalization;

namespace HyperWhisper.PortableApplication.ViewModels;

/// <summary>A page's text through the head's localizer, with the English text when it has none.</summary>
internal static class LocalizedText
{
    public static string Format(Func<string, string?>? localize, string key, string english, params object?[] arguments)
    {
        string? template;
        // A head's localizer may throw on a key it lacks (Linux GetRequired); English then.
        try { template = localize?.Invoke(key); }
        catch (Exception) { template = null; }
        if (string.IsNullOrEmpty(template)) template = english;
        try { return arguments.Length == 0 ? template : string.Format(CultureInfo.CurrentCulture, template, arguments); }
        catch (FormatException) { return string.Format(CultureInfo.InvariantCulture, english, arguments); }
    }
}
