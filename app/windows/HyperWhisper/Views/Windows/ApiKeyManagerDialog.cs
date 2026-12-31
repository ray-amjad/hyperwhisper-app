using System.Windows;
using HyperWhisper.Localization;
using HyperWhisper.Utilities;
using HyperWhisper.Views.Pages.Settings;

namespace HyperWhisper.Views.Windows;

/// <summary>The API keys page in a window of its own, over the Model Library or the mode editor.</summary>
internal static class ApiKeyManagerDialog
{
    internal static void Show(Window? owner)
    {
        var window = new Window
        {
            Title = Loc.S("settings.nav.apiKeys"),
            Width = 760,
            Height = 760,
            Owner = owner,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        // A resource reference, not FindResource: the theme brushes are frozen,
        // so a copied brush would keep this theme after a switch (issue #2386).
        window.SetResourceReference(Window.BackgroundProperty, "ContentBackgroundBrush");
        var apiKeysPage = new ApiKeysSettingsPage();
        apiKeysPage.SetResourceReference(System.Windows.Controls.Page.BackgroundProperty, "ContentBackgroundBrush");
        window.Content = apiKeysPage;

        // 760 DIP is taller than a 1080p work area at 175% (issue #1500).
        WindowWorkAreaFit.Attach(window);
        window.ShowDialog();
    }
}
