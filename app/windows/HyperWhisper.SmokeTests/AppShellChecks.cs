// TRAY, MAIN WINDOW AND HOME
//
// The parts that need Windows: the tray icon drawn from the real app.ico and shown on a real
// NotifyIcon. The rules behind them are in HyperWhisper.AppShell.Tests.

using System.Drawing;
using System.Windows.Forms;
using HyperWhisper.Localization;
using HyperWhisper.Services;
using HyperWhisper.Services.AppShell;
using HyperWhisper.SharedCore;
using HyperWhisper.Utilities;
using HyperWhisper.Views.Pages.Settings;
using HyperWhisper.Views.Windows;

namespace HyperWhisper.SmokeTests;

internal static class AppShellChecks
{
    public static void RunAll(Action<string, Action> run, Func<System.Windows.Application> ensureApplication)
    {
        RunMenuChecks(run);
        RunLayoutChecks(run);
        RunAutoDeleteChecks(run, ensureApplication);

        run("tray: the icon is red while recording and the app's own icon again afterwards", () =>
        {
            using var notifyIcon = new NotifyIcon { Icon = new Icon(WindowIconDpi.IconPath) };
            var normal = notifyIcon.Icon;
            using var status = new TrayStatusIcon(notifyIcon);
            Assert(notifyIcon.Text == "HyperWhisper", $"idle text is '{notifyIcon.Text}'");

            status.Show(TrayActivity.Recording);
            Assert(!ReferenceEquals(notifyIcon.Icon, normal), "the icon did not change");
            Assert(notifyIcon.Text.Contains(Loc.S("menu.bar.state.recording")), $"recording text is '{notifyIcon.Text}'");
            using (var shown = notifyIcon.Icon!.ToBitmap())
            {
                Assert(shown.Size == normal!.Size, $"the icon changed size to {shown.Size}");
                // Inside the tile: the icon keeps a clear edge of about a tenth of its height.
                var tile = shown.GetPixel(shown.Width / 2, shown.Height * 4 / 5);
                Assert(tile is { R: > 200, G: < 120, B: < 120 }, $"the tile is not red: {tile}");
            }

            status.Show(TrayActivity.Processing);
            Assert(ReferenceEquals(notifyIcon.Icon, normal), "processing must show the normal icon");
            Assert(notifyIcon.Text.Contains(Loc.S("menu.bar.state.processing")), $"processing text is '{notifyIcon.Text}'");

            status.Show(TrayActivity.Idle);
            Assert(notifyIcon.Text == "HyperWhisper", $"idle text is '{notifyIcon.Text}'");
        });
    }

    private static void RunMenuChecks(Action<string, Action> run)
    {
        run("tray: the recording item shows the shortcut beside its text and registers nothing", () =>
        {
            using var item = new ToolStripMenuItem(Loc.S("menu.recording.toggle"));
            MainWindow.ShowShortcut(item, "Ctrl+Alt");
            Assert(item is { ShowShortcutKeys: true, ShortcutKeyDisplayString: "Ctrl+Alt" },
                $"the item shows '{item.ShortcutKeyDisplayString}'");
            Assert(item.ShortcutKeys == Keys.None, "the item registered a shortcut of its own");
        });
    }

    private static void RunLayoutChecks(Action<string, Action> run)
    {
        run("right to left: a window's content turns around and the window itself does not", () =>
        {
            var content = new System.Windows.Controls.Grid();
            var window = new System.Windows.Window { Content = content };
            RightToLeftLayout.Turn(window.Content);
            Assert(content.FlowDirection == System.Windows.FlowDirection.RightToLeft, "the content was not turned");
            Assert(window.FlowDirection == System.Windows.FlowDirection.LeftToRight, "the window was turned");
        });
    }

    private static void RunAutoDeleteChecks(Action<string, Action> run, Func<System.Windows.Application> ensureApplication)
    {
        run("auto-delete: minutes, hours and days are stored, and a backup gets whole days", () =>
        {
            ensureApplication();
            var settings = SettingsService.Instance;
            var (unit, value) = (settings.AutoDeleteTimeUnit, settings.AutoDeleteValue);
            try
            {
                settings.SetAutoDeleteAfter(PortableRetentionUnit.Hours, 30);
                Assert(settings is { AutoDeleteTimeUnit: PortableRetentionUnit.Hours, AutoDeleteValue: 30, AutoDeleteDaysOld: 2 },
                    $"30 hours read back as {settings.AutoDeleteValue} {settings.AutoDeleteTimeUnit}, {settings.AutoDeleteDaysOld} days");

                var page = new StorageSettingsPage();
                page.LoadAutoDeleteTime();
                Assert(page.AutoDeleteValueTextBox.Text == "30" && page.AutoDeleteUnitComboBox.SelectedIndex == 1,
                    $"the page shows '{page.AutoDeleteValueTextBox.Text}' and row {page.AutoDeleteUnitComboBox.SelectedIndex}");

                page.AutoDeleteUnitComboBox.SelectedIndex = 0;
                Assert(settings is { AutoDeleteTimeUnit: PortableRetentionUnit.Minutes, AutoDeleteValue: 30, AutoDeleteDaysOld: 1 },
                    $"30 minutes read back as {settings.AutoDeleteValue} {settings.AutoDeleteTimeUnit}");

                // A backup gives the minutes back, not the day they round up to.
                var backup = UniversalBackupMapper.BuildPlatformExtensions(settings);
                settings.AutoDeleteDaysOld = 90;
                UniversalBackupMapper.ApplyWindowsPlatformSettings(backup, settings);
                Assert(settings is { AutoDeleteTimeUnit: PortableRetentionUnit.Minutes, AutoDeleteValue: 30 },
                    $"30 minutes came back from the backup as {settings.AutoDeleteValue} {settings.AutoDeleteTimeUnit}");

                // Days, as an older backup has them, must replace the unit too.
                settings.AutoDeleteDaysOld = 14;
                Assert(settings is { AutoDeleteTimeUnit: PortableRetentionUnit.Days, AutoDeleteValue: 14 },
                    $"14 days read back as {settings.AutoDeleteValue} {settings.AutoDeleteTimeUnit}");
            }
            finally
            {
                settings.SetAutoDeleteAfter(unit, value);
            }
        });
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
