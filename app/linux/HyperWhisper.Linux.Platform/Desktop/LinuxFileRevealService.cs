using System.ComponentModel;
using System.Diagnostics;
using HyperWhisper.Linux.Platform.Injection;
using HyperWhisper.Platform.Abstractions;

namespace HyperWhisper.Linux.Platform.Desktop;

/// <summary>
/// Shows a file in the desktop's file manager with the file selected, through the freedesktop
/// org.freedesktop.FileManager1 D-Bus service. When no file manager answers, the containing folder
/// opens with xdg-open instead, which cannot select the file.
/// </summary>
public sealed class LinuxFileRevealService
{
    public const string MissingFileCode = "file_reveal.missing";

    // The call can start the file manager, so it gets longer than a query to a running service.
    private static readonly TimeSpan ShowItemsTimeout = TimeSpan.FromSeconds(10);
    private readonly IDesktopCommandRunner _runner;
    private readonly string? _gdbus;
    private readonly string? _xdgOpen;
    private readonly TimeSpan _openGrace;

    public LinuxFileRevealService() : this(new DesktopCommandRunner(),
        CommandClipboardBackend.FindExecutable("gdbus"), CommandClipboardBackend.FindExecutable("xdg-open"),
        TimeSpan.FromSeconds(5)) { }

    internal LinuxFileRevealService(IDesktopCommandRunner runner, string? gdbus, string? xdgOpen, TimeSpan openGrace)
    {
        _runner = runner;
        _gdbus = gdbus;
        _xdgOpen = xdgOpen;
        _openGrace = openGrace;
    }

    public async Task<PlatformResult> RevealAsync(string path, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(path)) return PlatformResult.Failure(MissingFileCode, "The file no longer exists.");
        if (await ShowItemsAsync(path, cancellationToken).ConfigureAwait(false)
            || await OpenFolderAsync(Path.GetDirectoryName(Path.GetFullPath(path))!, cancellationToken).ConfigureAwait(false))
            return PlatformResult.Success();
        return PlatformResult.Failure("file_reveal.failed", "No file manager could be opened.");
    }

    /// <summary>
    /// Every byte outside the RFC 3986 unreserved set is escaped, so the URI holds no quote, comma
    /// or backslash and is safe inside the GVariant text gdbus parses.
    /// </summary>
    internal static string ToFileUri(string path) =>
        "file://" + string.Join('/', Path.GetFullPath(path).Split('/').Select(Uri.EscapeDataString));

    private async Task<bool> ShowItemsAsync(string path, CancellationToken token)
    {
        if (_gdbus is null) return false;
        try
        {
            var result = await _runner.RunAsync(_gdbus,
                ["call", "--session", "--dest", "org.freedesktop.FileManager1",
                    "--object-path", "/org/freedesktop/FileManager1",
                    "--method", "org.freedesktop.FileManager1.ShowItems", $"['{ToFileUri(path)}']", "''"],
                null, token, ShowItemsTimeout).ConfigureAwait(false);
            return result.ExitCode == 0;
        }
        catch (Exception exception) when (exception is TimeoutException or IOException or InvalidOperationException or Win32Exception)
        { return false; }
    }

    /// <summary>
    /// On a desktop xdg-open does not know, it stays in the foreground for as long as the file
    /// manager is open. So this waits only for an early failure and never kills it: killing it
    /// would close the folder the user is looking at.
    /// </summary>
    private async Task<bool> OpenFolderAsync(string folder, CancellationToken token)
    {
        if (_xdgOpen is null) return false;
        try
        {
            var start = new ProcessStartInfo(_xdgOpen) { UseShellExecute = false };
            start.ArgumentList.Add(folder);
            using var process = Process.Start(start);
            if (process is null) return false;
            using var grace = CancellationTokenSource.CreateLinkedTokenSource(token);
            grace.CancelAfter(_openGrace);
            try { await process.WaitForExitAsync(grace.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { return true; }
            return process.ExitCode == 0;
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception) { return false; }
    }
}
