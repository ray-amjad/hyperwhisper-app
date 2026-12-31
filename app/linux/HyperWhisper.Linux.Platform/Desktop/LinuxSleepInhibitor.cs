using HyperWhisper.Linux.Platform.Injection;
using HyperWhisper.Linux.Platform.SystemIntegration;
using HyperWhisper.Platform.Abstractions;

namespace HyperWhisper.Linux.Platform.Desktop;

/// <summary>
/// Keeps the computer awake while a dictation or a file transcription runs, as on macOS. Only the idle
/// timer waits: a lid close or a manual sleep still works, and the screen may turn off.
/// </summary>
/// <remarks>
/// Every desktop reads logind's idle lock (KDE, XFCE, Sway with swayidle) except GNOME, whose own session
/// holds the timer. Each tool runs <c>cat</c> on a pipe of ours, so the lock ends with this process,
/// also when it is killed.
/// </remarks>
public sealed class LinuxSleepInhibitor : IDisposable
{
    private const string Reason = "Recording or transcribing";
    private readonly IChildProcessLauncher _launcher;
    private readonly IReadOnlyList<(string Executable, string[] Arguments)> _tools;
    private readonly object _gate = new();
    private readonly List<IChildProcess> _held = [];
    private bool _busy;
    private bool _disposed;

    public LinuxSleepInhibitor() : this(new LinuxChildProcessLauncher(), CommandClipboardBackend.FindExecutable) { }

    internal LinuxSleepInhibitor(IChildProcessLauncher launcher, Func<string, string?> find)
    {
        _launcher = launcher;
        _tools = [.. new (string Name, string[] Arguments)[]
        {
            ("systemd-inhibit", ["--what=idle", "--mode=block", "--who=HyperWhisper", "--why=" + Reason, "cat"]),
            ("gnome-session-inhibit", ["--app-id", "HyperWhisper", "--reason", Reason, "--inhibit", "suspend", "cat"]),
        }.Where(tool => find(tool.Name) is not null).Select(tool => (find(tool.Name)!, tool.Arguments))];
    }

    /// <summary>Repeated calls with one value do nothing, so recording hands over to transcribing without a gap.</summary>
    public void Update(bool busy)
    {
        lock (_gate)
        {
            if (_disposed || busy == _busy) return;
            _busy = busy;
            if (!busy)
            {
                ReleaseLocked();
                return;
            }
            foreach (var (executable, arguments) in _tools)
                if (_launcher.Start(new ChildProcessStartRequest
                {
                    ExecutablePath = executable, Arguments = arguments, RedirectStandardInput = true,
                }) is { IsSuccess: true } started) _held.Add(started.Value!);
        }
    }

    private void ReleaseLocked()
    {
        foreach (var child in _held.ToArray())
        {
            // cat ends with its input, and the tool with cat.
            try { child.StandardInput?.Dispose(); } catch { }
            _ = ReapAsync(child);
        }
        _held.Clear();
    }

    private static async Task ReapAsync(IChildProcess child)
    {
        try
        {
            using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await child.WaitForExitAsync(patience.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { await child.TerminateAsync().ConfigureAwait(false); }
            await child.DisposeAsync().ConfigureAwait(false);
        }
        catch { /* The lock is gone with the pipe either way. */ }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            ReleaseLocked();
        }
    }
}
