using System.Text;
using HyperWhisper.Linux.Platform.Injection;
using HyperWhisper.Platform.Abstractions;

// Where a text goes and which keys take it there: the window that had the focus at the hotkey, the
// few apps that need their own way to paste, and the key that types "v" on the active layout.
static class PasteTargetTests
{
    private static DesktopWindow Window(string id, int pid, string app) => new(id, pid, app, "title");
    private static AtSpiFocusInfo Field(int pid, FocusedFieldKind kind = FocusedFieldKind.Text, bool active = true,
        SecureFieldState secure = SecureFieldState.NotSecure, string app = "") =>
        new($"{pid}:0.1", secure) { ProcessId = pid, Kind = kind, WindowIsActive = active, AppName = app };

    private sealed class Rig : IDisposable
    {
        public FakeClipboard Clipboard { get; } = new("old");
        public FakeUInput Keys { get; } = new(true);
        public FakeWindows Windows { get; }
        public LinuxTextInjectionService Service { get; }

        public Rig(FakeWindows windows, Func<int, AtSpiFocusInfo?> field)
        {
            Windows = windows;
            var query = new ScriptedAtSpiQuery(call => Task.FromResult(field(call)));
            Service = new(Clipboard, Keys, new AtSpiSecureFieldGuard(query), new AtSpiCapturedTargetService(query), windows)
            {
                ActivationLimit = TimeSpan.FromMilliseconds(60),
                RemoteClipboardDelay = TimeSpan.FromMilliseconds(30),
            };
        }

        public async Task<TextInjectionOutcome> DictateAsync(DesktopWindow? movedTo = null)
        {
            Service.CaptureTarget();
            Service.StartSession();
            if (movedTo is not null) Windows.Active = movedTo;
            return await Service.InjectTranscriptAsync("transcript");
        }

        public void Dispose() => Service.Dispose();
    }

    public static async Task AppWithoutAccessibilityIsPasted()
    {
        using var rig = new Rig(new(Window("1", 7, "code")), _ => null);
        Assert.Equal(TextInjectionOutcome.Pasted, await rig.DictateAsync());
        Assert.Equal(1, rig.Keys.PasteCalls);
        Assert.Equal("transcript", rig.Clipboard.Text);
        Assert.True(!rig.Service.PastedWithoutFocusCheck, "a paste into a known window was logged as unchecked");
    }

    public static async Task FirstWindowIsBroughtBack()
    {
        var first = Window("1", 7, "code");
        using var rig = new Rig(new(first), _ => null);
        Assert.Equal(TextInjectionOutcome.Pasted, await rig.DictateAsync(movedTo: Window("2", 8, "firefox")));
        Assert.Equal("1", string.Join(',', rig.Windows.Activated));

        // The desktop refused, or the window has closed: the text is copied and goes nowhere else.
        using var refused = new Rig(new(first) { Refuses = true }, _ => null);
        Assert.Equal(TextInjectionOutcome.CopiedToClipboard, await refused.DictateAsync(movedTo: Window("2", 8, "firefox")));
        Assert.Equal(0, refused.Keys.PasteCalls);
        Assert.Equal("transcript", refused.Clipboard.Text);
    }

    public static async Task WindowThatLeavesBeforeThePasteIsNotPastedInto()
    {
        var windows = new FakeWindows(Window("1", 7, "code"));
        using var rig = new Rig(windows, call =>
        {
            // The walk after the first check: the user switches while the text is written.
            if (call > 1) windows.Active = Window("2", 8, "firefox");
            return null;
        });
        Assert.Equal(TextInjectionOutcome.CopiedToClipboard, await rig.DictateAsync());
        Assert.Equal(0, rig.Keys.PasteCalls);
    }

    public static async Task PlaceThatTakesNoTextIsCopyOnly()
    {
        using var button = new Rig(new(Window("1", 7, "nautilus")), _ => Field(7, FocusedFieldKind.NoText));
        Assert.Equal(TextInjectionOutcome.CopiedToClipboard, await button.DictateAsync());
        Assert.Equal(0, button.Keys.PasteCalls);
        Assert.Equal("transcript", button.Clipboard.Text);

        // Left over from an app in the background: it says nothing about this window.
        using var stale = new Rig(new(Window("1", 7, "code")), _ => Field(9, FocusedFieldKind.NoText, active: false));
        Assert.Equal(TextInjectionOutcome.Pasted, await stale.DictateAsync());

        // X11 asks the same question.
        var keys = new FakeUInput(true);
        using var x11 = new LinuxTextInjectionService(new FakeClipboard("old"), keys,
            new AtSpiSecureFieldGuard(new ScriptedAtSpiQuery(_ => Task.FromResult<AtSpiFocusInfo?>(Field(7, FocusedFieldKind.NoText)))),
            new CountingX11Targets(captures: true));
        x11.CaptureTarget();
        x11.StartSession();
        Assert.Equal(TextInjectionOutcome.CopiedToClipboard, await x11.InjectTranscriptAsync("transcript"));
        Assert.Equal(0, keys.PasteCalls);
    }

    public static async Task PasswordFieldInKnownWindowIsSkipped()
    {
        using var rig = new Rig(new(Window("1", 7, "firefox")), _ => Field(7, secure: SecureFieldState.Secure));
        Assert.Equal(TextInjectionOutcome.SecureFieldSkipped, await rig.DictateAsync());
        Assert.Equal("old", rig.Clipboard.Text);
    }

    public static async Task TerminalsTakeControlShiftV()
    {
        using var kitty = new Rig(new(Window("1", 7, "kitty")), _ => null);
        Assert.Equal(TextInjectionOutcome.Pasted, await kitty.DictateAsync());
        Assert.Equal(PasteShortcut.ControlShiftV, kitty.Keys.LastShortcut);

        // The terminal inside an editor, which only the accessibility tree can tell.
        using var panel = new Rig(new(Window("1", 7, "gnome-builder")), _ => Field(7, FocusedFieldKind.Terminal));
        Assert.Equal(TextInjectionOutcome.Pasted, await panel.DictateAsync());
        Assert.Equal(PasteShortcut.ControlShiftV, panel.Keys.LastShortcut);

        // xterm has no paste shortcut at all, so a key press would lose the text.
        using var xterm = new Rig(new(Window("1", 7, "XTerm")), _ => null);
        Assert.Equal(TextInjectionOutcome.CopiedToClipboard, await xterm.DictateAsync());
        Assert.Equal(0, xterm.Keys.PasteCalls);

        using var editor = new Rig(new(Window("1", 7, "gedit")), _ => Field(7));
        Assert.Equal(TextInjectionOutcome.Pasted, await editor.DictateAsync());
        Assert.Equal(PasteShortcut.ControlV, editor.Keys.LastShortcut);
    }

    public static async Task RemoteDesktopKeepsTheText()
    {
        using var rig = new Rig(new(Window("1", 7, "org.remmina.Remmina")), _ => null);
        rig.Service.SetClipboardHistoryPrivacyPolicy(ClipboardHistoryPrivacyPolicy.BestEffort);
        var started = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(TextInjectionOutcome.Pasted, await rig.DictateAsync());
        Assert.True(started.Elapsed >= TimeSpan.FromMilliseconds(25), "the other side got no time to take the clipboard over");
        Assert.Equal(ClipboardHistoryPrivacyPolicy.Disabled, rig.Clipboard.LastPrivacyPolicy);
        rig.Service.EndSession();
        rig.Service.ScheduleClipboardRestore(TimeSpan.Zero);
        await Task.Delay(100);
        Assert.Equal("transcript", rig.Clipboard.Text);

        // The same dictation into an app on this computer gives the old clipboard back.
        using var local = new Rig(new(Window("1", 7, "gedit")), _ => null);
        local.Service.SetClipboardHistoryPrivacyPolicy(ClipboardHistoryPrivacyPolicy.BestEffort);
        Assert.Equal(TextInjectionOutcome.Pasted, await local.DictateAsync());
        Assert.Equal(ClipboardHistoryPrivacyPolicy.BestEffort, local.Clipboard.LastPrivacyPolicy);
        local.Service.EndSession();
        local.Service.ScheduleClipboardRestore(TimeSpan.Zero);
        for (var wait = 0; wait < 200 && local.Clipboard.RestoreCalls == 0; wait++) await Task.Delay(10);
        Assert.Equal("old", local.Clipboard.Text);
    }

    public static Task AppsAreKnownByAnyName()
    {
        foreach (var name in new[] { "kitty", "org.gnome.Ptyxis", "com.mitchellh.ghostty", "org.kde.konsole", "gnome-terminal-", "Alacritty" })
            Assert.True(PasteTargetRules.IsTerminal(PasteTargetApp.Of(name), FocusedFieldKind.Unknown), $"{name} is a terminal");
        foreach (var name in new[] { "code", "firefox", "org.gnome.TextEditor", "obsidian" })
            Assert.True(!PasteTargetRules.IsTerminal(PasteTargetApp.Of(name), FocusedFieldKind.Text), $"{name} is no terminal");
        Assert.True(PasteTargetRules.IsRemoteDesktop(PasteTargetApp.Of(null, " ", "xfreerdp")));
        Assert.True(!PasteTargetRules.IsRemoteDesktop(PasteTargetApp.Unknown));
        return Task.CompletedTask;
    }

    public static Task SameAppFieldIsReady()
    {
        // A page redraws while the user speaks, so its field has a new place in the tree.
        var target = new CapturedTarget("7:0.1");
        Assert.Equal(TargetFocusState.Ready, AtSpiCapturedTargetService.Classify(target,
            new("7:0.4.2", SecureFieldState.NotSecure) { ProcessId = 7, Kind = FocusedFieldKind.Text, WindowIsActive = true }));
        Assert.Equal(TargetFocusState.Changed, AtSpiCapturedTargetService.Classify(target,
            new("7:0.4.2", SecureFieldState.NotSecure) { ProcessId = 7, Kind = FocusedFieldKind.NoText, WindowIsActive = true }));
        Assert.Equal(TargetFocusState.Changed, AtSpiCapturedTargetService.Classify(target,
            new("8:0.4.2", SecureFieldState.NotSecure) { ProcessId = 8, Kind = FocusedFieldKind.Text, WindowIsActive = true }));
        return Task.CompletedTask;
    }

    public static Task DesktopWindowsAreParsed()
    {
        var hyprland = HyprlandWindowSource.Parse("""{"address":"0x5581","pid":42,"class":"kitty","title":"~"}"""u8.ToArray());
        Assert.Equal(new DesktopWindow("0x5581", 42, "kitty", "~"), hyprland!);
        Assert.True(HyprlandWindowSource.Parse("{}"u8.ToArray()) is null, "no window was read as one");

        var sway = SwayWindowSource.Parse("""
            {"id":1,"focused":false,"nodes":[{"id":2,"focused":false,"nodes":[
              {"id":5,"focused":false,"pid":10,"app_id":"foot","name":"one"},
              {"id":6,"focused":false,"nodes":[],"floating_nodes":[
                {"id":9,"focused":true,"pid":11,"app_id":null,"window_properties":{"class":"Gimp"},"name":"two"}]}]}]}
            """u8.ToArray());
        Assert.Equal(new DesktopWindow("9", 11, "Gimp", "two"), sway!);
        Assert.True(SwayWindowSource.Parse("""{"id":3,"focused":true,"nodes":[]}"""u8.ToArray()) is null, "an empty workspace was read as a window");

        Assert.Equal("0x4200001", X11WindowText.ActiveWindowId("_NET_ACTIVE_WINDOW(WINDOW): window id # 0x4200001\n")!);
        Assert.True(X11WindowText.ActiveWindowId("_NET_ACTIVE_WINDOW(WINDOW): window id # 0x0\n") is null);
        Assert.Equal((99, "Code"), X11WindowText.Identity("_NET_WM_PID(CARDINAL) = 99\nWM_CLASS(STRING) = \"code\", \"Code\"\n"));
        return Task.CompletedTask;
    }

    public static async Task GnomeCompanionBringsProcessBack()
    {
        var calls = new List<string>();
        var source = CompanionWindowSource.Gnome("/usr/bin/gdbus", (_, arguments, _) =>
        {
            calls.Add(string.Join(' ', arguments.SkipWhile(item => item != "--method").Skip(1)));
            return Task.FromResult(new ExternalProcessResult(0,
                Encoding.UTF8.GetBytes($"('CONTEXT|42|{Convert.ToBase64String("kitty"u8)}|{Convert.ToBase64String("~"u8)}',)")));
        });
        var window = await source.GetActiveAsync(default);
        Assert.Equal(new DesktopWindow("42", 42, "kitty", "~"), window!);
        Assert.True(await source.ActivateAsync(window!, default));
        Assert.Equal("org.gnome.Shell.Extensions.HyperWhisper.ActivateProcess 42", calls[^1]);
        // KWin's companion has no such request, so nothing claims that it worked.
        Assert.True(!await CompanionWindowSource.Kde("/usr/bin/gdbus", (_, _, _) =>
            throw new InvalidOperationException("KDE was asked")).ActivateAsync(window!, default));
    }

    public static Task FocusAnswerIsParsed()
    {
        var app = Convert.ToBase64String("Files"u8);
        var field = AtSpiFocusScript.ParseFocus(Encoding.UTF8.GetBytes($"FOCUS|42|0.1|CLEAR|NOTEXT|ACTIVE|{app}\n"))!;
        Assert.Equal("42:0.1", field.Identity);
        Assert.Equal("Files", field.AppName);
        Assert.True(field.TakesNoText && field.ProcessId == 42);
        var old = AtSpiFocusScript.ParseFocus("FOCUS|42|0.1|SECURE\n"u8.ToArray())!;
        Assert.True(old.SecureState == SecureFieldState.Secure && old.Kind == FocusedFieldKind.Unknown && !old.TakesNoText);
        Assert.True(AtSpiFocusScript.ParseFocus("UNAVAILABLE\n"u8.ToArray()) is null);
        return Task.CompletedTask;
    }

    public static async Task PasteKeyFollowsTheLayout()
    {
        Assert.Equal(UInputPasteBackend.KeyV, PasteKeyResolver.KeyFor(new("us", ""))!.Value);
        // Dvorak has V where QWERTY has the full stop.
        Assert.Equal((ushort)52, PasteKeyResolver.KeyFor(new("us", "dvorak"))!.Value);
        Assert.True(PasteKeyResolver.KeyFor(new("ru", "")) is null, "a Russian layout has no v of its own");

        var gnome = new PasteKeyResolver("ubuntu:GNOME", "/nowhere", (_, arguments) => arguments[^1] == "mru-sources"
            ? "[('xkb', 'us+dvorak'), ('xkb', 'us')]" : throw new InvalidOperationException("sources was read"), () => null);
        Assert.Equal(new PasteKeyResolver.Layout("us", "dvorak"), gnome.ActiveLayout()!.Value);
        Assert.Equal((ushort)52, gnome.Resolve());
        // Never switched: the list of recent sources is empty.
        Assert.Equal("de", new PasteKeyResolver("GNOME", "/nowhere", (_, arguments) => arguments[^1] == "sources"
            ? "[('xkb', 'de')]" : "@a(ss) []", () => null).ActiveLayout()!.Value.Name);

        var directory = Directory.CreateTempSubdirectory("hw-kxkb-").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "kxkbrc"),
                "[Layout]\nLayoutList=us,us\nUse=true\nVariantList=,dvorak\n[Other]\nUse=false\n");
            Assert.Equal("dvorak", new PasteKeyResolver("KDE", directory, (_, _) => "(uint32 1,)", () => null).ActiveLayout()!.Value.Variant);
            Assert.Equal("", new PasteKeyResolver("KDE", directory, (_, _) => null, () => null).ActiveLayout()!.Value.Variant);
        }
        finally { Directory.Delete(directory, recursive: true); }
        // Every other desktop: the X server or XWayland knows. Without it the QWERTY place stays.
        Assert.Equal((ushort)52, new PasteKeyResolver("sway", "/nowhere", (_, _) => null, () => 52).Resolve());
        Assert.Equal(UInputPasteBackend.KeyV, new PasteKeyResolver("sway", "/nowhere", (_, _) => null, () => null).Resolve());
    }

}

/// <summary>A desktop with one active window at a time.</summary>
sealed class FakeWindows(DesktopWindow? active) : IDesktopWindowSource
{
    public DesktopWindow? Active { get; set; } = active;
    public bool Refuses { get; init; }
    public List<string> Activated { get; } = [];
    public ValueTask<DesktopWindow?> GetActiveAsync(CancellationToken cancellationToken) => ValueTask.FromResult(Active);
    public ValueTask<bool> ActivateAsync(DesktopWindow window, CancellationToken cancellationToken)
    {
        Activated.Add(window.Id);
        if (!Refuses) Active = window;
        return ValueTask.FromResult(true);
    }
}
