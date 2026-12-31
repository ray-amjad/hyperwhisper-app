using System.Text;
using HyperWhisper.Linux.Platform.Desktop;
using HyperWhisper.Linux.Platform.Injection;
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
    }

    public static async Task PrivateAppsGiveNoText()
    {
        var vault = (await GatherAsync(null, Field(999999, "KeePassXC", "Passwords", true, "TextField", "hunter2")))!;
        Assert.Equal("sensitive", vault.AppType);
        Assert.True(vault.FocusedContent is null, "text of a password manager was kept");
        Assert.True(await GatherAsync(null, Field(999999, "HyperWhisper", "HyperWhisper", true, "TextField", "own")) is null,
            "the app described itself");
    }
}
