using HyperWhisper.Linux.Platform.Desktop;
using HyperWhisper.Platform.Abstractions;

namespace HyperWhisper.Linux;

internal sealed class LinuxTrayActionHandler : IDisposable
{
    private readonly Func<bool> _isRecording;
    private readonly Func<CancellationToken, Task> _start;
    private readonly Func<CancellationToken, Task> _stop;
    private readonly Func<Guid, CancellationToken, Task> _transcribeFile;
    private readonly IReadOnlyDictionary<StatusNotifierAction, Action> _immediateActions;
    private readonly Func<Guid, bool> _selectMode;
    private readonly Func<TrayMicrophoneRow, bool> _selectMicrophone;
    private readonly Func<bool> _isOnboardingOpen;
    private readonly SemaphoreSlim _operation = new(1, 1);
    private readonly Func<string, string> _text;
    private bool _disposed;

    internal LinuxTrayActionHandler(
        Func<bool> isRecording,
        Func<CancellationToken, Task> start,
        Func<CancellationToken, Task> stop,
        Func<Guid, CancellationToken, Task> transcribeFile,
        Func<TrayMicrophoneRow, bool> selectMicrophone,
        Func<Guid, bool> selectMode,
        Func<bool> isOnboardingOpen,
        Action openModes,
        Action openHistory,
        Action openSettings,
        Action openHelp,
        Action openSupport,
        Action sendFeedback,
        Action show,
        Action hide,
        Action quit,
        Func<string, string> text)
    {
        _isRecording = isRecording;
        _start = start;
        _stop = stop;
        _transcribeFile = transcribeFile;
        _text = text ?? throw new ArgumentNullException(nameof(text));
        _selectMode = selectMode ?? throw new ArgumentNullException(nameof(selectMode));
        _selectMicrophone = selectMicrophone ?? throw new ArgumentNullException(nameof(selectMicrophone));
        _isOnboardingOpen = isOnboardingOpen ?? throw new ArgumentNullException(nameof(isOnboardingOpen));
        _immediateActions = new Dictionary<StatusNotifierAction, Action>
        {
            [StatusNotifierAction.OpenModes] = openModes,
            [StatusNotifierAction.OpenHistory] = openHistory,
            [StatusNotifierAction.OpenSettings] = openSettings,
            [StatusNotifierAction.OpenHelp] = openHelp,
            [StatusNotifierAction.OpenSupport] = openSupport,
            [StatusNotifierAction.SendFeedback] = sendFeedback,
            [StatusNotifierAction.Show] = show,
            [StatusNotifierAction.Hide] = hide,
            [StatusNotifierAction.Quit] = quit,
        };
    }

    internal Task<PlatformResult> HandleAsync(
        StatusNotifierActionEventArgs request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Action switch
        {
            StatusNotifierAction.SelectMode => Task.FromResult(SelectMode(request.ModeId)),
            StatusNotifierAction.SelectMicrophone => Task.FromResult(SelectMicrophone(request.Microphone)),
            _ => HandleAsync(request.Action, request.ModeId, cancellationToken),
        };
    }

    /// <summary>
    /// A Select Mode row. The id was resolved by the tray service from the list this
    /// process published, never read from D-Bus; it is still re-checked here, because
    /// the mode can be deleted between the publish and the click. Like Windows'
    /// TrySelectMode, a pick is refused while onboarding owns the active mode, and like
    /// the mode hotkey it is allowed during a recording.
    /// </summary>
    private PlatformResult SelectMode(Guid? modeId)
    {
        if (_disposed)
            return PlatformResult.Failure("tray.disposed", _text("linux.error.tray_disposed"));
        if (modeId is not { } id || id == Guid.Empty)
            return PlatformResult.Failure("tray.action_unknown", _text("linux.error.tray_action_unknown"));
        return SelectRow(() => _selectMode(id));
    }

    /// <summary>
    /// A Microphone row, resolved like a mode row. It is allowed during a recording or an
    /// import, as on macOS and as in Home and Settings here: the choice is for the NEXT
    /// recording, and the running one keeps the device it opened. Only onboarding, whose own
    /// microphone step owns the choice while it is open, refuses it, and the menu shows its
    /// rows disabled then.
    /// </summary>
    private PlatformResult SelectMicrophone(TrayMicrophoneRow? microphone)
    {
        if (_disposed)
            return PlatformResult.Failure("tray.disposed", _text("linux.error.tray_disposed"));
        if (microphone is null)
            return PlatformResult.Failure("tray.action_unknown", _text("linux.error.tray_action_unknown"));
        return SelectRow(() => _selectMicrophone(microphone));
    }

    private PlatformResult SelectRow(Func<bool> select)
    {
        if (_isOnboardingOpen()) return UnsafeState();
        try
        {
            // False: the row is gone. The tray republishes on that change, so stay quiet.
            return select() ? PlatformResult.Success() : UnsafeState();
        }
        catch
        {
            return PlatformResult.Failure("tray.action_failed", _text("linux.error.tray_action_failed"));
        }
    }

    internal Task<PlatformResult> HandleAsync(
        StatusNotifierAction action,
        CancellationToken cancellationToken = default) => HandleAsync(action, null, cancellationToken);

    private async Task<PlatformResult> HandleAsync(
        StatusNotifierAction action,
        Guid? modeId,
        CancellationToken cancellationToken)
    {
        if (_disposed)
            return PlatformResult.Failure("tray.disposed", _text("linux.error.tray_disposed"));
        if (action is StatusNotifierAction.OpenModes or StatusNotifierAction.OpenHistory
            or StatusNotifierAction.OpenSettings or StatusNotifierAction.OpenHelp
            or StatusNotifierAction.OpenSupport or StatusNotifierAction.SendFeedback
            or StatusNotifierAction.Show or StatusNotifierAction.Hide or StatusNotifierAction.Quit)
        {
            try
            {
                _immediateActions[action]();
                return PlatformResult.Success();
            }
            catch
            {
                return PlatformResult.Failure("tray.action_failed", _text("linux.error.tray_action_failed"));
            }
        }
        try
        {
            if (!await _operation.WaitAsync(0, cancellationToken).ConfigureAwait(true))
                return PlatformResult.Failure("tray.busy", _text("linux.error.tray_busy"));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return PlatformResult.Failure("tray.cancelled", _text("linux.error.tray_cancelled"));
        }
        try
        {
            switch (action)
            {
                case StatusNotifierAction.StartRecording:
                    if (_isRecording()) return UnsafeState();
                    await _start(cancellationToken).ConfigureAwait(true);
                    break;
                case StatusNotifierAction.StopRecording:
                    if (!_isRecording()) return UnsafeState();
                    await _stop(cancellationToken).ConfigureAwait(true);
                    break;
                case StatusNotifierAction.TranscribeFile when modeId is { } mode:
                    if (_isOnboardingOpen()) return UnsafeState();
                    await _transcribeFile(mode, cancellationToken).ConfigureAwait(true);
                    break;
                default:
                    return PlatformResult.Failure("tray.action_unknown", _text("linux.error.tray_action_unknown"));
            }
            return PlatformResult.Success();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return PlatformResult.Failure("tray.cancelled", _text("linux.error.tray_cancelled"));
        }
        catch
        {
            return PlatformResult.Failure("tray.action_failed", _text("linux.error.tray_action_failed"));
        }
        finally
        {
            _operation.Release();
        }
    }

    private PlatformResult UnsafeState() => PlatformResult.Failure(
        "tray.unsafe_state", _text("linux.error.tray_unsafe_state"));

    public void Dispose()
    {
        _disposed = true;
    }
}
