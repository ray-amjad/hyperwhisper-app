using System.Text;
using HyperWhisper.Platform.Abstractions;

namespace HyperWhisper.Linux.Platform.Injection;

internal sealed class X11CapturedTargetService : ICapturedTargetService
{
    private readonly string? _xprop = CommandClipboardBackend.FindExecutable("xprop");
    private readonly string? _wmctrl = CommandClipboardBackend.FindExecutable("wmctrl");
    private bool IsX11Session
    {
        get
        {
            var session = Environment.GetEnvironmentVariable("XDG_SESSION_TYPE");
            return !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY"))
                && !string.Equals(session, "wayland", StringComparison.OrdinalIgnoreCase);
        }
    }
    public bool CanRestoreFocus => IsX11Session && _xprop is not null;

    public PlatformResult<CapturedTarget?> Capture()
    {
        if (!IsX11Session || _xprop is null)
            return PlatformResult<CapturedTarget?>.Failure("target_capture_unavailable", "X11 target capture is unavailable.");
        var active = ReadActiveWindow(CancellationToken.None);
        return active is null ? PlatformResult<CapturedTarget?>.Failure("target_capture_failed", "The active X11 window could not be captured.")
            : PlatformResult<CapturedTarget?>.Success(new CapturedTarget(active) { App = ReadApp(active) });
    }

    public async ValueTask<TargetFocusState> ValidateAndFocusAsync(CapturedTarget target, CancellationToken token)
    {
        if (!IsX11Session || _xprop is null) return TargetFocusState.Unavailable;
        if (!await ExistsAsync(target.OpaqueId, token).ConfigureAwait(false)) return TargetFocusState.Lost;
        if (ReadActiveWindow(token) == target.OpaqueId) return TargetFocusState.Ready;
        // A window manager answers either request a moment later, so the window gets time to come forward.
        if (_wmctrl is null || !await RunAsync(_wmctrl, ["-ia", target.OpaqueId], token).ConfigureAwait(false))
            _ = X11WindowActivator.Request(target.OpaqueId);
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (ReadActiveWindow(token) != target.OpaqueId)
        {
            if (waited.Elapsed >= ActivationLimit) return TargetFocusState.Changed;
            await Task.Delay(ActivationPoll, token).ConfigureAwait(false);
        }
        return TargetFocusState.Ready;
    }

    private static readonly TimeSpan ActivationLimit = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan ActivationPoll = TimeSpan.FromMilliseconds(25);

    private PasteTargetApp ReadApp(string id)
    {
        var result = RunForOutput(_xprop!, ["-id", id, "_NET_WM_PID", "WM_CLASS"], CancellationToken.None);
        if (result.ExitCode != 0) return PasteTargetApp.Unknown;
        var (pid, app) = X11WindowText.Identity(result.Output);
        return PasteTargetApp.Of(app, ProcessNames.Read(pid));
    }

    private string? ReadActiveWindow(CancellationToken token)
    {
        var result = RunForOutput(_xprop!, ["-root", "_NET_ACTIVE_WINDOW"], token);
        if (result.ExitCode != 0) return null;
        var marker = result.Output.LastIndexOf("0x", StringComparison.OrdinalIgnoreCase);
        if (marker < 0) return null;
        return result.Output[marker..].Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries)[0].ToLowerInvariant();
    }

    private async Task<bool> ExistsAsync(string id, CancellationToken token) =>
        await RunAsync(_xprop!, ["-id", id, "WM_CLASS"], token).ConfigureAwait(false);

    private static async Task<bool> RunAsync(string executable, IReadOnlyList<string> args, CancellationToken token) =>
        await Task.Run(() => RunForOutput(executable, args, token).ExitCode == 0, token).ConfigureAwait(false);

    private static (int ExitCode, string Output) RunForOutput(string executable, IReadOnlyList<string> args, CancellationToken token)
    {
        try
        {
            var result = ExternalProcessRunner.RunAsync(executable, args, null, token).GetAwaiter().GetResult();
            return (result.ExitCode, Encoding.UTF8.GetString(result.Output));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch { return (-1, string.Empty); }
    }
}
