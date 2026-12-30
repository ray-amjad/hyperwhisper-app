using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;

// Issue #2517. Choosing System default after Dark left the window blank: Avalonia clears
// ActualThemeVariant when RequestedThemeVariant goes back to Default, and no theme dictionary
// matches a null variant. This drives the three choices through the real settings and reads the
// variant and the brush the page's text is painted with.
static class ThemeSystemDefaultRenderTests
{
    public const string ProbeArgument = "--probe-theme-system-default";

    public static Task RunAsync() =>
        XvfbProbe.RunAsync(ProbeArgument, "the #2517 System default theme probe", "en", "1440x900");

    public static int RunProbe() => MainWindowProbe.Run(async probe =>
    {
        probe.Shell.Navigate("appearance");
        var platform = Application.Current!.PlatformSettings!;
        // Xvfb has no theme portal, so the platform reports light.
        probe.Expect("the platform's theme", platform.GetColorValues().ThemeVariant, PlatformThemeVariant.Light);
        await Choose("light", ThemeVariant.Light);
        await Choose("dark", ThemeVariant.Dark);
        await Choose("system", ThemeVariant.Light);

        // The desktop changes its theme: System default follows it, a fixed choice does not.
        await DesktopReports(PlatformThemeVariant.Dark);
        Check("system, desktop turned dark", ThemeVariant.Dark);
        await DesktopReports(PlatformThemeVariant.Light);
        Check("system, desktop turned light", ThemeVariant.Light);
        await Choose("light", ThemeVariant.Light);
        await DesktopReports(PlatformThemeVariant.Dark);
        Check("light, desktop turned dark", ThemeVariant.Light);

        async Task Choose(string mode, ThemeVariant expected)
        {
            probe.Shell.Settings.ThemeMode = mode;
            await MainWindowProbeContext.Settle(900);
            Check(mode, expected);
        }

        async Task DesktopReports(PlatformThemeVariant variant)
        {
            // What the theme portal's signal ends in; Avalonia gives no public way to raise it.
            typeof(DefaultPlatformSettings).GetMethod("OnColorValuesChanged", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(platform, [new PlatformColorValues { ThemeVariant = variant }]);
            await MainWindowProbeContext.Settle();
        }

        void Check(string step, ThemeVariant expected)
        {
            probe.Expect($"{step}: window variant", probe.Window.ActualThemeVariant, expected);
            var text = probe.Window.TryFindResource("HwTextPrimaryBrush", out var found) ? (found as SolidColorBrush)?.Color : null;
            probe.Expect($"{step}: text colour", text, Color.Parse(expected == ThemeVariant.Dark ? "#F5F5F7" : "#1D1D1F"));
        }
    });
}
