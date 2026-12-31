using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using HyperWhisper.Services;
using HyperWhisper.Services.AppShell;
using Shape = System.Windows.Shapes.Path;

namespace HyperWhisper.Utilities;

/// <summary>
/// Turns every window around in Arabic and Hebrew, as macOS does by itself.
///
/// The direction goes on a window's CONTENT, not on the window: a window that is right to left
/// itself gets a mirrored Win32 frame, and the main window's own title bar buttons are
/// hit-tested in unmirrored coordinates. A Page needs its own value, because a Frame passes no
/// inherited values on to the page inside it.
/// </summary>
internal static class RightToLeftLayout
{
    private static bool _installed;

    public static bool IsActive =>
        TextDirection.IsRightToLeft(Resources.Strings.Culture ?? CultureInfo.CurrentUICulture);

    /// <summary>Called from App's constructor, before any window is built. Does nothing in other languages.</summary>
    public static void Install()
    {
        if (_installed || !IsActive) return;
        _installed = true;

        KeepDrawingsAsDrawn();
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent,
            new RoutedEventHandler((sender, _) => Turn((sender as Window)?.Content)));
        EventManager.RegisterClassHandler(typeof(Page), FrameworkElement.LoadedEvent,
            new RoutedEventHandler((sender, _) => Turn(sender)));
    }

    internal static void Turn(object? content)
    {
        if (content is FrameworkElement root)
            root.FlowDirection = System.Windows.FlowDirection.RightToLeft;
    }

    /// <summary>
    /// Icons and check marks are Paths, and WPF would mirror them. Images already stay as drawn;
    /// this gives a Path the same default style that WPF gives an Image.
    /// </summary>
    private static void KeepDrawingsAsDrawn()
    {
        try
        {
            var asDrawn = new Style(typeof(Shape));
            asDrawn.Setters.Add(new Setter(FrameworkElement.FlowDirectionProperty, System.Windows.FlowDirection.LeftToRight));
            asDrawn.Seal();
            FrameworkElement.StyleProperty.OverrideMetadata(typeof(Shape), new FrameworkPropertyMetadata(asDrawn));
        }
        catch (Exception ex)
        {
            // Mirrored icons are a blemish; an app that does not start is not.
            LoggingService.Warn($"RightToLeftLayout: icons will be mirrored: {ex.Message}");
        }
    }
}
