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

    private readonly string? _python = CommandClipboardBackend.FindExecutable("python3");
    // The one-time probe spawns python3. Capture now runs it on a background thread while the
    // Settings and diagnostics surfaces may read it on the UI thread, so it runs once, not once per caller.
    private readonly Lazy<bool> _available;

    public PythonAtSpiFocusQuery() => _available = new Lazy<bool>(Probe, LazyThreadSafetyMode.ExecutionAndPublication);

    public bool IsAvailable => _available.Value;

    private bool Probe()
    {
        if (_python is null) return false;
        try
        {
            var result = ExternalProcessRunner.RunAsync(_python, ["-c", ProbeScript], null,
                CancellationToken.None).GetAwaiter().GetResult();
            return result.ExitCode == 0;
        }
        catch { return false; }
    }

    public async ValueTask<AtSpiFocusInfo?> GetFocusedAsync(CancellationToken cancellationToken)
    {
        if (!IsAvailable || _python is null) return null;
        try
        {
            var result = await ExternalProcessRunner.RunAsync(_python, ["-c", FocusScript], null,
                cancellationToken).ConfigureAwait(false);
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
