using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using HyperWhisper.Platform.Abstractions;

namespace HyperWhisper.Linux.Platform.Injection;

/// <summary>A window, named by the desktop that manages it.</summary>
/// <param name="Id">Only the source that gave it can read it. It never leaves this process.</param>
internal sealed record DesktopWindow(string Id, int ProcessId, string AppClass, string Title)
{
    public PasteTargetApp App => PasteTargetApp.Of(AppClass, ProcessNames.Read(ProcessId));
}

/// <summary>
/// Which window has the focus on Wayland, and the way back to it. Wayland has no shared request for
/// either, so each desktop is asked in its own way. Null and false mean "not known" and "not done".
/// </summary>
internal interface IDesktopWindowSource
{
    ValueTask<DesktopWindow?> GetActiveAsync(CancellationToken cancellationToken);
    /// <summary>Asks the desktop to bring the window back. The caller checks that it came.</summary>
    ValueTask<bool> ActivateAsync(DesktopWindow window, CancellationToken cancellationToken);
}

internal static class ProcessNames
{
    public static string? Read(int pid)
    {
        if (pid <= 0) return null;
        try { return File.ReadAllText($"/proc/{pid}/comm").Trim(); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }
}

/// <summary>Asks each source in turn. The first that knows the active window answers for the paste too.</summary>
internal sealed class DesktopWindowSources(params IDesktopWindowSource[] sources) : IDesktopWindowSource
{
    internal delegate Task<ExternalProcessResult> Run(string executable, IReadOnlyList<string> arguments, CancellationToken token);

    /// <summary>The sources of this session: its compositor, then the X11 windows shown through XWayland.</summary>
    public static DesktopWindowSources ForSession()
    {
        var sources = new List<IDesktopWindowSource>();
        Run run = static (executable, arguments, token) =>
            ExternalProcessRunner.RunAsync(executable, arguments, null, token, TimeSpan.FromSeconds(1));
        if (Set("HYPRLAND_INSTANCE_SIGNATURE") && CommandClipboardBackend.FindExecutable("hyprctl") is { } hyprctl)
            sources.Add(new HyprlandWindowSource(hyprctl, run));
        if (Set("SWAYSOCK") && CommandClipboardBackend.FindExecutable("swaymsg") is { } swaymsg)
            sources.Add(new SwayWindowSource(swaymsg, run));
        var desktop = Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP") ?? string.Empty;
        if (CommandClipboardBackend.FindExecutable("gdbus") is { } gdbus)
        {
            if (desktop.Contains("GNOME", StringComparison.OrdinalIgnoreCase))
                sources.Add(CompanionWindowSource.Gnome(gdbus, run));
            else if (desktop.Contains("KDE", StringComparison.OrdinalIgnoreCase))
                sources.Add(CompanionWindowSource.Kde(gdbus, run));
        }
        if (Set("DISPLAY") && CommandClipboardBackend.FindExecutable("xprop") is { } xprop)
            sources.Add(new XWaylandWindowSource(xprop, run));
        return new([.. sources]);

        static bool Set(string name) => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name));
    }

    public async ValueTask<DesktopWindow?> GetActiveAsync(CancellationToken cancellationToken)
    {
        for (var index = 0; index < sources.Length; index++)
        {
            if (await AskAsync(sources[index], cancellationToken).ConfigureAwait(false) is { } window)
                return window with { Id = $"{index}/{window.Id}" };
        }
        return null;
    }

    public async ValueTask<bool> ActivateAsync(DesktopWindow window, CancellationToken cancellationToken)
    {
        var parts = window.Id.Split('/', 2);
        if (parts.Length != 2 || !int.TryParse(parts[0], out var index) || index < 0 || index >= sources.Length) return false;
        try { return await sources[index].ActivateAsync(window with { Id = parts[1] }, cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch { return false; }
    }

    private static async ValueTask<DesktopWindow?> AskAsync(IDesktopWindowSource source, CancellationToken token)
    {
        try { return await source.GetActiveAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch { return null; }
    }
}

internal sealed class HyprlandWindowSource(string hyprctl, DesktopWindowSources.Run run) : IDesktopWindowSource
{
    public async ValueTask<DesktopWindow?> GetActiveAsync(CancellationToken cancellationToken)
    {
        var result = await run(hyprctl, ["activewindow", "-j"], cancellationToken).ConfigureAwait(false);
        return result.ExitCode == 0 ? Parse(result.Output) : null;
    }

    internal static DesktopWindow? Parse(byte[] output)
    {
        using var json = JsonDocument.Parse(output);
        var root = json.RootElement;
        var address = Json.Text(root, "address");
        return address.StartsWith("0x", StringComparison.Ordinal)
            ? new(address, Json.Number(root, "pid"), Json.Text(root, "class"), Json.Text(root, "title")) : null;
    }

    public async ValueTask<bool> ActivateAsync(DesktopWindow window, CancellationToken cancellationToken) =>
        (await run(hyprctl, ["dispatch", "focuswindow", $"address:{window.Id}"], cancellationToken).ConfigureAwait(false)).ExitCode == 0;
}

internal sealed class SwayWindowSource(string swaymsg, DesktopWindowSources.Run run) : IDesktopWindowSource
{
    public async ValueTask<DesktopWindow?> GetActiveAsync(CancellationToken cancellationToken)
    {
        var result = await run(swaymsg, ["-t", "get_tree", "-r"], cancellationToken).ConfigureAwait(false);
        return result.ExitCode == 0 ? Parse(result.Output) : null;
    }

    internal static DesktopWindow? Parse(byte[] output)
    {
        // Containers nest deeper than the default limit of 64 only on a very split desktop.
        using var json = JsonDocument.Parse(output, new JsonDocumentOptions { MaxDepth = 256 });
        return Find(json.RootElement);
    }

    private static DesktopWindow? Find(JsonElement node)
    {
        if (node.ValueKind != JsonValueKind.Object) return null;
        // An empty workspace can hold the focus too. Only a window has a process.
        if (node.TryGetProperty("focused", out var focused) && focused.ValueKind == JsonValueKind.True && Json.Number(node, "pid") > 0)
        {
            var app = Json.Text(node, "app_id");
            if (app.Length == 0 && node.TryGetProperty("window_properties", out var x11)) app = Json.Text(x11, "class");
            return new(Json.Number(node, "id").ToString(CultureInfo.InvariantCulture), Json.Number(node, "pid"), app, Json.Text(node, "name"));
        }
        foreach (var list in (string[])["nodes", "floating_nodes"])
        {
            if (!node.TryGetProperty(list, out var children) || children.ValueKind != JsonValueKind.Array) continue;
            foreach (var child in children.EnumerateArray())
                if (Find(child) is { } found) return found;
        }
        return null;
    }

    public async ValueTask<bool> ActivateAsync(DesktopWindow window, CancellationToken cancellationToken) =>
        (await run(swaymsg, [$"[con_id={window.Id}] focus"], cancellationToken).ConfigureAwait(false)).ExitCode == 0;
}

/// <summary>
/// The optional GNOME and KDE companions. They name the process, not the window, which is what macOS
/// checks as well. Only the GNOME one can bring a window back, and only its newer version.
/// </summary>
internal sealed class CompanionWindowSource(string gdbus, string bus, string path, bool activates,
    DesktopWindowSources.Run run) : IDesktopWindowSource
{
    public static CompanionWindowSource Gnome(string gdbus, DesktopWindowSources.Run run) =>
        new(gdbus, Desktop.LinuxApplicationContextProvider.GnomeBusName, Desktop.LinuxApplicationContextProvider.GnomeObjectPath, true, run);
    public static CompanionWindowSource Kde(string gdbus, DesktopWindowSources.Run run) =>
        new(gdbus, Desktop.LinuxApplicationContextProvider.KdeBusName, Desktop.LinuxApplicationContextProvider.KdeObjectPath, false, run);

    public async ValueTask<DesktopWindow?> GetActiveAsync(CancellationToken cancellationToken)
    {
        var result = await CallAsync(cancellationToken, $"{bus}.GetActiveWindow").ConfigureAwait(false);
        if (result.ExitCode != 0) return null;
        var parts = Desktop.LinuxApplicationContextProvider
            .ParseSingleGVariantString(Encoding.UTF8.GetString(result.Output))?.Split('|');
        return parts is ["CONTEXT", var id, var app, var title]
            && int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) && pid > 0
            ? new(id, pid, AtSpiFocusScript.Decode(app), AtSpiFocusScript.Decode(title)) : null;
    }

    public async ValueTask<bool> ActivateAsync(DesktopWindow window, CancellationToken cancellationToken) =>
        activates && (await CallAsync(cancellationToken, $"{bus}.ActivateProcess", window.Id).ConfigureAwait(false)).ExitCode == 0;

    private Task<ExternalProcessResult> CallAsync(CancellationToken token, params string[] method) =>
        run(gdbus, ["call", "--session", "--dest", bus, "--object-path", path, "--method", .. method], token);
}

/// <summary>
/// X11 apps on a Wayland desktop. The compositor names one here only while it has the focus, and
/// names none while a Wayland window has it.
/// </summary>
internal sealed class XWaylandWindowSource(string xprop, DesktopWindowSources.Run run) : IDesktopWindowSource
{
    public async ValueTask<DesktopWindow?> GetActiveAsync(CancellationToken cancellationToken)
    {
        var active = await run(xprop, ["-root", "_NET_ACTIVE_WINDOW"], cancellationToken).ConfigureAwait(false);
        if (active.ExitCode != 0 || X11WindowText.ActiveWindowId(Encoding.UTF8.GetString(active.Output)) is not { } id) return null;
        var detail = await run(xprop, ["-id", id, "_NET_WM_PID", "WM_CLASS"], cancellationToken).ConfigureAwait(false);
        if (detail.ExitCode != 0) return null;
        var (pid, app) = X11WindowText.Identity(Encoding.UTF8.GetString(detail.Output));
        return new(id, pid, app, string.Empty);
    }

    public ValueTask<bool> ActivateAsync(DesktopWindow window, CancellationToken cancellationToken) =>
        ValueTask.FromResult(X11WindowActivator.Request(window.Id));
}

internal static class X11WindowText
{
    /// <summary>The id in <c>_NET_ACTIVE_WINDOW(WINDOW): window id # 0x4200001</c>, or null when none is active.</summary>
    public static string? ActiveWindowId(string output)
    {
        var marker = output.LastIndexOf("0x", StringComparison.OrdinalIgnoreCase);
        if (marker < 0) return null;
        var id = output[marker..].Split([' ', ',', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries)[0].ToLowerInvariant();
        return id == "0x0" ? null : id;
    }

    public static (int ProcessId, string AppClass) Identity(string output)
    {
        var (pid, app) = (0, string.Empty);
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith("_NET_WM_PID", StringComparison.Ordinal))
                _ = int.TryParse(line[(line.IndexOf('=') + 1)..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out pid);
            else if (line.StartsWith("WM_CLASS", StringComparison.Ordinal) && line.Split('"') is { Length: >= 4 } quoted)
                app = quoted[^2];
        }
        return (pid, app);
    }
}

/// <summary>
/// The EWMH request a task bar sends to bring a window forward. It goes to the root window with the id
/// only as data, so a window that has closed cannot raise an X error in this process.
/// </summary>
internal static class X11WindowActivator
{
    private const int ClientMessage = 33;
    private const nint SubstructureMask = (1 << 19) | (1 << 20);

    public static bool Request(string windowId)
    {
        if (!windowId.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            || !nint.TryParse(windowId.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var window))
            return false;
        try
        {
            var display = XOpenDisplay(IntPtr.Zero);
            if (display == IntPtr.Zero) return false;
            try
            {
                var root = XDefaultRootWindow(display);
                // Source 2 is a task bar: a request from the user, which a window manager does not hold back.
                var message = new ClientMessageEvent
                {
                    Type = ClientMessage, SendEvent = 1, Window = window,
                    MessageType = XInternAtom(display, "_NET_ACTIVE_WINDOW", 0), Format = 32, Source = 2,
                };
                var sent = XSendEvent(display, root, 0, SubstructureMask, ref message);
                _ = XSync(display, 0);
                return sent != 0;
            }
            finally { _ = XCloseDisplay(display); }
        }
        catch (DllNotFoundException) { return false; }
    }

    [StructLayout(LayoutKind.Sequential, Size = 192)]
    private struct ClientMessageEvent
    {
        public int Type;
        public nint Serial;
        public int SendEvent;
        public nint Display;
        public nint Window;
        public nint MessageType;
        public int Format;
        public nint Source;
        public nint Timestamp;
    }

    [DllImport("libX11.so.6")] private static extern IntPtr XOpenDisplay(IntPtr displayName);
    [DllImport("libX11.so.6")] private static extern int XCloseDisplay(IntPtr display);
    [DllImport("libX11.so.6")] private static extern nint XDefaultRootWindow(IntPtr display);
    [DllImport("libX11.so.6")] private static extern nint XInternAtom(IntPtr display, [MarshalAs(UnmanagedType.LPStr)] string name, int onlyIfExists);
    [DllImport("libX11.so.6")] private static extern int XSendEvent(IntPtr display, nint window, int propagate, nint mask, ref ClientMessageEvent value);
    [DllImport("libX11.so.6")] private static extern int XSync(IntPtr display, int discard);
}

file static class Json
{
    public static string Text(JsonElement node, string name) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty : string.Empty;
    public static int Number(JsonElement node, string name) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : 0;
}
