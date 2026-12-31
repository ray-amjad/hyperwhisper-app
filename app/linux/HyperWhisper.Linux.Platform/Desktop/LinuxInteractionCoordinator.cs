using HyperWhisper.Linux.Platform.Input;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.SharedCore;

namespace HyperWhisper.Linux.Platform.Desktop;

public sealed record LinuxInteractionConfiguration(
    GlobalShortcut? ToggleShortcut,
    PushToTalkConfiguration PushToTalk,
    TimeSpan ClipboardRestoreDelay,
    GlobalShortcut? CancelShortcut = null,
    GlobalShortcut? ChangeModeShortcut = null)
{
    public GlobalShortcut? SessionCancelShortcut { get; init; } = new(
        ShortcutModifiers.None, new ShortcutKeyCode("Escape"));

    public static LinuxInteractionConfiguration Default { get; } = new(
        new GlobalShortcut(ShortcutModifiers.Control | ShortcutModifiers.Alt),
        new PushToTalkConfiguration(PushToTalkMode.Disabled),
        TimeSpan.FromMilliseconds(750),
        // XGrabKey would steal a persistent bare Escape from every application.
        // Bare Escape is instead supplied by SessionCancelShortcut only while active.
        null,
        new GlobalShortcut(ShortcutModifiers.Control | ShortcutModifiers.Shift, new ShortcutKeyCode("Period")));
}

public enum InteractionRecordingKind { Batch }

/// <summary>
/// The recording cap fired on a session that was still capturing: the coordinator is about to stop
/// it and transcribe what was recorded (macOS <c>armRecordingMaxDurationTimer</c>). <see cref="Limit"/>
/// is the cap that was armed when the session started, not the setting's current value, so the
/// message names the limit the user actually hit.
/// </summary>
public sealed class InteractionDurationLimitReachedEventArgs(TimeSpan limit) : EventArgs
{
    public TimeSpan Limit { get; } = limit;

    /// <summary>The whole minutes the toast names. macOS writes <c>Int(maxDuration) / 60</c>; a
    /// sub-minute cap (only reachable by hand-editing settings) reads "1-minute", never "0-minute".</summary>
    public int LimitMinutes => Math.Max(1, (int)(Limit.TotalSeconds / 60));
}

public sealed record InteractionStopOutcome(PlatformResult Result, bool RestoreClipboard = true)
{
    /// <summary>The user ended it, so it is neither a result nor a failure.</summary>
    public bool Cancelled { get; init; }

    /// <summary>
    /// The restore is only for a paste, whose text is already in the app. Text that was only copied
    /// (auto-paste off, no target, focus moved) stays on the clipboard until the user pastes it, as on macOS.
    /// </summary>
    public static InteractionStopOutcome FromInjection(
        PlatformResult result,
        TextInjectionOutcome? injectionOutcome,
        bool restoreClipboardPreference) => new(
            result,
            restoreClipboardPreference && injectionOutcome
                is not (TextInjectionOutcome.CopiedToClipboard or TextInjectionOutcome.SecureFieldSkipped));
}

/// <summary>
/// Small application seam used by the Linux input adapters. Implementations own
/// the actual recording operation; the coordinator owns only
/// input event serialization and the safe text-injection session boundaries.
/// </summary>
public interface IInteractionRecordingSession
{
    bool IsActive { get; }
    /// <summary>A session is held that only Stop or Cancel may end.</summary>
    bool HasOpenSession => IsActive;
    /// <summary>A recording has stopped and its result is still in flight (transcription, or a
    /// history retry). The dictation coordinator ignores a second press then, instead of queueing a Stop.</summary>
    bool IsProcessing => false;
    ValueTask<PlatformResult> StartAsync(
        InteractionRecordingKind kind,
        CancellationToken cancellationToken = default);
    ValueTask<InteractionStopOutcome> StopAsync(CancellationToken cancellationToken = default);
    ValueTask<InteractionStopOutcome> StopDictationAsync(LinuxInteractionCoordinator coordinator,
        CancellationToken cancellationToken) => StopAsync(cancellationToken);
    ValueTask CancelAsync(CancellationToken cancellationToken = default);
    /// <summary>Ends the transcription of the recording that is being stopped, and nothing else. It does
    /// not wait. False when no recording is being stopped.</summary>
    bool CancelProcessing() => false;
    async ValueTask<bool> RequestCancelAsync(CancellationToken cancellationToken = default)
    {
        await CancelAsync(cancellationToken);
        return true;
    }
    void DismissCancelConfirmation() { }
    /// <summary>"Cancel recording?" is showing.</summary>
    bool IsConfirmingCancel => false;
    /// <summary>The capture ended by itself, with the reason. Raised on any thread.</summary>
    event EventHandler<PlatformError>? CaptureLost { add { } remove { } }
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
            // Task.Delay throws past ~24.8 days; a hand-edited cap that long must still fire, not
            // fault inside this discarded task and silently act as Off. Wait in bounded steps.
            var maximumStep = TimeSpan.FromDays(1);
            var remaining = delay;
            while (remaining > maximumStep)
            {
                await Task.Delay(maximumStep, cancellationToken).ConfigureAwait(false);
                remaining -= maximumStep;
            }
            await Task.Delay(remaining, cancellationToken).ConfigureAwait(false);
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
    public const string SessionCancelActionName = "session-cancel-transcription";
    public const string ConfirmCancelActionName = "confirm-cancel-transcription";
    private static readonly NamedShortcut ConfirmCancel = new(ConfirmCancelActionName, new(ShortcutModifiers.None, new("Enter")));

    private readonly IGlobalShortcutService _shortcuts;
    private readonly IPushToTalkMonitor _pushToTalk;
    private readonly ITextInjectionService _textInjection;
    private readonly IInteractionRecordingSession _recording;
    private readonly IUiDispatcher _dispatcher;
    private readonly IInteractionDurationScheduler _durationScheduler;
    private TimeSpan? _maximumRecordingDuration;
    private readonly SemaphoreSlim _operation = new(1, 1);
    private readonly object _durationGate = new();
    private readonly object _sessionCancelGate = new();
    private IDisposable? _durationLimit;
    private long _durationGeneration;
    private LinuxInteractionConfiguration _configuration = LinuxInteractionConfiguration.Default;
    // Not read from _configuration: that is the last configuration whose shortcuts started, and
    // recording from the tray or the window works without any (#3340).
    private TimeSpan _clipboardRestoreDelay = LinuxInteractionConfiguration.Default.ClipboardRestoreDelay;
    private readonly HashSet<string> _heldActions = new(StringComparer.Ordinal);
    private bool _started;
    private bool _paused;
    private bool _pushToTalkDown;
    private bool _sessionCancelArmed;
    private volatile bool _confirmCancelArmed;
    private volatile bool _startQueued;
    private long _sessionCancelGeneration;
    private bool _disposed;

    /// <summary>One recording this coordinator started. Operations run one after another, so a cancel can
    /// run only after its recording ended, when the workflow already runs another job (a waiting file
    /// import starts at once). A cancel carries the recording it was pressed for, and spares that job.</summary>
    private sealed class DictationSession
    {
        public bool Ended { get; set; }
        public CancellationTokenSource? PendingStart;
        public bool StopStarted;
        public volatile bool ApiCancelRequested;
    }

    // Read by a press on any thread; written only under _operation. Null while none is open.
    private volatile DictationSession? _session;

    public LinuxInteractionCoordinator(
        IGlobalShortcutService shortcuts,
        IPushToTalkMonitor pushToTalk,
        ITextInjectionService textInjection,
        IInteractionRecordingSession recording,
        IUiDispatcher dispatcher)
        : this(shortcuts, pushToTalk, textInjection, recording, dispatcher,
            new InteractionDurationScheduler(), DefaultMaximumRecordingDuration)
    {
    }

    internal LinuxInteractionCoordinator(
        IGlobalShortcutService shortcuts,
        IPushToTalkMonitor pushToTalk,
        ITextInjectionService textInjection,
        IInteractionRecordingSession recording,
        IUiDispatcher dispatcher,
        IInteractionDurationScheduler durationScheduler,
        TimeSpan? maximumRecordingDuration)
    {
        _shortcuts = shortcuts ?? throw new ArgumentNullException(nameof(shortcuts));
        _pushToTalk = pushToTalk ?? throw new ArgumentNullException(nameof(pushToTalk));
        _textInjection = textInjection ?? throw new ArgumentNullException(nameof(textInjection));
        _recording = recording ?? throw new ArgumentNullException(nameof(recording));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _durationScheduler = durationScheduler ?? throw new ArgumentNullException(nameof(durationScheduler));
        MaximumRecordingDuration = maximumRecordingDuration;
        _shortcuts.ShortcutPressed += OnShortcutPressed;
        _shortcuts.ShortcutReleased += OnShortcutReleased;
        _pushToTalk.Pressed += OnPushToTalkPressed;
        _pushToTalk.Released += OnPushToTalkReleased;
        _pushToTalk.Interfered += OnPushToTalkInterfered;
        _recording.CaptureLost += OnCaptureLost;
    }

    /// <summary>macOS <c>maxRecordingDurationSeconds</c>' default: one hour.</summary>
    public static TimeSpan DefaultMaximumRecordingDuration { get; } = TimeSpan.FromHours(1);

    /// <summary>
    /// Settings → Storage → Max recording duration. Null is Off (macOS stores 0): no cap is armed.
    /// Zero or a negative value is Off too. Read once when a session starts, as macOS does, so a
    /// change mid-recording applies to the next recording and never re-arms or kills this one.
    /// </summary>
    public TimeSpan? MaximumRecordingDuration
    {
        get { lock (_durationGate) return _maximumRecordingDuration; }
        set { lock (_durationGate) _maximumRecordingDuration = value > TimeSpan.Zero ? value : null; }
    }

    public event EventHandler<PlatformError>? OperationFailed;

    /// <summary>The recording cap stopped a capturing session; raised just before its Stop, which
    /// transcribes it.</summary>
    public event EventHandler<InteractionDurationLimitReachedEventArgs>? DurationLimitReached;
    /// <summary>
    /// Content-free request to select the next configured mode. Native key names
    /// and key events are deliberately not exposed beyond the shortcut module.
    /// </summary>
    public event EventHandler? ChangeModeRequested;

    /// <summary>The user's clipboard restore delay. It applies whether or not the shortcuts can start.</summary>
    public void SetClipboardRestoreDelay(TimeSpan delay)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(delay, TimeSpan.Zero);
        _clipboardRestoreDelay = delay;
    }

    /// <summary>
    /// A failure keeps the previous shortcuts and push-to-talk. On first launch the other shortcuts
    /// can start without push-to-talk. A valid restore delay is applied either way.
    /// </summary>
    public PlatformResult ConfigureAndStart(LinuxInteractionConfiguration configuration)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(configuration);
        if (configuration.ClipboardRestoreDelay >= TimeSpan.Zero)
            SetClipboardRestoreDelay(configuration.ClipboardRestoreDelay);
        var validated = Validate(configuration);
        if (validated.IsFailure) return validated;
        // A bad stored push-to-talk chord must not disarm the other shortcuts on first launch.
        // On reconfiguration, keep the previous working set intact.
        var pushToTalkValidation = ValidatePushToTalk(configuration);
        if (pushToTalkValidation.IsFailure)
        {
            if (_started) return pushToTalkValidation;
            configuration = configuration with { PushToTalk = new(PushToTalkMode.Disabled) };
        }

        var wasStarted = _started;
        var previousSessionCancelArmed = _sessionCancelArmed;
        var previous = _configuration;
        _started = false;
        _heldActions.Clear();
        var armSessionCancel = _recording.HasOpenSession && configuration.SessionCancelShortcut is not null;
        var desiredBindings = Bindings(configuration, armSessionCancel);
        var registered = RegisterShortcuts(desiredBindings);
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
            if (wasStarted)
            {
                RestoreConfiguration(previous, wasStarted, previousSessionCancelArmed);
                return pushToTalkStart;
            }
            DisablePushToTalk();
            configuration = configuration with { PushToTalk = new(PushToTalkMode.Disabled) };
        }
        _configuration = configuration;
        _sessionCancelArmed = armSessionCancel;
        _started = true;
        if (_paused) DisablePushToTalk();
        return pushToTalkStart.IsFailure ? pushToTalkStart : pushToTalkValidation;
    }

    /// <summary>
    /// Takes every shortcut off the desktop while a recorder box waits for a chord (#3297): a grabbed
    /// chord fires instead of reaching the box. The configuration stays, and one set meanwhile is
    /// still checked against the desktop; resuming puts the current one on.
    /// </summary>
    public void SetPaused(bool paused)
    {
        if (_disposed || _paused == paused) return;
        _paused = paused;
        if (!_started) return;
        if (paused)
        {
            // Its release will not be heard any more, so a held press ends here.
            if (_pushToTalkDown) OnPushToTalkReleased(this, EventArgs.Empty);
            _heldActions.Clear();
            _shortcuts.Clear();
            DisablePushToTalk();
            return;
        }
        var desired = Bindings(_configuration, IsSessionCancelArmed());
        var shortcuts = FirstRegistrationFailure(desired, RegisterShortcuts(desired));
        _pushToTalk.Configure(_configuration.PushToTalk);
        var pushToTalk = _pushToTalk.Start();
        if ((shortcuts?.Error ?? pushToTalk.Error) is { } error) RaiseFailure(error);
    }

    private void DisablePushToTalk()
    {
        _pushToTalk.Configure(new(PushToTalkMode.Disabled));
        _ = _pushToTalk.Start();
    }

    private IReadOnlyDictionary<string, PlatformResult> RegisterShortcuts(IReadOnlyList<NamedShortcut> bindings)
    {
        if (_confirmCancelArmed) bindings = [.. bindings, ConfirmCancel];
        var registered = _shortcuts.RegisterShortcuts(bindings);
        if (_paused) _shortcuts.Clear();
        return registered;
    }

    /// <summary>
    /// For a refused shortcut set: the working shortcuts stay as they are, and the two settings that
    /// travel in the same configuration but are not shortcuts still take their new value (#2934).
    /// </summary>
    public void KeepShortcuts(TimeSpan clipboardRestoreDelay, bool doublePressLock)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        SetClipboardRestoreDelay(clipboardRestoreDelay);
        _configuration = _configuration with
        {
            ClipboardRestoreDelay = clipboardRestoreDelay,
            PushToTalk = _configuration.PushToTalk with { DoublePressLock = doublePressLock },
        };
        // Not Configure: that drops a press in progress, and its recording would never get a release.
        _pushToTalk.SetDoublePressLock(doublePressLock);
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
        return PlatformResult.Success();
    }

    private static PlatformResult ValidatePushToTalk(LinuxInteractionConfiguration configuration)
    {
        if (configuration.PushToTalk.Mode == PushToTalkMode.CustomShortcut
            && (configuration.PushToTalk.CustomShortcut is not { IsEmpty: false } customPushToTalk
                || IsBareModifier(customPushToTalk)))
            return PlatformResult.Failure("interaction.push_to_talk_invalid", "Choose a valid push-to-talk shortcut.");
        if (ConfiguredPushToTalkShortcut(configuration.PushToTalk) is { } pushToTalk
            && Bindings(configuration, includeSessionCancel: true).Any(binding => SameShortcut(binding.Shortcut, pushToTalk)))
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
        _ = RegisterShortcuts(Bindings(previous, sessionCancelArmed));
        _pushToTalk.Configure(previous.PushToTalk);
        _ = _pushToTalk.Start();
        _configuration = previous;
        _sessionCancelArmed = sessionCancelArmed;
        _started = true;
        if (_paused) DisablePushToTalk();
    }

    private void OnShortcutPressed(object? sender, ShortcutTriggeredEventArgs args)
    {
        if (!_started || _paused || !IsInteractionAction(args.Name) || !_heldActions.Add(args.Name)) return;
        if (args.Name == SessionCancelActionName && !IsSessionCancelArmed())
        {
            _heldActions.Remove(args.Name);
            return;
        }
        if (args.Name == ConfirmCancelActionName)
        {
            var confirmed = _session;
            Dispatch(token => _recording.IsConfirmingCancel ? ConfirmCancelCoreAsync(confirmed, token) : ValueTask.CompletedTask);
            return;
        }
        DictationEvent? input = args.Name switch
        {
            ToggleActionName => DictationEvent.ToggleDown,
            CancelActionName or SessionCancelActionName => DictationEvent.CancelPressed,
            ChangeModeActionName => DictationEvent.ChangeModePressed,
            _ => null,
        };
        if (input == DictationEvent.ToggleDown && _startQueued)
        {
            // Pressed again before the microphone was open: the user wants it to end.
            AfterStart(DictationEvent.ToggleDown, toggleHeld: false);
            return;
        }
        // The toggle key was just added to the held set; the press itself sees it as not held yet.
        if (input is { } pressed)
            Perform(
                Decide(pressed, toggleHeld: args.Name != ToggleActionName && _heldActions.Contains(ToggleActionName)),
                recordingOnly: args.Name == SessionCancelActionName);
    }

    /// <summary>
    /// Asks the shared dictation coordinator (hw_input::dictation, Rust-unification piece 13) what
    /// <paramref name="input"/> means right now. The state is rebuilt from the recording session on
    /// every call rather than kept here, so the coordinator can never drift from what is really running.
    /// Linux records batch only: it never sends a streaming event and never builds a streaming state.
    /// </summary>
    private DictationStepResult Decide(DictationEvent input, bool toggleHeld) =>
        SharedCoreBridge.DictationStep(
            CurrentDictationState(toggleHeld),
            // The recording session plays the start and stop sounds itself, at the same moments.
            new DictationConfig(StreamingEnabled: false, SoundEffects: false),
            input,
            (ulong)Environment.TickCount64);

    private DictationState CurrentDictationState(bool toggleHeld)
    {
        if (!_recording.HasOpenSession) return new(ToggleHeld: toggleHeld);
        return new(_recording.IsProcessing ? DictationPhase.Transcribing : DictationPhase.Recording, DictationKind.Batch, toggleHeld);
    }

    /// <summary>Performs the effects of an input decision. Sounds and the transcription pipeline are
    /// the recording session's; this only starts, stops, cancels and reports.</summary>
    private void Perform(DictationStepResult decision, bool recordingOnly = false)
    {
        var session = _session;
        foreach (var effect in decision.Effects)
        {
            switch (effect.Action)
            {
                case DictationAction.StartBatch:
                    _startQueued = true;
                    Dispatch(StartQueuedAsync);
                    break;
                case DictationAction.StopRecording:
                    Dispatch(StopCoreAsync);
                    break;
                case DictationAction.RequestCancel:
                    DispatchCancel(session, recordingOnly);
                    break;
                case DictationAction.ChangeMode:
                    Dispatch(ChangeModeCoreAsync);
                    break;
                case DictationAction.ResetPushToTalk:
                    _pushToTalk.ResetToIdle();
                    _pushToTalkDown = false; // the reset press gets no release
                    break;
                case DictationAction.ShowError when effect.Error is { } error:
                    RaiseFailure(ErrorFor(error));
                    break;
            }
        }
    }

    // The stop holds the operation until its text is in the app, so a cancel of it cannot wait for its turn.
    private void DispatchCancel(DictationSession? session, bool recordingOnly) => _dispatcher.Post(() =>
    {
        if (session is { StopStarted: true } && _recording.CancelProcessing()) return;
        _ = RunGuardedAsync(token => CancelCoreAsync(session, recordingOnly, token));
    });

    private static PlatformError ErrorFor(DictationError error) => error switch
    {
        DictationError.RecordingDurationLimit => new("interaction.recording_duration_limit_reached", "Recording stopped after reaching the 20-minute safety limit."),
        _ => new("interaction.operation_failed", "The transcription interaction could not be completed."),
    };

    private void OnShortcutReleased(object? sender, ShortcutTriggeredEventArgs args)
    {
        if (IsInteractionAction(args.Name)) _heldActions.Remove(args.Name);
    }

    private static bool IsInteractionAction(string name) => name is
        ToggleActionName or CancelActionName or ChangeModeActionName or SessionCancelActionName or ConfirmCancelActionName;

    private void OnPushToTalkPressed(object? sender, EventArgs args)
    {
        _pushToTalkDown = true;
        var decision = Decide(DictationEvent.PttDown, _heldActions.Contains(ToggleActionName));
        // Before the shortcuts are started a press may only reset the monitor.
        if (!_started && decision.Has(DictationAction.StartBatch)) return;
        Perform(decision);
    }

    private void OnPushToTalkReleased(object? sender, EventArgs args)
    {
        _pushToTalkDown = false;
        if (_started) EndPushToTalk(DictationEvent.PttUp);
    }

    private void OnPushToTalkInterfered(object? sender, EventArgs args)
    {
        _pushToTalkDown = false;
        if (_started) EndPushToTalk(DictationEvent.PttInterfered);
    }

    /// <summary>A start can wait seconds for a microphone after sleep. A key let go meanwhile ends the
    /// recording as soon as it began; nothing else would.</summary>
    private void EndPushToTalk(DictationEvent input)
    {
        var toggleHeld = _heldActions.Contains(ToggleActionName);
        if (_startQueued) AfterStart(input, toggleHeld);
        else Perform(Decide(input, toggleHeld));
    }

    /// <summary>Decides when the start is over. A start that failed leaves nothing to end.</summary>
    private void AfterStart(DictationEvent input, bool toggleHeld) => _dispatcher.Post(async () =>
    {
        await _operation.WaitAsync();
        _operation.Release();
        if (!_disposed && _recording.HasOpenSession) Perform(Decide(input, toggleHeld));
    });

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
        RunGuardedAsync(StartQueuedAsync, cancellationToken);

    // From a key, the tray or the first setup: a key pressed before the microphone is open means this start.
    private async ValueTask StartQueuedAsync(CancellationToken cancellationToken)
    {
        _startQueued = true;
        try { await StartCoreAsync(InteractionRecordingKind.Batch, cancellationToken); }
        finally { _startQueued = false; }
    }

    public Task StopRecordingAsync(CancellationToken cancellationToken = default) =>
        RunGuardedAsync(token => StopCoreAsync(token), cancellationToken);

    /// <summary>Route an external stop through the same UI and clipboard lifecycle as a hotkey.
    /// Return null for a recording we did not start. Never stop a later session queued ahead of us.</summary>
    public Task? TryStopDictationAsync(Func<CancellationToken, ValueTask<InteractionStopOutcome>> stop,
        CancellationToken cancellationToken) =>
        TryEndDictationAsync(stop, cancellationToken);

    /// <summary>
    /// Runs another try of a recording that failed. Its text goes to the window that is in front now.
    /// </summary>
    public Task RetryRecordingAsync(Func<CancellationToken, ValueTask<InteractionStopOutcome>> retry,
        CancellationToken cancellationToken = default) => RunGuardedAsync(async token =>
        {
            if (_recording.HasOpenSession) return;
            _textInjection.CaptureTarget();
            _textInjection.StartSession();
            InteractionStopOutcome outcome;
            try { outcome = await retry(token); }
            finally { _textInjection.EndSession(); }
            if (outcome.RestoreClipboard) _textInjection.ScheduleClipboardRestore(_clipboardRestoreDelay);
            if (outcome.Result.IsFailure) RaiseFailure(outcome.Result.Error!);
        }, cancellationToken);

    public Task? TryCancelDictationAsync(CancellationToken cancellationToken) =>
        TryEndDictationAsync(null, cancellationToken);

    public bool ApiCancelRequested => _session is { ApiCancelRequested: true };

    private Task? TryEndDictationAsync(Func<CancellationToken, ValueTask<InteractionStopOutcome>>? stop,
        CancellationToken cancellationToken)
    {
        var session = _session;
        if (session is null) return null;
        // A queued stop can still run cancel instead. Once stop owns cleanup, return null
        // so the API interrupts the workflow even while stop is awaiting diagnostics.
        if (stop is null)
        {
            lock (session)
            {
                if (cancellationToken.IsCancellationRequested) return Task.FromCanceled(cancellationToken);
                if (!session.StopStarted && _recording.IsProcessing) return null;
                if (session.PendingStart is null && !_recording.IsActive) return null;
                session.ApiCancelRequested = true;
                if (session.StopStarted) return null;
                // Context capture and OCR hold _operation until startup unwinds.
                session.PendingStart?.Cancel();
            }
            // Once marked, the session must finish cancelling even if the caller disconnects.
            cancellationToken = CancellationToken.None;
        }
        return _dispatcher.InvokeAsync(async () =>
        {
            await _operation.WaitAsync(cancellationToken);
            try
            {
                if (_disposed || session != _session) return;
                if (stop is not null) await StopCoreAsync(cancellationToken, stop);
                else await ConfirmCancelCoreAsync(session, cancellationToken);
            }
            finally { _operation.Release(); }
        }, cancellationToken).AsTask();
    }

    public Task CancelRecordingAsync(CancellationToken cancellationToken = default)
    {
        var session = _session;
        if (session is { StopStarted: true } && _recording.CancelProcessing()) return Task.CompletedTask;
        return RunGuardedAsync(token => CancelCoreAsync(session, recordingOnly: false, token), cancellationToken);
    }

    public Task ConfirmCancelRecordingAsync(CancellationToken cancellationToken = default)
    {
        var session = _session;
        return RunGuardedAsync(token => ConfirmCancelCoreAsync(session, token), cancellationToken);
    }

    public void DismissCancelConfirmation()
    {
        _recording.DismissCancelConfirmation();
        SetConfirmCancelArmed(false);
    }

    /// <summary>Enter answers "Cancel recording?" (macOS), while it shows. Only where a grab keeps the key
    /// from the app in front: there, Enter could send a half-written message.</summary>
    private void SetConfirmCancelArmed(bool armed)
    {
        armed &= _shortcuts is IGrabbingShortcutService { GrabsKeys: true } && IsSessionCancelArmed();
        if (_confirmCancelArmed == armed) return;
        _confirmCancelArmed = armed;
        _heldActions.Remove(ConfirmCancelActionName);
        var desired = Bindings(_configuration, IsSessionCancelArmed());
        var registered = RegisterShortcuts(desired);
        if (!armed || registered.TryGetValue(ConfirmCancelActionName, out var enter) && enter.IsSuccess) return;
        // Another app has the key. The shortcuts that worked before come back without it.
        _confirmCancelArmed = false;
        _ = RegisterShortcuts(desired);
    }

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

    private async ValueTask StartCoreAsync(
        InteractionRecordingKind kind,
        CancellationToken cancellationToken)
    {
        if (_recording.HasOpenSession) return;
        using var start = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var session = _session = new DictationSession { PendingStart = start };
        var recording = false;
        // On Wayland this launches the AT-SPI walk that records the focused field and returns without
        // waiting for its answer; the paste awaits it, so the walk no longer delays the recording start.
        _textInjection.CaptureTarget();
        _textInjection.StartSession();
        try
        {
            var started = await _recording.StartAsync(kind, start.Token);
            if (started.IsSuccess)
            {
                recording = true;
                var sessionCancel = ArmSessionCancel();
                if (sessionCancel.IsFailure) RaiseFailure(sessionCancel.Error!);
                ArmDurationLimit();
                return;
            }
            DisarmSessionCancel();
            DisarmDurationLimit();
            RaiseFailure(started.Error!);
        }
        catch (OperationCanceledException) when (session.ApiCancelRequested && !cancellationToken.IsCancellationRequested) { }
        finally
        {
            lock (session) session.PendingStart = null;
            if (!recording) EndDictationSession();
            if (!_recording.HasOpenSession)
            {
                _textInjection.EndSession();
                _ = await _textInjection.RestoreClipboardImmediatelyAsync(CancellationToken.None);
                _pushToTalk.ResetToIdle();
            }
        }
    }

    private ValueTask StopCoreAsync(CancellationToken cancellationToken) =>
        StopCoreAsync(cancellationToken, token => _recording.StopDictationAsync(this, token));

    private async ValueTask StopCoreAsync(CancellationToken cancellationToken,
        Func<CancellationToken, ValueTask<InteractionStopOutcome>> stop)
    {
        DisarmDurationLimit();
        SetConfirmCancelArmed(false);
        // Only a live recording can be stopped. A stop that waited behind the one that ended its recording
        // finds none, or another job: a waiting file import starts as soon as the dictation is done.
        if (!_recording.HasOpenSession || _recording.IsProcessing)
        {
            DisarmSessionCancel();
            return;
        }
        var session = _session;
        if (session is not null)
        {
            lock (session) session.StopStarted = !session.ApiCancelRequested;
            if (!session.StopStarted)
            {
                await ConfirmCancelCoreAsync(session, CancellationToken.None);
                return;
            }
        }
        InteractionStopOutcome outcome;
        try
        {
            outcome = await stop(cancellationToken);
        }
        catch
        {
            _ = await _textInjection.RestoreClipboardImmediatelyAsync(CancellationToken.None);
            throw;
        }
        finally
        {
            // Escape stops the transcription too (macOS), so it is given back only here.
            DisarmSessionCancel();
            EndDictationSession();
            _textInjection.EndSession();
            _pushToTalk.ResetToIdle();
        }
        if (session?.ApiCancelRequested == true || outcome.Cancelled)
            _ = await _textInjection.RestoreClipboardImmediatelyAsync(CancellationToken.None);
        else if (outcome.RestoreClipboard) _textInjection.ScheduleClipboardRestore(_clipboardRestoreDelay);
        if (outcome.Result.IsFailure) RaiseFailure(outcome.Result.Error!);
    }

    /// <param name="session">The recording that was open when the cancel was pressed; null when none was,
    /// and the cancel then means whatever runs.</param>
    /// <param name="recordingOnly">Escape: grabbed for a live recording, it never cancels another job.</param>
    private async ValueTask CancelCoreAsync(
        DictationSession? session, bool recordingOnly, CancellationToken cancellationToken)
    {
        if (IsOver(session))
        {
            CompleteCancellation();
            return;
        }
        if (recordingOnly && _recording.IsProcessing) return;
        var cancelled = false;
        try
        {
            if (!await _recording.RequestCancelAsync(cancellationToken))
            {
                SetConfirmCancelArmed(_recording.IsConfirmingCancel);
                return;
            }
            cancelled = true;
        }
        finally
        {
            if (cancelled || !_recording.HasOpenSession) CompleteCancellation();
        }
    }

    private async ValueTask ConfirmCancelCoreAsync(DictationSession? session, CancellationToken cancellationToken)
    {
        try { if (!IsOver(session)) await _recording.CancelAsync(cancellationToken); }
        finally { CompleteCancellation(); }
    }

    /// <summary>The recording a cancel was pressed for has ended. A recording that is open now was asked
    /// for before that press, as operations run in order, so the cancel is meant for it.</summary>
    private bool IsOver(DictationSession? session) => session is { Ended: true } && _session is null;

    private void EndDictationSession()
    {
        if (_session is { } session) session.Ended = true;
        _session = null;
    }

    private void CompleteCancellation()
    {
        EndDictationSession();
        DisarmSessionCancel();
        DisarmDurationLimit();
        _textInjection.EndSession();
        _ = _textInjection.RestoreClipboardImmediatelyAsync(CancellationToken.None);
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

    private void RaiseDurationLimitReached(InteractionDurationLimitReachedEventArgs args)
    {
        var handlers = DurationLimitReached;
        if (handlers is null) return;
        foreach (EventHandler<InteractionDurationLimitReachedEventArgs> handler in handlers.GetInvocationList())
            try { handler(this, args); } catch { }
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
        var registered = RegisterShortcuts(desired);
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
        else _ = RegisterShortcuts(Bindings(_configuration));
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
            _confirmCancelArmed = false;
        }
        _heldActions.Remove(SessionCancelActionName);
        _heldActions.Remove(ConfirmCancelActionName);
        var idle = Bindings(_configuration);
        var registered = RegisterShortcuts(idle);
        if (FirstRegistrationFailure(idle, registered) is null) return;

        // Fail closed: never leave bare Escape grabbed after the session ends.
        _shortcuts.Clear();
        registered = RegisterShortcuts(idle);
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
        TimeSpan? limit;
        lock (_durationGate)
        {
            previous = _durationLimit;
            _durationLimit = null;
            generation = ++_durationGeneration;
            limit = _maximumRecordingDuration;
        }
        previous?.Dispose();
        // Off: nothing is armed. The generation still moved, so a callback of an earlier session
        // that is already queued finds a stale generation and does nothing.
        if (limit is not { } armed) return;
        var scheduled = _durationScheduler.Schedule(
            armed, () => OnDurationLimit(generation, armed));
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

    private void OnDurationLimit(long generation, TimeSpan limit)
    {
        lock (_durationGate)
        {
            if (_disposed || generation != _durationGeneration) return;
        }
        try { _dispatcher.Post(() => _ = RunDurationLimitAsync(generation, limit)); }
        catch { /* A failed UI dispatch must not stop or leak a background callback. */ }
    }

    private async Task RunDurationLimitAsync(long generation, TimeSpan limit)
    {
        await _operation.WaitAsync();
        try
        {
            lock (_durationGate)
            {
                if (_disposed || generation != _durationGeneration) return;
            }
            var decision = Decide(DictationEvent.DurationLimitReached, toggleHeld: false);
            if (!decision.Has(DictationAction.StopRecording))
            {
                DisarmDurationLimit();
                return;
            }
            // Stop, never Cancel: macOS auto-stops AND transcribes what was recorded.
            // The core's own ShowError(RecordingDurationLimit) carries the old fixed "20-minute"
            // sentence; the limit-aware warning below replaces it, so only one toast shows.
            if (_recording.IsActive)
                RaiseDurationLimitReached(new(limit));
            else if (decision.Error is { } error && error != DictationError.RecordingDurationLimit)
                RaiseFailure(ErrorFor(error));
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

    private void OnCaptureLost(object? sender, PlatformError error)
    {
        try { _dispatcher.Post(() => _ = StopAfterCaptureLossAsync(error)); }
        catch { /* As for the duration limit. */ }
    }

    /// <summary>Says why, and transcribes what was recorded: waiting for the user to press Stop would
    /// lose every word said meanwhile.</summary>
    private async Task StopAfterCaptureLossAsync(PlatformError error)
    {
        // The start may still be finishing; it holds the operation.
        await RunGuardedAsync(async token =>
        {
            if (_session is null || !_recording.IsActive || _recording.IsProcessing) return;
            RaiseFailure(error);
            await StopCoreAsync(token);
        }, CancellationToken.None);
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
        DisarmSessionCancel();
        DisarmDurationLimit();
        _started = false;
        _shortcuts.ShortcutPressed -= OnShortcutPressed;
        _shortcuts.ShortcutReleased -= OnShortcutReleased;
        _pushToTalk.Pressed -= OnPushToTalkPressed;
        _pushToTalk.Released -= OnPushToTalkReleased;
        _pushToTalk.Interfered -= OnPushToTalkInterfered;
        _recording.CaptureLost -= OnCaptureLost;
        _shortcuts.Clear();
        _pushToTalk.Reset();
        _textInjection.EndSession();
        // An event callback may still be awaiting the recording operation. Do
        // not dispose the semaphore while that callback can legally release it.
        OperationFailed = null;
        DurationLimitReached = null;
        ChangeModeRequested = null;
    }
}
