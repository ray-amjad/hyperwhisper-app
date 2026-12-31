using System.Text;
using HyperWhisper.Linux.Platform.Desktop;
using HyperWhisper.Linux.Platform.Injection;
using HyperWhisper.Linux.Platform.Input;
using HyperWhisper.Platform.Abstractions;

// What the clean-up learns of the place the text goes to, what of the screen it reads, and who gets Escape.
static class ScreenContextTests
{
    private static string B64(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
    private static ExternalProcessResult Field(int pid, string app, string title, bool active, string type, string content = "",
        string host = "", string tab = "") => new(0, Encoding.UTF8.GetBytes(
        $"CONTEXT|{pid}|{B64(app)}|{B64(title)}|{(active ? "ACTIVE" : "INACTIVE")}|{type}|{B64(content)}|{B64(host)}|{B64(tab)}\n"));

    private static async Task<ApplicationContextSnapshot?> GatherAsync(IDesktopWindowSource? windows, params object[] answers)
    {
        using var provider = new LinuxApplicationContextProvider(new FakeDesktopCommandRunner(answers), null, "/usr/bin/python3", true, windows: windows);
        var result = await provider.GatherAsync();
        Assert.True(result.IsSuccess);
        return result.Value;
    }

    public static async Task SiteAndTabReachTheContext()
    {
        var mail = (await GatherAsync(null, Field(999999, "Firefox", "Re: Plan - Gmail — Mozilla Firefox", true, "TextField",
            "Thanks for", "mail.google.com", "Re: Plan - Gmail")))!;
        Assert.Equal("mail.google.com", mail.BrowserHost!);
        Assert.Equal("Re: Plan - Gmail", mail.BrowserTabTitle!);
        Assert.Equal("TextField", mail.FocusedElementType!);
        Assert.Equal("Thanks for", mail.FocusedContent!);
        Assert.Equal("email", mail.AppType);

        // No site: the tab still comes out of the window title.
        var page = (await GatherAsync(null, Field(999999, "Firefox", "Some page — Mozilla Firefox", true, "WebContent")))!;
        Assert.Equal("Some page", page.BrowserTabTitle!);
        Assert.Equal("Web Browser", page.Category);
        Assert.True(page.BrowserHost is null);
    }

    public static async Task FieldBelongsToTheWindowInFront()
    {
        var window = new FakeWindows(new DesktopWindow("1", 999999, "gedit", "notes.txt"));
        var own = (await GatherAsync(window, Field(999999, "gedit", "", false, "TextField", "hello")))!;
        Assert.Equal("gedit", own.ProcessName);
        Assert.Equal("notes.txt", own.WindowTitle);
        Assert.Equal("hello", own.FocusedContent!);

        var background = (await GatherAsync(window, Field(999998, "other", "other", false, "TextField", "not here")))!;
        Assert.True(background.FocusedContent is null, "text of an app in the background was read");
        Assert.Equal("notes.txt", (await GatherAsync(window, new ExternalProcessResult(1, [])))!.WindowTitle);

        // No desktop names a window: a field left focused in the background is not the app in front.
        using var provider = new LinuxApplicationContextProvider(new FakeDesktopCommandRunner(
            Field(999998, "other", "other", false, "TextField", "not here")), null, "/usr/bin/python3", true);
        Assert.Equal("active_app_unavailable", (await provider.GatherAsync()).Error!.Code);
    }

    public static async Task PrivateAppsGiveNoText()
    {
        var vault = (await GatherAsync(null, Field(999999, "KeePassXC", "Passwords", true, "TextField", "hunter2")))!;
        Assert.Equal("sensitive", vault.AppType);
        Assert.True(vault.FocusedContent is null, "text of a password manager was kept");
        Assert.True(await GatherAsync(null, Field(999999, "HyperWhisper", "HyperWhisper", true, "TextField", "own")) is null,
            "the app described itself");
    }

    public static Task OcrReadsTheUsersLanguage()
    {
        var installed = OcrLanguages.ParseInstalled("List of available languages in \"/usr/share/tessdata/\" (4):\nchi_tra\ndeu\neng\nosd\n");
        Assert.Equal("chi_tra,deu,eng,osd", string.Join(',', installed));
        Assert.Equal("deu+eng", OcrLanguages.Choose(["de"], installed)!);
        Assert.Equal("eng", OcrLanguages.Choose(["auto", null, "fr"], installed)!);
        Assert.Equal("chi_tra+eng", OcrLanguages.Choose(["zh-Hant"], installed)!);
        // Only one other language installed: a poor read beats none.
        Assert.Equal("rus", OcrLanguages.Choose(["de"], ["osd", "rus"])!);
        Assert.True(OcrLanguages.Choose(["de"], ["osd"]) is null);
        return Task.CompletedTask;
    }

    public static Task ScreenImageIsTheRightMonitor()
    {
        var left = new X11MonitorCapture.ScreenArea(0, 0, 100, 80);
        var right = new X11MonitorCapture.ScreenArea(100, 0, 100, 80);
        var screen = new X11MonitorCapture.ScreenArea(0, 0, 200, 80);
        Assert.Equal(right, X11MonitorCapture.PickMonitor([left, right], (150, 40), screen));
        Assert.Equal(left, X11MonitorCapture.PickMonitor([left, right], null, screen));
        Assert.Equal(screen, X11MonitorCapture.PickMonitor([], (1, 1), screen));
        // Reading outside the screen would be an X error.
        Assert.Equal(new X11MonitorCapture.ScreenArea(100, 0, 100, 80),
            X11MonitorCapture.PickMonitor([new(100, 0, 300, 200)], null, screen));
        Assert.Equal(screen, X11MonitorCapture.PickMonitor([new(500, 0, 100, 80)], null, screen));

        // Two pixels a row with four bytes of padding, blue first in memory.
        var image = X11MonitorCapture.ToPixmap([3, 2, 1, 0, 6, 5, 4, 0, 9, 9, 9, 9], 2, 1, 12, false, 0xFF0000, 0xFF00, 0xFF);
        Assert.Equal("P6\n2 1\n255\n", Encoding.ASCII.GetString(image, 0, 11));
        Assert.Equal("1,2,3,4,5,6", string.Join(',', image[11..]));
        var deep = X11MonitorCapture.ToPixmap([0xFF, 0xFF, 0xFF, 0x3F], 1, 1, 4, false, 0x3FF00000, 0xFFC00, 0x3FF);
        Assert.Equal("255,255,255", string.Join(',', deep[11..]));
        return Task.CompletedTask;
    }

    public static Task EscapeIsHeldOnlyWhileItCancels()
    {
        var hold = new FakeEscapeHold();
        using (var service = new LinuxGlobalShortcutService(new FakeSourceFactory(new FakeSource("keyboard")), null, null, escapeHold: hold))
        {
            NamedShortcut toggle = new(LinuxInteractionCoordinator.ToggleActionName, new(ShortcutModifiers.Control, new("Space")));
            NamedShortcut Cancel(ShortcutModifiers modifiers) =>
                new(LinuxInteractionCoordinator.SessionCancelActionName, new(modifiers, new("Escape")));
            service.RegisterShortcuts([toggle]);
            Assert.True(!hold.Held, "Escape was taken with no recording");
            service.RegisterShortcuts([toggle, Cancel(ShortcutModifiers.None)]);
            Assert.True(hold.Held, "Escape still reached the app in front");
            service.RegisterShortcuts([toggle]);
            Assert.True(!hold.Held, "Escape was not given back");
            service.RegisterShortcuts([toggle, Cancel(ShortcutModifiers.Control)]);
            Assert.True(!hold.Held, "bare Escape was taken for another cancel key");
            service.RegisterShortcuts([Cancel(ShortcutModifiers.None)]);
            service.Clear();
            Assert.True(!hold.Held, "a pause kept Escape");
        }
        Assert.True(hold.Disposed);
        return Task.CompletedTask;
    }

    /// <summary>The real helper script against a stand-in for swaymsg that writes down what it is asked.</summary>
    public static async Task EscapeHelperGivesTheKeyBack()
    {
        var directory = Directory.CreateTempSubdirectory("hw-escape-").FullName;
        try
        {
            var (log, state, config) = (Path.Combine(directory, "log"), Path.Combine(directory, "state"), Path.Combine(directory, "config"));
            var fake = Path.Combine(directory, "swaymsg");
            await File.WriteAllTextAsync(fake, $"""
                #!/bin/sh
                case "$*" in
                  "-t get_binding_state") cat '{state}' ;;
                  "-t get_config") cat '{config}' ;;
                  *) echo "$*" >> '{log}' ;;
                esac
                """);
            File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            async Task<string> HoldAsync(string mode, string bindings, bool dispose = false)
            {
                await File.WriteAllTextAsync(state, $"{{\"name\": \"{mode}\"}}");
                await File.WriteAllTextAsync(config, $"{{\"config\": \"{bindings}\"}}");
                await File.WriteAllTextAsync(log, "");
                using var hold = new SessionEscapeHold(["/bin/sh", "-c", SessionEscapeHold.SwayScript, "sh", fake]);
                hold.Set(true);
                hold.Set(true);
                for (var wait = 0; wait < 100 && new FileInfo(log).Length == 0 && mode == "default" && bindings.Length == 0; wait++) await Task.Delay(20);
                if (dispose) hold.Dispose(); else hold.Set(false);
                await hold.Settled;
                return (await File.ReadAllTextAsync(log)).Trim().Replace('\n', ';');
            }
            Assert.Equal("bindsym Escape nop;unbindsym Escape", await HoldAsync("default", ""));
            Assert.Equal("bindsym Escape nop;unbindsym Escape", await HoldAsync("default", "", dispose: true));
            // A binding of the user's own, or a mode that uses Escape to leave it, is not touched.
            Assert.Equal("", await HoldAsync("default", "set $m Mod4\\nbindsym --locked Escape exec x\\n"));
            Assert.Equal("", await HoldAsync("resize", ""));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private sealed class FakeEscapeHold : IEscapeHold
    {
        public bool Held { get; private set; }
        public bool Disposed { get; private set; }
        public void Set(bool held) => Held = held;
        public void Dispose() => Disposed = true;
    }
}
