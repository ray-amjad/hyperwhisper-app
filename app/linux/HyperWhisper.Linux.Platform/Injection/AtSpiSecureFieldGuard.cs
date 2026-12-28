using System.Text;
using HyperWhisper.Platform.Abstractions;

namespace HyperWhisper.Linux.Platform.Injection;

internal sealed record AtSpiFocusInfo(string Identity, SecureFieldState SecureState);

internal interface IAtSpiFocusQuery
{
    bool IsAvailable { get; }
    ValueTask<AtSpiFocusInfo?> GetFocusedAsync(CancellationToken cancellationToken);
}

internal sealed class AtSpiSecureFieldGuard : ISecureFieldGuard
{
    private readonly IAtSpiFocusQuery _query;
    public AtSpiSecureFieldGuard() : this(new PythonAtSpiFocusQuery()) { }
    internal AtSpiSecureFieldGuard(IAtSpiFocusQuery query) => _query = query;
    public bool IsAvailable => _query.IsAvailable;
    public async ValueTask<SecureFieldState> GetFocusedFieldStateAsync(CancellationToken cancellationToken) =>
        (await _query.GetFocusedAsync(cancellationToken).ConfigureAwait(false))?.SecureState ?? SecureFieldState.Unknown;
}

internal sealed class PythonAtSpiFocusQuery : IAtSpiFocusQuery
{
    private const string ProbeScript = "import gi;gi.require_version('Atspi','2.0');from gi.repository import Atspi";
    private const string FocusScript = """
import gi
gi.require_version('Atspi','2.0')
from gi.repository import Atspi
try:
    stack=[(Atspi.get_desktop(0),())]
    seen=0
    while stack and seen < 10000:
        node,path=stack.pop(); seen+=1
        try:
            if node.get_state_set().contains(Atspi.StateType.FOCUSED):
                role=node.get_role()
                pid=node.get_process_id()
                secure='SECURE' if role == Atspi.Role.PASSWORD_TEXT else 'CLEAR'
                print('FOCUS|%s|%s|%s' % (pid,'.'.join(map(str,path)),secure))
                raise SystemExit(0)
            for i in range(node.get_child_count()-1,-1,-1):
                child=node.get_child_at_index(i)
                if child is not None: stack.append((child,path+(i,)))
        except Exception:
            pass
except Exception:
    pass
print('UNKNOWN')
""";

    private readonly string? _python;
    // The one-time probe spawns python3. It starts in the background when the query is built (app
    // start), so the walk CaptureTarget launches at the hotkey never waits behind it: until the
    // probe answers, the walk runs anyway (no gi/Atspi just exits non-zero or prints UNKNOWN).
    // The Settings and diagnostics surfaces read IsAvailable, which waits for the probe.
    private readonly Task<bool> _available;
    private readonly Func<string, IReadOnlyList<string>, CancellationToken, Task<ExternalProcessResult>> _run;

    public PythonAtSpiFocusQuery() : this(CommandClipboardBackend.FindExecutable("python3"), null, null) { }

    /// <summary>Test seam: the python3 path, the probe, and the process runner.</summary>
    internal PythonAtSpiFocusQuery(string? python, Func<string, bool>? probe,
        Func<string, IReadOnlyList<string>, CancellationToken, Task<ExternalProcessResult>>? run)
    {
        _python = python;
        _run = run ?? (static (executable, arguments, token) => ExternalProcessRunner.RunAsync(executable, arguments, null, token));
        var probeWith = probe ?? Probe;
        _available = python is null ? Task.FromResult(false) : Task.Run(() => probeWith(python));
    }

    public bool IsAvailable => _available.GetAwaiter().GetResult();

    private static bool Probe(string python)
    {
        try
        {
            var result = ExternalProcessRunner.RunAsync(python, ["-c", ProbeScript], null,
                CancellationToken.None).GetAwaiter().GetResult();
            return result.ExitCode == 0;
        }
        catch { return false; }
    }

    public async ValueTask<AtSpiFocusInfo?> GetFocusedAsync(CancellationToken cancellationToken)
    {
        // Only a probe that already said no skips the walk; one still running never delays it, so
        // the process starts before this first awaits (CaptureTarget relies on that).
        if (_python is null || _available is { IsCompletedSuccessfully: true, Result: false }) return null;
        try
        {
            var result = await _run(_python, ["-c", FocusScript], cancellationToken).ConfigureAwait(false);
            if (result.ExitCode != 0) return null;
            var parts = Encoding.UTF8.GetString(result.Output).Trim().Split('|');
            if (parts.Length != 4 || parts[0] != "FOCUS") return null;
            var state = parts[3] == "SECURE" ? SecureFieldState.Secure
                : parts[3] == "CLEAR" ? SecureFieldState.NotSecure : SecureFieldState.Unknown;
            return new AtSpiFocusInfo($"{parts[1]}:{parts[2]}", state);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch { return null; }
    }
}

/// <summary>
/// The Wayland target check. One AT-SPI walk answers both which node is focused and whether it is
/// a password field, so the service hands the whole answer to the caller: the paste path uses a
/// single walk for the first focus check and the secure-field check.
/// </summary>
internal interface IAtSpiTargetService : ICapturedTargetService
{
    ValueTask<AtSpiFocusInfo?> QueryFocusedAsync(CancellationToken cancellationToken);
}

internal sealed class AtSpiCapturedTargetService : IAtSpiTargetService
{
    private readonly IAtSpiFocusQuery _query;
    public AtSpiCapturedTargetService() : this(new PythonAtSpiFocusQuery()) { }
    internal AtSpiCapturedTargetService(IAtSpiFocusQuery query) => _query = query;
    public bool CanRestoreFocus => _query.IsAvailable;

    public PlatformResult<CapturedTarget?> Capture()
    {
        try
        {
            var focused = _query.GetFocusedAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
            return focused is null
                ? PlatformResult<CapturedTarget?>.Failure("target_capture_failed", "The focused accessible could not be captured.")
                : PlatformResult<CapturedTarget?>.Success(new CapturedTarget(focused.Identity));
        }
        catch { return PlatformResult<CapturedTarget?>.Failure("target_capture_failed", "The focused accessible could not be captured."); }
    }

    public async ValueTask<TargetFocusState> ValidateAndFocusAsync(CapturedTarget target, CancellationToken cancellationToken) =>
        Classify(target, await _query.GetFocusedAsync(cancellationToken).ConfigureAwait(false));

    public ValueTask<AtSpiFocusInfo?> QueryFocusedAsync(CancellationToken cancellationToken) =>
        _query.GetFocusedAsync(cancellationToken);

    /// <summary>Ready when the focused node is the captured one, Changed for another node, Lost for none.</summary>
    internal static TargetFocusState Classify(CapturedTarget target, AtSpiFocusInfo? focused) =>
        focused is null ? TargetFocusState.Lost
            : focused.Identity == target.OpaqueId ? TargetFocusState.Ready : TargetFocusState.Changed;
}
