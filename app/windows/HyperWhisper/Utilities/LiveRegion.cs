using System.Windows;
using System.Windows.Automation.Peers;

namespace HyperWhisper.Utilities;

/// <summary>
/// Makes a screen reader read a text that appears in a window without the focus. The element
/// needs AutomationProperties.LiveSetting in its XAML; WPF never raises the event by itself.
/// </summary>
internal static class LiveRegion
{
    public static void Announce(UIElement element)
    {
        if (!AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged)) return;

        (UIElementAutomationPeer.FromElement(element) ?? UIElementAutomationPeer.CreatePeerForElement(element))
            ?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }
}
