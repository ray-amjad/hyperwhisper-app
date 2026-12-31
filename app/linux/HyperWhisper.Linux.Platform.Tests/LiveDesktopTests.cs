using System.Diagnostics;
using HyperWhisper.Linux.Platform.Desktop;
using HyperWhisper.Linux.Platform.Injection;
using HyperWhisper.Platform.Abstractions;

/// <summary>
/// The same questions put to a real desktop. Set HYPERWHISPER_LIVE_DESKTOP=1 inside a session with
/// python3-gi and GTK 3. It opens two small windows of its own and closes them.
/// </summary>
static class LiveDesktopTests
{
    private const string TargetApp = """
import sys,gi
gi.require_version('Gtk','3.0')
from gi.repository import Gtk,GLib
title,text,caret,kind=sys.argv[1:5]
window=Gtk.Window(title=title); window.set_default_size(700,200)
box=Gtk.Box(orientation=Gtk.Orientation.VERTICAL); window.add(box)
label=Gtk.Label(); label.set_markup('<span size="xx-large">Quarterly budget</span>'); box.pack_start(label,True,True,0)
field=Gtk.Button(label=text) if kind == 'button' else Gtk.Entry(text=text); box.pack_start(field,False,False,0)
if kind == 'password': field.set_visibility(False)
window.show_all(); field.grab_focus()
if kind != 'button': field.set_position(int(caret))
print('up',flush=True)
Gtk.main()
""";

    public static async Task RealWindowsAndFields()
    {
        if (Environment.GetEnvironmentVariable("HYPERWHISPER_LIVE_DESKTOP") != "1") return;
        var query = new PythonAtSpiFocusQuery();
        var caret = new AtSpiInsertionContextProvider();
        using var context = new LinuxApplicationContextProvider();

        using var first = Open("First window", "This is a", 9, "entry");
        await UntilAsync(async () => (await query.GetFocusedAsync(default))?.ProcessId == first.Id, "the first field was not found");
        var field = (await query.GetFocusedAsync(default))!;
        Assert.Equal(FocusedFieldKind.Text, field.Kind);
        Assert.True(field.SecureState == SecureFieldState.NotSecure);
        Assert.Equal(InsertionCursorContext.MidSentence, await caret.GetCursorContextAsync());
        var gathered = (await context.GatherAsync()).Value!;
        Assert.Equal("First window", gathered.WindowTitle);
        Assert.Equal("TextField", gathered.FocusedElementType!);
        Assert.Equal("This is a", gathered.FocusedContent!);

        var windows = DesktopWindowSources.ForSession();
        var one = await windows.GetActiveAsync(default);
        var x11 = Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") is null ? new X11CapturedTargetService() : null;
        var captured = x11?.Capture().Value;
        Console.WriteLine($"live: window source {(one is null ? "none" : one.Id)}");

        using var second = Open("Second window", "Done. ", 6, "entry");
        await UntilAsync(async () => (await query.GetFocusedAsync(default)) is { WindowIsActive: true } now && now.ProcessId == second.Id,
            "the second field was not found");
        Assert.Equal(InsertionCursorContext.StartOfSentence, await caret.GetCursorContextAsync());
        if (one is not null)
        {
            Assert.True((await windows.GetActiveAsync(default))!.ProcessId == second.Id, "the desktop named the wrong window");
            Assert.True(await windows.ActivateAsync(one, default), "the desktop refused");
            await UntilAsync(async () => (await windows.GetActiveAsync(default))?.Id == one.Id, "the first window did not come back");
        }
        if (captured is not null)
            Assert.Equal(TargetFocusState.Ready, await x11!.ValidateAndFocusAsync(captured, default));
        if (one is not null || captured is not null)
            await UntilAsync(async () => (await query.GetFocusedAsync(default))?.ProcessId == first.Id, "the first field did not get the focus back");
        Close(first);
        Close(second);

        using (var password = Open("Sign in", "secret", 6, "password"))
        {
            await UntilAsync(async () => (await query.GetFocusedAsync(default))?.SecureState == SecureFieldState.Secure, "the password field was not seen");
            Assert.True((await context.GatherAsync()).Value!.FocusedContent is null, "a password was read");
            Assert.Equal(InsertionCursorContext.Unknown, await caret.GetCursorContextAsync());
            Close(password);
        }

        using var button = Open("Question", "Continue", 0, "button");
        await UntilAsync(async () => (await query.GetFocusedAsync(default)) is { TakesNoText: true }, "the button was taken for a text field");
        if (x11 is not null && CommandClipboardBackend.FindExecutable("tesseract") is not null)
        {
            var text = await new LinuxScreenOcrService().CaptureAndRecognizeAsync(2000, ["en"]);
            Assert.True(text.IsSuccess && text.Value?.Contains("Quarterly budget", StringComparison.Ordinal) == true, $"the screen read as: {text.Value}");
            Console.WriteLine("live: screen text read");
        }
        Close(button);
    }

    private static Process Open(string title, string text, int caret, string kind)
    {
        var info = new ProcessStartInfo("python3") { RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var argument in new[] { "-c", TargetApp, title, text, $"{caret}", kind }) info.ArgumentList.Add(argument);
        var process = Process.Start(info)!;
        Assert.Equal("up", process.StandardOutput.ReadLine()!);
        return process;
    }

    private static void Close(Process process)
    {
        process.Kill();
        process.WaitForExit();
    }

    private static async Task UntilAsync(Func<Task<bool>> check, string failure)
    {
        for (var attempt = 0; attempt < 40; attempt++)
        {
            if (await check()) return;
            await Task.Delay(150);
        }
        throw new InvalidOperationException(failure);
    }
}
