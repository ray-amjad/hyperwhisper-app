using System.Xml.Linq;

namespace HyperWhisper.AppShell.Tests;

/// <summary>A window's XAML, read as XML: WPF itself runs on Windows only.</summary>
internal static class XamlFile
{
    public static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";

    public static XElement Load(string name) =>
        XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Xaml", name)).Root!;

    public static IEnumerable<XElement> All(XElement root, string type) =>
        root.DescendantsAndSelf().Where(e => e.Name.LocalName == type);

    public static string? Get(XElement element, string attribute) => (string?)element.Attribute(attribute);

    /// <summary>The key in "{loc:Loc some.key}", or null.</summary>
    public static string? LocKey(string? value) =>
        value is { } v && v.StartsWith("{loc:Loc ", StringComparison.Ordinal) ? v[9..^1].Trim() : null;

    public static HashSet<string> KnownKeys() =>
        XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Strings.resx"))
            .Descendants("data").Select(d => (string)d.Attribute("name")!).ToHashSet();
}
