using HyperWhisper.Platform.Abstractions;

namespace HyperWhisper.Linux.Platform.Injection;

internal sealed record AtSpiFocusInfo(string Identity, SecureFieldState SecureState)
{
    public FocusedFieldKind Kind { get; init; }
    /// <summary>The element is in the window the desktop has active, so it is not left over from another app.</summary>
    public bool WindowIsActive { get; init; }
    public int ProcessId { get; init; }
    public string AppName { get; init; } = string.Empty;

    /// <summary>The user is on a control that takes no text: a paste there would be lost.</summary>
    public bool TakesNoText => Kind == FocusedFieldKind.NoText && WindowIsActive;
}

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
    public ValueTask<AtSpiFocusInfo?> GetFocusedFieldAsync(CancellationToken cancellationToken) =>
        _query.GetFocusedAsync(cancellationToken);
}

internal sealed class PythonAtSpiFocusQuery : IAtSpiFocusQuery
{
    private const string ProbeScript = "import gi;gi.require_version('Atspi','2.0');from gi.repository import Atspi";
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
            var result = await _run(_python, ["-c", AtSpiFocusScript.Focus], cancellationToken).ConfigureAwait(false);
            if (result.ExitCode != 0) return null;
            return AtSpiFocusScript.ParseFocus(result.Output);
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

    /// <summary>
    /// Ready when the focused node is the captured one, Changed for another node, Lost for none. An app
    /// that redraws gives the same field a new place in its tree, so a field in the active window of the
    /// captured process counts too when it says it takes text. macOS and X11 check only the app or window.
    /// </summary>
    internal static TargetFocusState Classify(CapturedTarget target, AtSpiFocusInfo? focused) =>
        focused is null ? TargetFocusState.Lost
            : focused.Identity == target.OpaqueId
                || (focused is { WindowIsActive: true, ProcessId: > 0,
                        Kind: FocusedFieldKind.Text or FocusedFieldKind.Terminal }
                    && target.OpaqueId.StartsWith($"{focused.ProcessId}:", StringComparison.Ordinal))
                ? TargetFocusState.Ready : TargetFocusState.Changed;
}
