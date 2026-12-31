// TRAY, MAIN WINDOW AND HOME
//
// The parts that need Windows: the tray icon drawn from the real app.ico and shown on a real
// NotifyIcon. The rules behind them are in HyperWhisper.AppShell.Tests.

using System.Drawing;
using System.Windows.Forms;
using HyperWhisper.Localization;
using HyperWhisper.Services.AppShell;
using HyperWhisper.Utilities;

namespace HyperWhisper.SmokeTests;

internal static class AppShellChecks
{
    public static void RunAll(Action<string, Action> run)
    {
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
                var corner = shown.GetPixel(shown.Width / 2, shown.Height - 3);
                Assert(corner is { R: > 200, G: < 120, B: < 120 }, $"the tile is not red: {corner}");
            }

            status.Show(TrayActivity.Processing);
            Assert(ReferenceEquals(notifyIcon.Icon, normal), "processing must show the normal icon");
            Assert(notifyIcon.Text.Contains(Loc.S("menu.bar.state.processing")), $"processing text is '{notifyIcon.Text}'");

            status.Show(TrayActivity.Idle);
            Assert(notifyIcon.Text == "HyperWhisper", $"idle text is '{notifyIcon.Text}'");
        });
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
