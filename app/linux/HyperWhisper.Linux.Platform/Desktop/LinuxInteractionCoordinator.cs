using HyperWhisper.Platform.Abstractions;

namespace HyperWhisper.Linux.Platform.Desktop;

public sealed record LinuxInteractionConfiguration(
    GlobalShortcut? ToggleShortcut,
    PushToTalkConfiguration PushToTalk,
    TimeSpan ClipboardRestoreDelay,
    GlobalShortcut? CancelShortcut = null,
    GlobalShortcut? ChangeModeShortcut = null)
{
    public GlobalShortcut? StreamingShortcut { get; init; } = new(
        ShortcutModifiers.Control | ShortcutModifiers.Shift, new ShortcutKeyCode("Space"));
    public bool StreamingEnabled { get; init; }
    public GlobalShortcut? SessionCancelShortcut { get; init; } = new(
        ShortcutModifiers.None, new ShortcutKeyCode("Escape"));
    /// <summary>Quick Capture (macOS parity): records like the toggle, but the transcript is saved to a
    /// new text file instead of being pasted. It has no default chord, as on macOS, and is registered
    /// only while <see cref="QuickCaptureEnabled"/> is on and a chord is set.</summary>
    public GlobalShortcut? QuickCaptureShortcut { get; init; }
    public bool QuickCaptureEnabled { get; init; }

    public static LinuxInteractionConfiguration Default { get; } = new(
        new GlobalShortcut(ShortcutModifiers.Control | ShortcutModifiers.Alt),
        new PushToTalkConfiguration(PushToTalkMode.Disabled),
        TimeSpan.FromMilliseconds(750),
        // XGrabKey would steal a persistent bare Escape from every application.
        // Bare Escape is instead supplied by SessionCancelShortcut only while active.
        null,
        new GlobalShortcut(ShortcutModifiers.Control | ShortcutModifiers.Shift, new ShortcutKeyCode("Period")));
}

public enum InteractionRecordingKind { Batch, Streaming }

public sealed record InteractionStopOutcome(PlatformResult Result, bool RestoreClipboard = true)
{
    public static InteractionStopOutcome FromInjection(
        PlatformResult result,
        TextInjectionOutcome? injectionOutcome,
        bool restoreClipboardPreference) => new(
            result,
            restoreClipboardPreference && injectionOutcome != TextInjectionOutcome.SecureFieldSkipped);
}

/// <summary>
/// Small application seam used by the Linux input adapters. Implementations own
/// the actual batch or streaming recording operation; the coordinator owns only
/// input event serialization and the safe text-injection session boundaries.
/// </summary>
public interface IInteractionRecordingSession
{
    bool IsActive { get; }
    bool IsStreaming => false;
    /// <summary>A session is held that only Stop or Cancel may end. Wider than IsActive: a live
    /// stream whose worker already ended (connection lost) is held but not active (#1246).</summary>
    bool HasOpenSession => IsActive;
    /// <summary>A live stream ended by itself (the provider closed it, the connection failed) while no
    /// Stop or Cancel had begun. The coordinator ends the held session at once through Stop, so the user
    /// sees the failure now instead of on their next Stop (#2250).</summary>
    event EventHandler? LiveSessionEnded { add { } remove { } }
    ValueTask<PlatformResult> StartAsync(
        InteractionRecordingKind kind,
        CancellationToken cancellationToken = default);
    ValueTask<InteractionStopOutcome> StopAsync(CancellationToken cancellationToken = default);
    ValueTask CancelAsync(CancellationToken cancellationToken = default);
    async ValueTask<bool> RequestCancelAsync(CancellationToken cancellationToken = default)
    {
        await CancelAsync(cancellationToken);
        return true;
    }
    void DismissCancelConfirmation() { }
    /// <summary>Starts a batch recording whose transcript goes to a Quick Capture text file instead of
    /// being pasted. Every start decides that routing afresh, so a cancelled capture never routes a
    /// later ordinary recording to a file.</summary>
    ValueTask<PlatformResult> StartQuickCaptureAsync(CancellationToken cancellationToken = default) =>
        StartAsync(InteractionRecordingKind.Batch, cancellationToken);
    /// <summary>The open batch recording is saved to a Quick Capture file when it stops: the Quick
    /// Capture shortcut pressed during an ordinary recording stops it into a file, as on macOS.</summary>
    void RouteToQuickCapture() { }
}

internal interface IInteractionDurationScheduler
{
    IDisposable Schedule(TimeSpan delay, Action callback);
}

internal sealed class InteractionDurationScheduler : IInteractionDurationScheduler
{
    public IDisposable Schedule(TimeSpan delay, Action callback)
    {
        var cancellation = new CancellationTokenSource();
        _ = RunAsync(delay, callback, cancellation.Token);
        return cancellation;
    }

    private static async Task RunAsync(TimeSpan delay, Action callback, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            callback();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }
}

/// <summary>
/// Connects the Linux global-shortcut and push-to-talk adapters to one recording
/// session. Native input callbacks are serialized, repeated key-down frames are
/// ignored, and exceptions never escape an event handler onto the desktop loop.
/// </summary>
public sealed class LinuxInteractionCoordinator : IDisposable
{
    public const string ToggleActionName = "toggle-transcription";
    public const string CancelActionName = "cancel-transcription";
    public const string ChangeModeActionName = "change-mode";
    public const string StreamingActionName = "streaming-transcription";
    public const string SessionCancelActionName = "session-cancel-transcription";
    public const string QuickCaptureActionName = "quick-capture";

    private readonly IGlobalShortcutService _shortcuts;
    private readonly IPushToTalkMonitor _pushToTalk;
    private readonly ITextInjectionService _textInjection;
    private readonly IInteractionRecordingSession _recording;
    private readonly IUiDispatcher _dispatcher;
    private readonly IInteractionDurationScheduler _durationScheduler;
    private readonly TimeSpan _maximumRecordingDuration;
    private readonly SemaphoreSlim _operation = new(1, 1);
    private readonly object _durationGate = new();
    private readonly object _sessionCancelGate = new();
    private readonly object _streamingStartGate = new();
    private CancellationTokenSource? _streamingStartCancellation;
    private IDisposable? _durationLimit;
    private long _durationGeneration;
    private LinuxInteractionConfiguration _configuration = LinuxInteractionConfiguration.Default;
    private readonly HashSet<string> _heldActions = new(StringComparer.Ordinal);
    private bool _started;
    /// <summary>The open (or last) session snapshotted the clipboard with StartSession, so a cancel or
    /// a failed stop puts that snapshot back. False for a Quick Capture: it never called StartSession,
    /// so the service still holds an earlier dictation's snapshot, and restoring it would overwrite the
    /// clipboard (or the fallback copy of a failed save) with stale content. Also false once an ordinary
    /// recording is rerouted into a file: nothing was pasted, so the only text of ours the clipboard can
    /// hold is that fallback copy, which must survive. Set afresh by every start.</summary>
    private bool _restoreClipboardOnAbort = true;
    private bool _sessionCancelArmed;
    private long _sessionCancelGeneration;
    private bool _disposed;

    public LinuxInteractionCoordinator(
        IGlobalShortcutService shortcuts,
        IPushToTalkMonitor pushToTalk,
        ITextInjectionService textInjection,
        IInteractionRecordingSession recording,
        IUiDispatcher dispatcher)
        : this(shortcuts, pushToTalk, textInjection, recording, dispatcher,
            new InteractionDurationScheduler(), TimeSpan.FromMinutes(20))
    {
    }

    internal LinuxInteractionCoordinator(
        IGlobalShortcutService shortcuts,
        IPushToTalkMonitor pushToTalk,
        ITextInjectionService textInjection,
        IInteractionRecordingSession recording,
        IUiDispatcher dispatcher,
        IInteractionDurationScheduler durationScheduler,
        TimeSpan maximumRecordingDuration)
    {
        _shortcuts = shortcuts ?? throw new ArgumentNullException(nameof(shortcuts));
        _pushToTalk = pushToTalk ?? throw new ArgumentNullException(nameof(pushToTalk));
        _textInjection = textInjection ?? throw new ArgumentNullException(nameof(textInjection));
        _recording = recording ?? throw new ArgumentNullException(nameof(recording));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _durationScheduler = durationScheduler ?? throw new ArgumentNullException(nameof(durationScheduler));
        if (maximumRecordingDuration <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(maximumRecordingDuration));
        _maximumRecordingDuration = maximumRecordingDuration;
        _shortcuts.ShortcutPressed += OnShortcutPressed;
        _shortcuts.ShortcutReleased += OnShortcutReleased;
        _pushToTalk.Pressed += OnPushToTalkPressed;
        _pushToTalk.Released += OnPushToTalkReleased;
        _pushToTalk.Interfered += OnPushToTalkInterfered;
        _recording.LiveSessionEnded += OnLiveSessionEnded;
    }

    public event EventHandler<PlatformError>? OperationFailed;
    /// <summary>
    /// Content-free request to select the next configured mode. Native key names
    /// and key events are deliberately not exposed beyond the shortcut module.
    /// </summary>
    public event EventHandler? ChangeModeRequested;

    public PlatformResult ConfigureAndStart(LinuxInteractionConfiguration configuration)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(configuration);
        var validated = Validate(configuration);
        if (validated.IsFailure) return validated;

        var wasStarted = _started;
        var previousSessionCancelArmed = _sessionCancelArmed;
        var previous = _configuration;
        _started = false;
        _heldActions.Clear();
        var armSessionCancel = _recording.HasOpenSession && configuration.SessionCancelShortcut is not null;
        var desiredBindings = Bindings(configuration, armSessionCancel);
        var registered = _shortcuts.RegisterShortcuts(desiredBindings);
        var registrationFailure = FirstRegistrationFailure(desiredBindings, registered);
        if (registrationFailure is not null)
        {
            RestoreConfiguration(previous, wasStarted, previousSessionCancelArmed);
            return registrationFailure;
        }
        if (!wasStarted)
        {
            var shortcutStart = _shortcuts.Start();
            if (shortcutStart.IsFailure)
            {
                RestoreConfiguration(previous, wasStarted, previousSessionCancelArmed);
                return shortcutStart;
            }
        }

        _pushToTalk.Configure(configuration.PushToTalk);
        var pushToTalkStart = _pushToTalk.Start();
        if (pushToTalkStart.IsFailure)
        {
            RestoreConfiguration(previous, wasStarted, previousSessionCancelArmed);
            return pushToTalkStart;
        }
        _configuration = configuration;
        _sessionCancelArmed = armSessionCancel;
        _started = true;
        return PlatformResult.Success();
    }

    private static PlatformResult Validate(LinuxInteractionConfiguration configuration)
    {
        if (configuration.ClipboardRestoreDelay < TimeSpan.Zero)
            return PlatformResult.Failure("interaction.restore_delay_invalid", "Clipboard restore delay cannot be negative.");
        if (configuration.CancelShortcut is { Modifiers: ShortcutModifiers.None })
            return PlatformResult.Failure(
                "interaction.cancel_shortcut_unsafe",
                "A persistent cancel shortcut must include a modifier; bare Escape requires session-scoped registration.");
        if (configuration.SessionCancelShortcut is { } sessionCancel
            && (sessionCancel.IsEmpty || sessionCancel.IsModifierOnly))
            return PlatformResult.Failure(
                "interaction.session_cancel_shortcut_invalid",
                "The session cancel shortcut must include a non-modifier key.");
        var bindings = Bindings(configuration, configuration.SessionCancelShortcut is not null);
        foreach (var binding in bindings)
        {
            if (IsBareModifier(binding.Shortcut))
                return PlatformResult.Failure($"interaction.{binding.Name}_invalid", "A modifier-only shortcut must contain at least two modifiers.");
        }
        for (var left = 0; left < bindings.Count; left++)
        for (var right = left + 1; right < bindings.Count; right++)
            if (SameShortcut(bindings[left].Shortcut, bindings[right].Shortcut))
                return PlatformResult.Failure("interaction.shortcut_conflict", "Interaction shortcuts must be different.");
        if (configuration.PushToTalk.Mode == PushToTalkMode.CustomShortcut
            && configuration.PushToTalk.CustomShortcut is { } customPushToTalk
            && IsBareModifier(customPushToTalk))
            return PlatformResult.Failure("interaction.push_to_talk_invalid", "A custom modifier-only push-to-talk shortcut needs at least two modifiers.");
        if (ConfiguredPushToTalkShortcut(configuration.PushToTalk) is { } pushToTalk
            && bindings.Any(binding => SameShortcut(binding.Shortcut, pushToTalk)))
            return PlatformResult.Failure("interaction.shortcut_conflict", "Interaction and push-to-talk shortcuts must be different.");
        return PlatformResult.Success();
    }

    private static GlobalShortcut? ConfiguredPushToTalkShortcut(PushToTalkConfiguration configuration) =>
        configuration.Mode switch
        {
            PushToTalkMode.CustomShortcut => configuration.CustomShortcut,
            PushToTalkMode.Modifier => configuration.Modifier switch
            {
                ModifierSide.Control => new(ShortcutModifiers.Control),
                ModifierSide.Alt => new(ShortcutModifiers.Alt),
                ModifierSide.Shift => new(ShortcutModifiers.Shift),
                ModifierSide.Meta => new(ShortcutModifiers.Meta),
                _ => new(ShortcutModifiers.None, new ShortcutKeyCode(configuration.Modifier.ToString())),
            },
            _ => null,
        };

    private static IReadOnlyList<NamedShortcut> Bindings(
        LinuxInteractionConfiguration configuration,
        bool includeSessionCancel = false)
    {
        var values = new List<NamedShortcut>();
        Add(values, ToggleActionName, configuration.ToggleShortcut);
        Add(values, CancelActionName, configuration.CancelShortcut);
        Add(values, ChangeModeActionName, configuration.ChangeModeShortcut);
        if (configuration.StreamingEnabled) Add(values, StreamingActionName, configuration.StreamingShortcut);
        if (configuration.QuickCaptureEnabled) Add(values, QuickCaptureActionName, configuration.QuickCaptureShortcut);
        if (includeSessionCancel && configuration.SessionCancelShortcut is { } sessionCancel)
            values.Add(new(SessionCancelActionName, sessionCancel));
        return values;
    }

    private static void Add(List<NamedShortcut> values, string name, GlobalShortcut? shortcut)
    {
        if (shortcut is { IsEmpty: false }) values.Add(new(name, shortcut));
    }

    private static bool IsBareModifier(GlobalShortcut shortcut) =>
        shortcut.IsModifierOnly && CountModifiers(shortcut.Modifiers) == 1;

    private static int CountModifiers(ShortcutModifiers modifiers)
    {
        var value = (uint)modifiers;
        var count = 0;
        while (value != 0) { count += (int)(value & 1); value >>= 1; }
        return count;
    }

    private static bool SameShortcut(GlobalShortcut left, GlobalShortcut right) =>
        left.Modifiers == right.Modifiers
        && string.Equals(left.Key.Value, right.Key.Value, StringComparison.OrdinalIgnoreCase);

    private static PlatformResult? FirstRegistrationFailure(
        IReadOnlyList<NamedShortcut> desired,
        IReadOnlyDictionary<string, PlatformResult> registered)
    {
        foreach (var binding in desired)
            if (!registered.TryGetValue(binding.Name, out var result) || result.IsFailure)
                return result ?? PlatformResult.Failure(
                    "interaction.shortcut_registration_failed", "An interaction shortcut could not be registered.");
        return null;
    }

    private void RestoreConfiguration(
        LinuxInteractionConfiguration previous,
        bool wasStarted,
        bool sessionCancelArmed)
    {
        _heldActions.Clear();
        if (!wasStarted)
        {
            _shortcuts.Clear();
            _pushToTalk.Reset();
            return;
        }
        _ = _shortcuts.RegisterShortcuts(Bindings(previous, sessionCancelArmed));
        _pushToTalk.Configure(previous.PushToTalk);
        _ = _pushToTalk.Start();
        _configuration = previous;
        _sessionCancelArmed = sessionCancelArmed;
        _started = true;
    }

    private void OnShortcutPressed(object? sender, ShortcutTriggeredEventArgs args)
    {
        if (!_started || !IsInteractionAction(args.Name) || !_heldActions.Add(args.Name)) return;
        if (args.Name == SessionCancelActionName && !IsSessionCancelArmed())
        {
            _heldActions.Remove(args.Name);
            return;
        }
        switch (args.Name)
        {
            case ToggleActionName:
                if (IsStreamingStartPending())
                    RaiseFailure(new PlatformError("interaction.batch_while_streaming_starting", "Batch recording cannot start while live transcription is connecting."));
                else if (!_recording.HasOpenSession) Dispatch(token => StartCoreAsync(InteractionRecordingKind.Batch, token));
                else if (!_recording.IsStreaming) Dispatch(StopCoreAsync);
                else RaiseFailure(new PlatformError("interaction.batch_while_streaming", "Use the live-transcription shortcut to stop live transcription."));
                break;
            case StreamingActionName:
                HandleStreamingShortcut();
                break;
            case QuickCaptureActionName:
                // The toggle's own rules, with the file routing (macOS toggleQuickCapture).
                if (IsStreamingStartPending())
                    RaiseFailure(new PlatformError("interaction.batch_while_streaming_starting", "Quick Capture cannot start while live transcription is connecting."));
                else if (!_recording.HasOpenSession) Dispatch(token => StartCoreAsync(InteractionRecordingKind.Batch, token, quickCapture: true));
                else if (!_recording.IsStreaming) Dispatch(StopIntoQuickCaptureCoreAsync);
                else RaiseFailure(new PlatformError("interaction.batch_while_streaming", "Use the live-transcription shortcut to stop live transcription."));
                break;
            case CancelActionName when _recording.HasOpenSession:
            case SessionCancelActionName when _recording.HasOpenSession:
                Dispatch(CancelCoreAsync);
                break;
            case ChangeModeActionName:
                Dispatch(ChangeModeCoreAsync);
                break;
        }
    }

    private void OnShortcutReleased(object? sender, ShortcutTriggeredEventArgs args)
    {
        if (IsInteractionAction(args.Name)) _heldActions.Remove(args.Name);
    }

    private static bool IsInteractionAction(string name) => name is
        ToggleActionName or CancelActionName or ChangeModeActionName or StreamingActionName or SessionCancelActionName
            or QuickCaptureActionName;

    /// <summary>A held toggle or Quick Capture chord owns the recording it started or stopped, so a
    /// push-to-talk modifier inside that chord never starts, stops or cancels a recording itself.</summary>
    private bool IsRecordingShortcutHeld() =>
        _heldActions.Contains(ToggleActionName) || _heldActions.Contains(QuickCaptureActionName);

    private void OnPushToTalkPressed(object? sender, EventArgs args)
    {
        if (IsStreamingStartPending())
        {
            _pushToTalk.ResetToIdle();
            RaiseFailure(new PlatformError("interaction.batch_while_streaming_starting", "Push-to-talk cannot start while live transcription is connecting."));
        }
        else if (_started && !IsRecordingShortcutHeld() && !_recording.HasOpenSession)
            Dispatch(token => StartCoreAsync(InteractionRecordingKind.Batch, token));
        else if (_recording.HasOpenSession) _pushToTalk.ResetToIdle();
    }

    private void OnPushToTalkReleased(object? sender, EventArgs args)
    {
        if (_started && !IsRecordingShortcutHeld() && _recording.IsActive && !_recording.IsStreaming)
            Dispatch(StopCoreAsync);
    }

    private void OnPushToTalkInterfered(object? sender, EventArgs args)
    {
        if (_started && !IsRecordingShortcutHeld() && _recording.IsActive && !_recording.IsStreaming)
            Dispatch(CancelCoreAsync);
    }

    // #2250: Windows stops the session as soon as the provider fails (MainViewModel.Streaming.cs,
    // OnStreamingErrorReceived); Linux left the dead stream held until the user's next Stop.
    private void OnLiveSessionEnded(object? sender, EventArgs args)
    {
        if (_disposed) return;
        try { Dispatch(StopEndedStreamCoreAsync); }
        catch { /* A failed UI dispatch leaves the stream held; the user's Stop still ends it. */ }
    }

    private ValueTask StopEndedStreamCoreAsync(CancellationToken cancellationToken)
    {
        // Only a held stream whose worker is gone. A user Stop or Cancel that ran first left nothing
        // open, and a session started since then is active, so this never ends someone else's session.
        if (!_recording.IsStreaming || !_recording.HasOpenSession || _recording.IsActive)
            return ValueTask.CompletedTask;
        return StopCoreAsync(cancellationToken);
    }

    private void Dispatch(Func<CancellationToken, ValueTask> operation)
    {
        _dispatcher.Post(() => _ = RunGuardedAsync(operation));
    }

    private async Task RunGuardedAsync(Func<CancellationToken, ValueTask> action)
    {
        await _operation.WaitAsync();
        try
        {
            if (!_disposed) await action(CancellationToken.None);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            RaiseFailure(new PlatformError("interaction.operation_failed", "The transcription interaction could not be completed."));
            _pushToTalk.ResetToIdle();
        }
        finally
        {
            _operation.Release();
        }
    }

    public Task StartRecordingAsync(CancellationToken cancellationToken = default) =>
        RunGuardedAsync(token => StartCoreAsync(InteractionRecordingKind.Batch, token), cancellationToken);

    public Task StartStreamingAsync(CancellationToken cancellationToken = default) =>
        RunGuardedAsync(token => StartCoreAsync(InteractionRecordingKind.Streaming, token), cancellationToken);

    public Task StopRecordingAsync(CancellationToken cancellationToken = default) =>
        RunGuardedAsync(token => StopCoreAsync(token), cancellationToken);

    public Task CancelRecordingAsync(CancellationToken cancellationToken = default) =>
        RunGuardedAsync(token => CancelCoreAsync(token), cancellationToken);

    public Task ConfirmCancelRecordingAsync(CancellationToken cancellationToken = default) =>
        RunGuardedAsync(token => ConfirmCancelCoreAsync(token), cancellationToken);

    public void DismissCancelConfirmation() => _recording.DismissCancelConfirmation();

    private async Task RunGuardedAsync(
        Func<CancellationToken, ValueTask> action,
        CancellationToken cancellationToken)
    {
        await _operation.WaitAsync(cancellationToken);
        try
        {
            if (!_disposed) await action(cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            RaiseFailure(new PlatformError("interaction.operation_failed", "The transcription interaction could not be completed."));
            _pushToTalk.ResetToIdle();
        }
        finally { _operation.Release(); }
    }

    public Task StartQuickCaptureAsync(CancellationToken cancellationToken = default) =>
        RunGuardedAsync(token => StartCoreAsync(InteractionRecordingKind.Batch, token, quickCapture: true), cancellationToken);

    /// <summary>The Quick Capture shortcut during an ordinary batch recording: that recording stops and
    /// is saved to a file. Decided inside the serialized operation, so a stop that already ran (or a
    /// stream started since the press) is never re-routed.</summary>
    private ValueTask StopIntoQuickCaptureCoreAsync(CancellationToken cancellationToken)
    {
        if (!_recording.HasOpenSession || _recording.IsStreaming) return ValueTask.CompletedTask;
        _recording.RouteToQuickCapture();
        _restoreClipboardOnAbort = false;
        return StopCoreAsync(cancellationToken);
    }

    private async ValueTask StartCoreAsync(
        InteractionRecordingKind kind,
        CancellationToken cancellationToken,
        bool quickCapture = false)
    {
        if (kind == InteractionRecordingKind.Streaming && !_configuration.StreamingEnabled)
        {
            RaiseFailure(new PlatformError(
                "interaction.streaming_disabled",
                "Enable live transcription before starting a streaming session."));
            return;
        }
        if (_recording.HasOpenSession) return;
        _restoreClipboardOnAbort = !quickCapture;
        // Quick Capture pastes nothing, so it captures no target and leaves the clipboard session (and
        // any restore a previous dictation scheduled) untouched.
        if (!quickCapture)
        {
            _textInjection.CaptureTarget();
            _textInjection.StartSession();
        }
        try
        {
            var started = quickCapture
                ? await _recording.StartQuickCaptureAsync(cancellationToken)
                : await _recording.StartAsync(kind, cancellationToken);
            if (started.IsSuccess)
            {
                var sessionCancel = ArmSessionCancel();
                if (sessionCancel.IsFailure) RaiseFailure(sessionCancel.Error!);
                ArmDurationLimit();
                return;
            }
            DisarmSessionCancel();
            DisarmDurationLimit();
            RaiseFailure(started.Error!);
        }
        finally
        {
            // HasOpenSession, not IsActive: a live stream whose worker ended between a successful
            // start and here is still held, and Stop or Cancel ends its injection session (#1246).
            if (!_recording.HasOpenSession)
            {
                _textInjection.EndSession();
                if (!quickCapture) _ = await _textInjection.RestoreClipboardImmediatelyAsync(CancellationToken.None);
                _pushToTalk.ResetToIdle();
            }
        }
    }

    private void HandleStreamingShortcut()
    {
        CancellationTokenSource? pending;
        lock (_streamingStartGate) pending = _streamingStartCancellation;
        if (pending is not null)
        {
            pending.Cancel();
            return;
        }
        if (_recording.HasOpenSession)
        {
            if (_recording.IsStreaming) Dispatch(StopCoreAsync);
            else RaiseFailure(new PlatformError("interaction.streaming_while_batch", "Live transcription cannot start while batch recording is active."));
            return;
        }

        var cancellation = new CancellationTokenSource();
        lock (_streamingStartGate)
        {
            if (_disposed || _streamingStartCancellation is not null)
            {
                cancellation.Dispose();
                return;
            }
            _streamingStartCancellation = cancellation;
        }
        Dispatch(_ => StartStreamingFromShortcutAsync(cancellation));
    }

    private bool IsStreamingStartPending()
    {
        lock (_streamingStartGate) return _streamingStartCancellation is not null;
    }

    private async ValueTask StartStreamingFromShortcutAsync(CancellationTokenSource cancellation)
    {
        try { await StartCoreAsync(InteractionRecordingKind.Streaming, cancellation.Token); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        finally
        {
            lock (_streamingStartGate)
                if (ReferenceEquals(_streamingStartCancellation, cancellation))
                    _streamingStartCancellation = null;
            cancellation.Dispose();
        }
    }

    private async ValueTask StopCoreAsync(CancellationToken cancellationToken)
    {
        DisarmSessionCancel();
        DisarmDurationLimit();
        if (!_recording.HasOpenSession) return;
        InteractionStopOutcome outcome;
        try
        {
            outcome = await _recording.StopAsync(cancellationToken);
        }
        catch
        {
            if (_restoreClipboardOnAbort)
                _ = await _textInjection.RestoreClipboardImmediatelyAsync(CancellationToken.None);
            throw;
        }
        finally
        {
            _textInjection.EndSession();
            _pushToTalk.ResetToIdle();
        }
        if (outcome.RestoreClipboard) _textInjection.ScheduleClipboardRestore(_configuration.ClipboardRestoreDelay);
        if (outcome.Result.IsFailure) RaiseFailure(outcome.Result.Error!);
    }

    private async ValueTask CancelCoreAsync(CancellationToken cancellationToken)
    {
        var cancelled = false;
        try
        {
            if (!await _recording.RequestCancelAsync(cancellationToken)) return;
            cancelled = true;
        }
        finally
        {
            if (cancelled || !_recording.HasOpenSession) CompleteCancellation();
        }
    }

    private async ValueTask ConfirmCancelCoreAsync(CancellationToken cancellationToken)
    {
        try { await _recording.CancelAsync(cancellationToken); }
        finally { CompleteCancellation(); }
    }

    private void CompleteCancellation()
    {
        DisarmSessionCancel();
        DisarmDurationLimit();
        _textInjection.EndSession();
        if (_restoreClipboardOnAbort) _ = _textInjection.RestoreClipboardImmediatelyAsync(CancellationToken.None);
        _pushToTalk.ResetToIdle();
    }

    private ValueTask ChangeModeCoreAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var handlers = ChangeModeRequested;
        if (handlers is null) return ValueTask.CompletedTask;
        foreach (EventHandler handler in handlers.GetInvocationList())
            try { handler(this, EventArgs.Empty); } catch { }
        return ValueTask.CompletedTask;
    }

    private void RaiseFailure(PlatformError error)
    {
        var handlers = OperationFailed;
        if (handlers is null) return;
        foreach (EventHandler<PlatformError> handler in handlers.GetInvocationList())
            try { handler(this, error); } catch { }
    }

    private PlatformResult ArmSessionCancel()
    {
        long generation;
        lock (_sessionCancelGate)
        {
            if (_disposed || _sessionCancelArmed || _configuration.SessionCancelShortcut is null)
                return PlatformResult.Success();
            generation = ++_sessionCancelGeneration;
        }
        var desired = Bindings(_configuration, includeSessionCancel: true);
        var registered = _shortcuts.RegisterShortcuts(desired);
        var failure = FirstRegistrationFailure(desired, registered);
        if (failure is null)
        {
            lock (_sessionCancelGate)
            {
                if (!_disposed && generation == _sessionCancelGeneration)
                {
                    _sessionCancelArmed = true;
                    return PlatformResult.Success();
                }
            }
        }

        _heldActions.Remove(SessionCancelActionName);
        bool disposed;
        lock (_sessionCancelGate) disposed = _disposed;
        if (disposed) _shortcuts.Clear();
        else _ = _shortcuts.RegisterShortcuts(Bindings(_configuration));
        if (failure is null) return PlatformResult.Success();
        return PlatformResult.Failure(
            "interaction.session_cancel_registration_failed",
            "Escape cancellation is unavailable for this recording session.");
    }

    private void DisarmSessionCancel()
    {
        lock (_sessionCancelGate)
        {
            ++_sessionCancelGeneration;
            if (!_sessionCancelArmed) return;
            _sessionCancelArmed = false;
        }
        _heldActions.Remove(SessionCancelActionName);
        var idle = Bindings(_configuration);
        var registered = _shortcuts.RegisterShortcuts(idle);
        if (FirstRegistrationFailure(idle, registered) is null) return;

        // Fail closed: never leave bare Escape grabbed after the session ends.
        _shortcuts.Clear();
        registered = _shortcuts.RegisterShortcuts(idle);
        if (FirstRegistrationFailure(idle, registered) is not null)
            RaiseFailure(new PlatformError(
                "interaction.shortcut_restore_failed",
                "Desktop shortcuts could not be restored after recording."));
    }

    private bool IsSessionCancelArmed()
    {
        lock (_sessionCancelGate) return _sessionCancelArmed;
    }

    private void ArmDurationLimit()
    {
        IDisposable? previous;
        long generation;
        lock (_durationGate)
        {
            previous = _durationLimit;
            _durationLimit = null;
            generation = ++_durationGeneration;
        }
        previous?.Dispose();
        var scheduled = _durationScheduler.Schedule(
            _maximumRecordingDuration, () => OnDurationLimit(generation));
        var retain = false;
        lock (_durationGate)
        {
            if (!_disposed && generation == _durationGeneration)
            {
                _durationLimit = scheduled;
                retain = true;
            }
        }
        if (!retain) scheduled.Dispose();
    }

    private void OnDurationLimit(long generation)
    {
        lock (_durationGate)
        {
            if (_disposed || generation != _durationGeneration) return;
        }
        try { _dispatcher.Post(() => _ = RunDurationLimitAsync(generation)); }
        catch { /* A failed UI dispatch must not stop or leak a background callback. */ }
    }

    private async Task RunDurationLimitAsync(long generation)
    {
        await _operation.WaitAsync();
        try
        {
            lock (_durationGate)
            {
                if (_disposed || generation != _durationGeneration) return;
            }
            if (!_recording.HasOpenSession)
            {
                DisarmDurationLimit();
                return;
            }
            // A held live stream (#1246) is ended through the same Stop path, so the limit still
            // bounds the session and the Escape grab. It gets no limit message: nothing has been
            // streaming since the connection was lost, and Stop reports the stream's own failure.
            if (_recording.IsActive)
                RaiseFailure(_recording.IsStreaming
                    ? new PlatformError(
                        "interaction.streaming_duration_limit_reached",
                        "Streaming reached the 20-minute safety limit.")
                    : new PlatformError(
                        "interaction.recording_duration_limit_reached",
                        "Recording stopped after reaching the 20-minute safety limit."));
            await StopCoreAsync(CancellationToken.None);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            RaiseFailure(new PlatformError(
                "interaction.duration_limit_stop_failed",
                "The recording safety limit could not stop transcription cleanly."));
            _pushToTalk.ResetToIdle();
        }
        finally { _operation.Release(); }
    }

    private void DisarmDurationLimit()
    {
        IDisposable? durationLimit;
        lock (_durationGate)
        {
            ++_durationGeneration;
            durationLimit = _durationLimit;
            _durationLimit = null;
        }
        durationLimit?.Dispose();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_streamingStartGate) _streamingStartCancellation?.Cancel();
        DisarmSessionCancel();
        DisarmDurationLimit();
        _started = false;
        _shortcuts.ShortcutPressed -= OnShortcutPressed;
        _shortcuts.ShortcutReleased -= OnShortcutReleased;
        _pushToTalk.Pressed -= OnPushToTalkPressed;
        _pushToTalk.Released -= OnPushToTalkReleased;
        _pushToTalk.Interfered -= OnPushToTalkInterfered;
        _recording.LiveSessionEnded -= OnLiveSessionEnded;
        _shortcuts.Clear();
        _pushToTalk.Reset();
        _textInjection.EndSession();
        // An event callback may still be awaiting the recording operation. Do
        // not dispose the semaphore while that callback can legally release it.
        OperationFailed = null;
        ChangeModeRequested = null;
    }
}
