using System.Collections.Frozen;
using System.Text;
using HyperWhisper.Platform.Abstractions;

namespace HyperWhisper.Linux.Platform.Injection;

public sealed record LinuxTextInjectionCapabilities(bool ClipboardAvailable, string ClipboardBackend,
    bool UInputAvailable, bool PreservesAllClipboardFormats, bool SecureFieldGuardAvailable,
    bool CapturedTargetFocusAvailable,
    ClipboardHistoryPrivacyCapability ClipboardHistoryPrivacy = ClipboardHistoryPrivacyCapability.Unsupported);

internal sealed record ClipboardSnapshot(IReadOnlyDictionary<string, byte[]> Formats);
internal sealed record CapturedTarget(string OpaqueId)
{
    /// <summary>What is known of the app, for the few apps that need their own way to paste.</summary>
    public PasteTargetApp App { get; init; } = PasteTargetApp.Unknown;
}
internal enum SecureFieldState { NotSecure, Secure, Unknown }
internal enum TargetFocusState { Ready, Lost, Changed, Unavailable }

internal interface ILinuxClipboardBackend
{
    LinuxTextInjectionCapabilities GetCapabilities();
    ValueTask<PlatformResult<ClipboardSnapshot?>> CaptureAsync(CancellationToken cancellationToken);
    ValueTask<PlatformResult> RestoreAsync(ClipboardSnapshot snapshot, CancellationToken cancellationToken);
    ValueTask<PlatformResult> SetTextAsync(string text, ClipboardHistoryPrivacyPolicy privacyPolicy,
        CancellationToken cancellationToken);
}
internal interface ISecureFieldGuard
{
    bool IsAvailable { get; }
    ValueTask<SecureFieldState> GetFocusedFieldStateAsync(CancellationToken cancellationToken);
    /// <summary>The whole answer about the focused element. A guard that knows only the password state gives that.</summary>
    async ValueTask<AtSpiFocusInfo?> GetFocusedFieldAsync(CancellationToken cancellationToken) =>
        new(string.Empty, await GetFocusedFieldStateAsync(cancellationToken).ConfigureAwait(false));
}
internal interface ICapturedTargetService
{
    bool CanRestoreFocus { get; }
    PlatformResult<CapturedTarget?> Capture();
    ValueTask<TargetFocusState> ValidateAndFocusAsync(CapturedTarget target, CancellationToken cancellationToken);
}
internal interface IUInputPasteBackend : IDisposable
{
    bool IsAvailable { get; }
    /// <summary>Starts creating the session's virtual keyboard without blocking the caller.</summary>
    void Prepare();
    /// <summary>Ends the session's hold on the virtual keyboard; it is destroyed shortly after.</summary>
    void Release();
    PlatformResult Paste(PasteShortcut shortcut = PasteShortcut.ControlV);
}

public sealed class LinuxTextInjectionService : ITextInjectionService
{
    private readonly object _gate = new();
    private readonly ILinuxClipboardBackend _clipboard;
    private readonly IUInputPasteBackend _uinput;
    private readonly ISecureFieldGuard _secureFieldGuard;
    private readonly ICapturedTargetService _targets;
    // Wayland: the focused window as its desktop names it. Apps with no accessibility tree have only this.
    private readonly IDesktopWindowSource? _windows;
    private ClipboardSnapshot? _snapshot;
    // #1514: the UTF-8 bytes of the last transcript this service wrote, once a restore of
    // _snapshot was scheduled for it. It means "this transcript is on the clipboard and the
    // user's content is due back". While the clipboard still holds exactly this transcript,
    // StartSession keeps _snapshot instead of capturing the transcript. Guarded by _gate.
    // #1590: a restore skips (and drops _snapshot) when the clipboard reads back as something
    // other than the transcript in this field or _unscheduledTranscript. An unreadable clipboard
    // restores as before (see ClipboardChangedSinceOwnWriteAsync).
    private byte[]? _scheduledTranscript;
    // The last transcript written with no restore scheduled for it yet. ScheduleClipboardRestore
    // moves it to _scheduledTranscript; a session that starts while it is still set treats that
    // transcript as left on the clipboard on purpose (restore off) and snapshots it afresh.
    private byte[]? _unscheduledTranscript;
    // #2269 (the Linux twin of #1584): the transcript written over an EMPTY clipboard (no
    // snapshot; a failed capture leaves none either) that had a restore scheduled, and when that restore delay ends, in TickCountMs
    // ms. With nothing to restore the transcript stays on the clipboard, but until the delay ends
    // it is still the app's own text: a session started in that window keeps "nothing to
    // restore" instead of snapshotting it. After the delay it is the clipboard's content. Guarded by _gate.
    private byte[]? _emptyClipboardTranscript;
    private long _emptyClipboardRestoreEndsAt;
    // Bumped by every StartSession. A restore records it with the snapshot it restores and clears
    // state only while it is unchanged: a chained session keeps the SAME snapshot object, so a
    // reference check cannot tell its snapshot from the one an in-flight restore read. Guarded by _gate.
    private long _sessionGeneration;
    // #1590: a dictation session is open (StartSession to EndSession). Only a CopyToClipboardAsync
    // inside one is the dictation's copy-only delivery; outside one it is a Copy button press, the
    // user's own copy. Guarded by _gate.
    private bool _sessionOpen;
    // The target capture of the current session, and the generation it belongs to. On Wayland the
    // AT-SPI walk runs in the background so it never delays the recording start; the paste awaits
    // it. Every CaptureTarget, EndSession and Dispose bumps _captureGeneration, so a capture still
    // in flight from an earlier session is never read by a later one. Guarded by _gate.
    private TargetCapture? _capture;
    private long _captureGeneration;
    // Wayland only, off by default: paste into whatever is focused when AT-SPI saw no focused
    // element at all. Never used when AT-SPI did see one (see InjectWaylandAsync).
    private int _pasteWithoutFocusCheck;
    // Set when this session pasted at least once without any focus check, so diagnostics can log it
    // apart from a verified paste. Cleared by StartSession.
    private int _pastedWithoutFocusCheck;
    // This session pasted into a remote desktop, whose other side may read the clipboard later: no restore.
    private bool _keepTranscriptOnClipboard;
    private CancellationTokenSource? _restoreCancellation;
    private int _clipboardHistoryPrivacyPolicy;
    private bool _disposed;

    public LinuxTextInjectionService() : this(new CommandClipboardBackend(), new UInputPasteBackend(),
        new AtSpiSecureFieldGuard(), CreateTargetService(), IsWaylandSession() ? DesktopWindowSources.ForSession() : null) { }

    private static ICapturedTargetService CreateTargetService() =>
        IsWaylandSession() ? new AtSpiCapturedTargetService() : new X11CapturedTargetService();

    private static bool IsWaylandSession() =>
        string.Equals(Environment.GetEnvironmentVariable("XDG_SESSION_TYPE"), "wayland", StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));

    internal LinuxTextInjectionService(ILinuxClipboardBackend clipboard, IUInputPasteBackend uinput,
        ISecureFieldGuard secureFieldGuard, ICapturedTargetService targets, IDesktopWindowSource? windows = null)
    {
        _windows = windows;
        _clipboard = clipboard ?? throw new ArgumentNullException(nameof(clipboard));
        _uinput = uinput ?? throw new ArgumentNullException(nameof(uinput));
        _secureFieldGuard = secureFieldGuard ?? throw new ArgumentNullException(nameof(secureFieldGuard));
        _targets = targets ?? throw new ArgumentNullException(nameof(targets));
    }

    /// <summary>Milliseconds on a monotonic clock. A seam so a test can move time past the restore delay.</summary>
    internal Func<long> TickCountMs { get; set; } = static () => Environment.TickCount64;

    /// <summary>The longest a paste waits for a background capture still in flight before it treats the capture as failed.</summary>
    internal TimeSpan CaptureWaitLimit { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// A Wayland capture walk that takes longer than this counts as nothing captured: the walk reads
    /// live focus while it runs, so a slow one may latch onto a field focused after the hotkey.
    /// </summary>
    internal TimeSpan CaptureStaleLimit { get; set; } = TimeSpan.FromMilliseconds(1500);

    /// <summary>
    /// Asks the app's own windows to give up the keyboard focus just before a Wayland paste. True when one of
    /// them may have held it (#3349), so the focus now has to come back to the user's window. Null: none can.
    /// </summary>
    public Func<ValueTask<bool>>? ReleaseOwnFocus { get; set; }

    /// <summary>How long a paste waits for a focused field after ReleaseOwnFocus gave the focus up.</summary>
    internal TimeSpan FocusReturnLimit { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>How long a window that was asked to come back may take, as macOS waits for a late app.</summary>
    internal TimeSpan ActivationLimit { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>The extra time a remote desktop gets to pass the clipboard on before the paste, as on macOS.</summary>
    internal TimeSpan RemoteClipboardDelay { get; set; } = TimeSpan.FromMilliseconds(150);

    public bool IsCapturedTargetAvailable
    {
        get
        {
            TargetCapture? capture;
            lock (_gate) capture = _capture;
            return !_disposed && capture?.Target is { IsCompletedSuccessfully: true, Result: not null };
        }
    }

    /// <summary>
    /// Whether this session checks the target with AT-SPI (Wayland), the only path the
    /// "paste without a focus check" setting applies to. X11 keeps its own xprop/wmctrl check.
    /// </summary>
    public bool SupportsPasteWithoutFocusCheck => _targets is IAtSpiTargetService;

    /// <summary>
    /// Wayland opt-in: when AT-SPI reports no focused element (none exposed, AT-SPI unavailable, or
    /// the capture failed), paste into whatever has focus instead of copying only. A target AT-SPI
    /// did capture that is now changed or lost still copies only, and a password field still skips.
    /// </summary>
    public void SetPasteWithoutFocusCheck(bool enabled) =>
        Interlocked.Exchange(ref _pasteWithoutFocusCheck, enabled ? 1 : 0);

    /// <summary>Whether this session pasted at least once with no focus check (the Wayland opt-in).</summary>
    public bool PastedWithoutFocusCheck => Volatile.Read(ref _pastedWithoutFocusCheck) != 0;

    public ClipboardHistoryPrivacyCapability ClipboardHistoryPrivacyCapability =>
        _clipboard.GetCapabilities().ClipboardHistoryPrivacy;
    public void SetClipboardHistoryPrivacyPolicy(ClipboardHistoryPrivacyPolicy policy)
    {
        if (!Enum.IsDefined(policy)) throw new ArgumentOutOfRangeException(nameof(policy));
        Interlocked.Exchange(ref _clipboardHistoryPrivacyPolicy, (int)policy);
    }
    public LinuxTextInjectionCapabilities GetCapabilities()
    {
        var clipboard = _clipboard.GetCapabilities();
        return clipboard with { UInputAvailable = _uinput.IsAvailable,
            SecureFieldGuardAvailable = _secureFieldGuard.IsAvailable,
            CapturedTargetFocusAvailable = _targets.CanRestoreFocus };
    }
    /// <summary>
    /// Records the target focused at the hotkey. On Wayland the AT-SPI walk spawns python3 and takes
    /// tens of ms to over a second on a large accessibility tree, so the walk is launched here (at the
    /// same moment the synchronous capture started it) and this returns without waiting for its
    /// answer; InjectTranscriptAsync awaits it. The one-time availability probe runs at app start, never here. The
    /// overlay never takes focus (ShowActivated and Focusable are false, the X11 input hint is 0),
    /// so the walk still sees the window that was focused when the hotkey was pressed. X11 capture
    /// is one xprop call and stays synchronous, as before.
    /// </summary>
    public void CaptureTarget()
    {
        if (_disposed) return;
        var cancellation = new CancellationTokenSource();
        long generation;
        TargetCapture? previous;
        lock (_gate)
        {
            generation = ++_captureGeneration;
            previous = _capture;
            _capture = null;
        }
        previous?.Cancel();
        Task<CapturedTarget?> target;
        var window = Task.FromResult<DesktopWindow?>(null);
        if (_targets is IAtSpiTargetService atSpi)
        {
            target = CaptureAtSpiAsync(atSpi, cancellation.Token);
            if (_windows is not null) window = CaptureWindowAsync(_windows, cancellation.Token);
        }
        else
        {
            CapturedTarget? captured;
            try
            {
                var result = _targets.Capture();
                captured = result.IsSuccess ? result.Value : null;
            }
            catch { captured = null; }
            target = Task.FromResult(captured);
        }
        var capture = new TargetCapture(generation, target, window, cancellation);
        lock (_gate)
        {
            if (_captureGeneration == generation && !_disposed)
            {
                _capture = capture;
                return;
            }
        }
        capture.Cancel();
    }
    /// <summary>
    /// Cancels a pending restore and snapshots the clipboard for this session.
    /// CHAINED DICTATIONS (#1514, the Linux twin of #1496): when the last transcript this service
    /// wrote had a restore scheduled, and the clipboard still holds exactly that transcript, the
    /// clipboard is the app's, not the user's. Capturing it would make this session's restore
    /// write the old transcript back and lose the user's clipboard, so the earlier snapshot is
    /// kept. Linux has no clipboard change counter, so "nothing wrote since" is read from the
    /// content: a user copy (other text, or other formats such as text/html) differs and is
    /// snapshotted afresh, as before.
    /// </summary>
    public void StartSession()
    {
        if (_disposed) return;
        Interlocked.Exchange(ref _pastedWithoutFocusCheck, 0);
        // The compositor needs time to attach a new virtual keyboard before it can receive the
        // paste shortcut, so it is created now, off this thread, and kept for the session.
        try { _uinput.Prepare(); } catch { }
        // Before the cancel: a restore already inside RestoreAsync may still finish, and must not
        // clear the state this session is about to keep or replace.
        lock (_gate) _sessionGeneration++;
        CancelPendingClipboardRestore();
        PlatformResult<ClipboardSnapshot?>? result;
        try
        {
            result = Task.Run(async () => await _clipboard.CaptureAsync(CancellationToken.None).ConfigureAwait(false))
                .GetAwaiter().GetResult();
        }
        catch { result = null; }
        lock (_gate)
        {
            _sessionOpen = true;
            _keepTranscriptOnClipboard = false;
            _unscheduledTranscript = null;
            var emptyClipboardTranscript = _emptyClipboardTranscript;
            _emptyClipboardTranscript = null;
            if (_snapshot is not null && _scheduledTranscript is not null && result is { IsSuccess: true }
                && HoldsOnlyTranscript(result.Value, _scheduledTranscript))
                return;
            _scheduledTranscript = null;
            // #2269: the clipboard was empty before the last transcript, and its restore delay has
            // not ended, so there is still nothing of the user's to restore. The mark stands until
            // this session's own scheduled write replaces it, as with no write the chain mark does.
            if (emptyClipboardTranscript is not null && TickCountMs() < _emptyClipboardRestoreEndsAt
                && result is { IsSuccess: true } && HoldsOnlyTranscript(result.Value, emptyClipboardTranscript))
            {
                _snapshot = null;
                _emptyClipboardTranscript = emptyClipboardTranscript;
                return;
            }
            _snapshot = result is { IsSuccess: true } ? result.Value : null;
        }
    }
    public void EndSession()
    {
        TargetCapture? capture;
        lock (_gate)
        {
            _sessionOpen = false;
            _captureGeneration++;
            capture = _capture;
            _capture = null;
        }
        capture?.Cancel();
        try { _uinput.Release(); } catch { }
    }
    public void CancelPendingClipboardRestore()
    {
        CancellationTokenSource? value;
        lock (_gate) { value = _restoreCancellation; _restoreCancellation = null; }
        if (value is null) return;
        try { value.Cancel(); } catch { }
        value.Dispose();
    }
    public void ScheduleClipboardRestore(TimeSpan delay)
    {
        if (_disposed) return;
        lock (_gate)
        {
            if (_keepTranscriptOnClipboard) return;
            if (_snapshot is null)
            {
                // #2269: nothing to restore, so the transcript stays; it counts as the app's own
                // text until the delay would have ended. With no write this session, the earlier mark stands.
                if (_unscheduledTranscript is not null)
                {
                    _emptyClipboardTranscript = _unscheduledTranscript;
                    _emptyClipboardRestoreEndsAt = TickCountMs() + (long)Math.Max(0, delay.TotalMilliseconds);
                    _unscheduledTranscript = null;
                }
                return;
            }
        }
        CancelPendingClipboardRestore();
        var cancellation = new CancellationTokenSource();
        lock (_gate)
        {
            _restoreCancellation = cancellation;
            // The transcript this session wrote now has a restore due, so a session started
            // before it runs keeps the snapshot. With no write this session, the earlier mark stands.
            if (_unscheduledTranscript is not null)
            {
                _scheduledTranscript = _unscheduledTranscript;
                _unscheduledTranscript = null;
            }
        }
        _ = RestoreAfterDelayAsync(delay, cancellation);
    }
    /// <summary>
    /// Restores the snapshot now (cancel, start failure, stop error). Like the scheduled restore,
    /// it leaves a user copy made since the last transcript write alone (#1590); a skip is not a failure.
    /// </summary>
    public async ValueTask<PlatformResult> RestoreClipboardImmediatelyAsync(CancellationToken cancellationToken = default)
    {
        CancelPendingClipboardRestore();
        var (snapshot, expected, generation) = ReadSnapshot();
        if (snapshot is null) return PlatformResult.Success();
        if (await ClipboardChangedSinceOwnWriteAsync(expected, cancellationToken).ConfigureAwait(false))
        {
            ClearRestoredSnapshot(generation);
            return PlatformResult.Success();
        }
        var result = await TryRestoreAsync(snapshot, cancellationToken).ConfigureAwait(false);
        if (result.IsSuccess) ClearRestoredSnapshot(generation);
        return result;
    }
    /// <summary>
    /// Copies <paramref name="text"/>. Inside a dictation session this is the copy-only delivery
    /// (TranscriptionTextDelivery with auto-paste off), a transcript write a restore may replace.
    /// Outside one it is a Copy button (history, Local API, account key): the user's copy, so it is
    /// not marked, and a pending restore sees the clipboard changed and leaves it (#1590).
    /// </summary>
    public async ValueTask<PlatformResult> CopyToClipboardAsync(string text, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (_disposed) return PlatformResult.Failure("injection_disposed", "The text injection service is disposed.");
        bool sessionOpen;
        lock (_gate) sessionOpen = _sessionOpen;
        var result = await TrySetTextAsync(text, cancellationToken).ConfigureAwait(false);
        if (result.IsSuccess && sessionOpen) MarkTranscriptWritten(text);
        return result;
    }
    public async ValueTask<TextInjectionOutcome> InjectTranscriptAsync(string text, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (_disposed) return TextInjectionOutcome.Failed;
        TargetCapture? capture;
        lock (_gate) capture = _capture;
        var target = capture is null ? null : await AwaitCaptureAsync(capture.Target, cancellationToken).ConfigureAwait(false);
        var window = capture is null ? null : await AwaitCaptureAsync(capture.Window, cancellationToken).ConfigureAwait(false);
        // A session that ended (or a new one that started) while this waited owns the target now.
        bool current;
        lock (_gate) current = capture is not null && _captureGeneration == capture.Generation;
        if (!current) (target, window) = (null, null);
        if (_targets is IAtSpiTargetService atSpi)
            return await InjectWaylandAsync(atSpi, text, target, window, current, cancellationToken).ConfigureAwait(false);
        if (target is null) return await CopyOnlyAsync(text, cancellationToken).ConfigureAwait(false);

        var focus = await TryFocusAsync(target, cancellationToken).ConfigureAwait(false);
        var field = focus == TargetFocusState.Ready
            ? await TryFocusedFieldAsync(cancellationToken).ConfigureAwait(false) : null;
        if (field?.SecureState == SecureFieldState.Secure) return TextInjectionOutcome.SecureFieldSkipped;

        var plan = PastePlan.For(target.App, field);
        if (!await WriteTranscriptAsync(text, plan, cancellationToken).ConfigureAwait(false)) return TextInjectionOutcome.Failed;
        if (focus != TargetFocusState.Ready || !plan.Pastes) return TextInjectionOutcome.CopiedToClipboard;
        if (await TryFocusAsync(target, cancellationToken).ConfigureAwait(false) != TargetFocusState.Ready)
            return TextInjectionOutcome.CopiedToClipboard;
        return await TryPasteAsync(plan, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The Wayland delivery. Two things can name the target: the focused element (AT-SPI) and the focused
    /// window (the desktop). A window that is known decides alone, as the X11 window and the macOS app do:
    /// it is brought back when the user switched away, and an app with no accessibility tree still gets
    /// its paste. Without it the element decides: one walk answers both the focus check and the
    /// secure-field check, and one more runs right before the paste, because the write takes time.
    /// With neither this copies only, unless the user opted in to pasting without a focus check: then one
    /// walk still runs, and any focused node it finds keeps the safe outcome.
    /// </summary>
    private async ValueTask<TextInjectionOutcome> InjectWaylandAsync(IAtSpiTargetService atSpi, string text,
        CapturedTarget? target, DesktopWindow? window, bool sessionCaptured, CancellationToken cancellationToken)
    {
        if (target is null && window is null)
            return await InjectUnverifiedAsync(atSpi, text, sessionCaptured, cancellationToken).ConfigureAwait(false);

        var released = await TryReleaseOwnFocusAsync(cancellationToken).ConfigureAwait(false);
        if (window is not null && !await BringBackAsync(window, released, cancellationToken).ConfigureAwait(false))
            return await CopyOnlyAsync(text, cancellationToken).ConfigureAwait(false);

        var focused = await QueryFocusedAsync(atSpi, released && target is not null, cancellationToken).ConfigureAwait(false);
        if (window is not null && focused is { WindowIsActive: false } && focused.ProcessId != window.ProcessId
            && (target is null || AtSpiCapturedTargetService.Classify(target, focused) != TargetFocusState.Ready))
            focused = null; // Left over from an app in the background: it says nothing about this window.
        var ready = window is not null || AtSpiCapturedTargetService.Classify(target!, focused) == TargetFocusState.Ready;
        if (ready && focused?.SecureState == SecureFieldState.Secure) return TextInjectionOutcome.SecureFieldSkipped;

        var plan = PastePlan.For((window?.App ?? PasteTargetApp.Unknown).And(target?.App), focused);
        if (!await WriteTranscriptAsync(text, plan, cancellationToken).ConfigureAwait(false)) return TextInjectionOutcome.Failed;
        if (!ready || !plan.Pastes) return TextInjectionOutcome.CopiedToClipboard;
        var still = window is not null
            ? await IsActiveAsync(window, cancellationToken).ConfigureAwait(false)
            : AtSpiCapturedTargetService.Classify(target!,
                await TryQueryFocusedAsync(atSpi, cancellationToken).ConfigureAwait(false)) == TargetFocusState.Ready;
        return still ? await TryPasteAsync(plan, cancellationToken).ConfigureAwait(false) : TextInjectionOutcome.CopiedToClipboard;
    }

    private async ValueTask<TextInjectionOutcome> InjectUnverifiedAsync(IAtSpiTargetService atSpi, string text,
        bool sessionCaptured, CancellationToken cancellationToken)
    {
        if (!sessionCaptured || Volatile.Read(ref _pasteWithoutFocusCheck) == 0)
            return await CopyOnlyAsync(text, cancellationToken).ConfigureAwait(false);
        var released = await TryReleaseOwnFocusAsync(cancellationToken).ConfigureAwait(false);
        var now = await QueryFocusedAsync(atSpi, released, cancellationToken).ConfigureAwait(false);
        if (now?.SecureState == SecureFieldState.Secure) return TextInjectionOutcome.SecureFieldSkipped;
        if (now is not null) return await CopyOnlyAsync(text, cancellationToken).ConfigureAwait(false);
        var plan = PastePlan.For(PasteTargetApp.Unknown, null);
        if (!await WriteTranscriptAsync(text, plan, cancellationToken).ConfigureAwait(false)) return TextInjectionOutcome.Failed;
        var unverified = await TryPasteAsync(plan, cancellationToken).ConfigureAwait(false);
        if (unverified == TextInjectionOutcome.Pasted) Interlocked.Exchange(ref _pastedWithoutFocusCheck, 1);
        return unverified;
    }

    /// <summary>How this text goes into this target.</summary>
    private sealed record PastePlan(bool Pastes, PasteShortcut Shortcut, bool RemoteDesktop)
    {
        public static PastePlan For(PasteTargetApp app, AtSpiFocusInfo? field) => new(
            field?.TakesNoText != true && !PasteTargetRules.HasNoPasteShortcut(app),
            PasteTargetRules.IsTerminal(app, field?.Kind ?? FocusedFieldKind.Unknown)
                ? PasteShortcut.ControlShiftV : PasteShortcut.ControlV,
            PasteTargetRules.IsRemoteDesktop(app));
    }

    /// <summary>
    /// Puts the transcript on the clipboard for a paste. A remote desktop gets it without the private mark,
    /// which it may refuse to pass on, and gets a moment to pass it on.
    /// </summary>
    private async ValueTask<bool> WriteTranscriptAsync(string text, PastePlan plan, CancellationToken token)
    {
        if ((await TrySetTextAsync(text, token, plan.RemoteDesktop).ConfigureAwait(false)).IsFailure) return false;
        MarkTranscriptWritten(text);
        if (!plan.RemoteDesktop) return true;
        lock (_gate) _keepTranscriptOnClipboard = true;
        await Task.Delay(RemoteClipboardDelay, token).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// True when the window has the focus. When another one has it, the desktop is asked to bring this one
    /// back. When our own window just gave the focus up, the desktop is given time to hand it back first.
    /// </summary>
    private async ValueTask<bool> BringBackAsync(DesktopWindow window, bool released, CancellationToken token)
    {
        if (await WaitForWindowAsync(window, released ? FocusReturnLimit : TimeSpan.Zero, token).ConfigureAwait(false)) return true;
        try { if (!await _windows!.ActivateAsync(window, token).ConfigureAwait(false)) return false; }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch { return false; }
        return await WaitForWindowAsync(window, ActivationLimit, token).ConfigureAwait(false);
    }

    private async ValueTask<bool> WaitForWindowAsync(DesktopWindow window, TimeSpan limit, CancellationToken token)
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            if (await IsActiveAsync(window, token).ConfigureAwait(false)) return true;
            if (waited.Elapsed >= limit) return false;
            await Task.Delay(WindowPoll, token).ConfigureAwait(false);
        }
    }

    private async ValueTask<bool> IsActiveAsync(DesktopWindow window, CancellationToken token)
    {
        try
        {
            return await _windows!.GetActiveAsync(token).ConfigureAwait(false) is { } now
                && now.Id == window.Id && now.ProcessId == window.ProcessId;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch { return false; }
    }

    private static readonly TimeSpan WindowPoll = TimeSpan.FromMilliseconds(25);

    private async ValueTask<bool> TryReleaseOwnFocusAsync(CancellationToken token)
    {
        try { return ReleaseOwnFocus is { } release && await release().AsTask().WaitAsync(FocusReturnLimit, token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch { return false; }
    }

    /// <summary>
    /// The first focus walk of a paste. When one of the app's own windows gave up the focus for it, the
    /// compositor hands the focus back and the app under it reports that a moment later, so this asks again
    /// until a node is focused. It only waits: which node may be pasted into is still the caller's check.
    /// </summary>
    private async ValueTask<AtSpiFocusInfo?> QueryFocusedAsync(IAtSpiTargetService atSpi, bool released, CancellationToken token)
    {
        if (!released) return await TryQueryFocusedAsync(atSpi, token).ConfigureAwait(false);
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            await Task.Delay(FocusReturnPoll, token).ConfigureAwait(false);
            var focused = await TryQueryFocusedAsync(atSpi, token).ConfigureAwait(false);
            if (focused is not null || waited.Elapsed >= FocusReturnLimit) return focused;
        }
    }

    private static readonly TimeSpan FocusReturnPoll = TimeSpan.FromMilliseconds(100);

    private async ValueTask<TextInjectionOutcome> CopyOnlyAsync(string text, CancellationToken cancellationToken)
    {
        if ((await TrySetTextAsync(text, cancellationToken).ConfigureAwait(false)).IsFailure)
            return TextInjectionOutcome.Failed;
        MarkTranscriptWritten(text);
        return TextInjectionOutcome.CopiedToClipboard;
    }

    private async ValueTask<TextInjectionOutcome> TryPasteAsync(PastePlan plan, CancellationToken cancellationToken)
    {
        try
        {
            var result = await Task.Run(() => _uinput.Paste(plan.Shortcut), cancellationToken).ConfigureAwait(false);
            return result.IsSuccess ? TextInjectionOutcome.Pasted : TextInjectionOutcome.CopiedToClipboard;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch { return TextInjectionOutcome.CopiedToClipboard; }
    }

    /// <summary>
    /// The Wayland capture. The walk is launched here, on the caller's thread, before CaptureTarget
    /// returns (python3 starts before the first await), so it starts at the hotkey exactly as the
    /// synchronous capture did; only its result is awaited later. A walk that answers more than
    /// CaptureStaleLimit after it started may have found a field focused well after the hotkey, so
    /// it counts as no target.
    /// </summary>
    private async Task<CapturedTarget?> CaptureAtSpiAsync(IAtSpiTargetService atSpi, CancellationToken token)
    {
        var started = TickCountMs();
        var focused = await atSpi.QueryFocusedAsync(token).ConfigureAwait(false);
        if (focused is null || TickCountMs() - started > (long)CaptureStaleLimit.TotalMilliseconds) return null;
        return new CapturedTarget(focused.Identity)
        {
            App = PasteTargetApp.Of(focused.AppName, ProcessNames.Read(focused.ProcessId)),
        };
    }

    /// <summary>
    /// The session's captured target, waiting up to CaptureWaitLimit for a background capture still
    /// in flight. A capture that failed, threw or ran past the limit counts as no target.
    /// </summary>
    private async ValueTask<T?> AwaitCaptureAsync<T>(Task<T?> capture, CancellationToken token) where T : class
    {
        try { return await capture.WaitAsync(CaptureWaitLimit, token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch { return null; }
    }

    /// <summary>The window focused at the hotkey, with the same limit as the element: a late answer may name a later one.</summary>
    private async Task<DesktopWindow?> CaptureWindowAsync(IDesktopWindowSource windows, CancellationToken token)
    {
        var started = TickCountMs();
        var active = await windows.GetActiveAsync(token).ConfigureAwait(false);
        return TickCountMs() - started > (long)CaptureStaleLimit.TotalMilliseconds ? null : active;
    }

    private sealed class TargetCapture(long generation, Task<CapturedTarget?> target, Task<DesktopWindow?> window,
        CancellationTokenSource cancellation)
    {
        public long Generation { get; } = generation;
        public Task<CapturedTarget?> Target { get; } = target;
        public Task<DesktopWindow?> Window { get; } = window;
        // Stops the python3 walk of a capture no session will read. The source is not disposed:
        // the walk may still be registering on its token.
        public void Cancel()
        {
            try { cancellation.Cancel(); } catch { }
        }
    }

    private async Task RestoreAfterDelayAsync(TimeSpan delay, CancellationTokenSource cancellation)
    {
        try
        {
            await Task.Delay(delay < TimeSpan.Zero ? TimeSpan.Zero : delay, cancellation.Token);
            var (snapshot, expected, generation) = ReadSnapshot();
            if (snapshot is null) return;
            // #1590: a copy made inside the restore window is the user's clipboard now.
            if (await ClipboardChangedSinceOwnWriteAsync(expected, cancellation.Token).ConfigureAwait(false))
                ClearRestoredSnapshot(generation);
            else if ((await TryRestoreAsync(snapshot, cancellation.Token).ConfigureAwait(false)).IsSuccess)
                ClearRestoredSnapshot(generation);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch { }
        finally
        {
            lock (_gate) { if (ReferenceEquals(_restoreCancellation, cancellation)) _restoreCancellation = null; }
            cancellation.Dispose();
        }
    }
    /// <summary>
    /// Records that the clipboard now holds a transcript this service wrote. It drops the armed
    /// marks (#2269: the empty-clipboard one too): only a restore scheduled for this write (ScheduleClipboardRestore) arms one again, so
    /// a transcript left with no restore (restore off) is the clipboard's content next session.
    /// </summary>
    private void MarkTranscriptWritten(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        lock (_gate)
        {
            _scheduledTranscript = null;
            _emptyClipboardTranscript = null;
            _unscheduledTranscript = bytes;
        }
    }

    /// <summary>
    /// The snapshot, the transcript a restore may write over (#1590: the last one this service
    /// wrote since the snapshot, or the previous one a chained session kept it for; null when
    /// nothing was written since), and the session generation, read together.
    /// </summary>
    private (ClipboardSnapshot? Snapshot, byte[]? Expected, long Generation) ReadSnapshot()
    {
        lock (_gate) return (_snapshot, _unscheduledTranscript ?? _scheduledTranscript, _sessionGeneration);
    }

    /// <summary>
    /// Whether the clipboard no longer holds what a restore would replace (#1590, the Linux twin
    /// of #1583): with no transcript written since the snapshot, any readable content is the
    /// user's or newer; otherwise anything but exactly that transcript (other text, other formats,
    /// an empty clipboard) was written by someone else. Linux has no change counter, so this
    /// reads the content. A capture failure that proves the content is not a transcript write
    /// (ChangedCaptureFailures) counts as changed. Any other read failure (no helper, the helper
    /// failed, an incomplete capture, an exception) is unknown: false, and the restore runs as before.
    /// </summary>
    private async ValueTask<bool> ClipboardChangedSinceOwnWriteAsync(byte[]? expected, CancellationToken token)
    {
        PlatformResult<ClipboardSnapshot?> current;
        try { current = await _clipboard.CaptureAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch { return false; }
        if (current.IsFailure) return current.Error?.Code is { } code && ChangedCaptureFailures.Contains(code);
        return expected is null || !HoldsOnlyTranscript(current.Value, expected);
    }

    /// <summary>
    /// CommandClipboardBackend.CaptureAsync failures a transcript write cannot cause: larger than
    /// any transcript (too_large) or more than 64 targets (invalid). clipboard_capture_incomplete
    /// is not here: the backend returns it for any failed read of one target, a transient helper
    /// failure included, so it cannot tell an undeliverable target from a busy X server.
    /// </summary>
    private static readonly FrozenSet<string> ChangedCaptureFailures = new[]
    {
        "clipboard_snapshot_too_large", "clipboard_snapshot_invalid",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>Test seam (#1590): whether a snapshot is still held, i.e. a restore decision is pending.</summary>
    internal bool HoldsSnapshot { get { lock (_gate) return _snapshot is not null; } }

    /// <summary>The user's content is back on the clipboard: no snapshot or mark is current.</summary>
    private void ClearRestoredSnapshot(long generation)
    {
        lock (_gate)
        {
            // A session that started meanwhile owns the state now, even when it kept the very
            // snapshot this restore wrote (a chain): it schedules its own restore of it.
            if (_sessionGeneration != generation) return;
            _snapshot = null;
            _scheduledTranscript = null;
            _unscheduledTranscript = null;
        }
    }

    // The UTF-8 plain-text targets this service's transcript writes publish (CommandClipboardBackend
    // and the native owner), compared byte for byte; the legacy X11 aliases may be re-encoded by the
    // owner, so they are allowed without a byte check; the privacy hint is ours too.
    private static readonly string[] Utf8TextFormats = ["text/plain;charset=utf-8", "text/plain", "UTF8_STRING"];
    private static readonly string[] LegacyTextFormats = ["STRING", "TEXT", "COMPOUND_TEXT"];
    private const string PrivacyHintFormat = "x-kde-passwordManagerHint";

    /// <summary>
    /// Whether <paramref name="captured"/> is exactly a transcript write of <paramref name="transcript"/>:
    /// at least one UTF-8 text target equal to it, every UTF-8 text target equal to it, and no
    /// format a transcript write does not publish. Anything else (another text, an HTML or image
    /// copy, an empty clipboard) is someone else's content.
    /// </summary>
    internal static bool HoldsOnlyTranscript(ClipboardSnapshot? captured, byte[] transcript)
    {
        if (captured is null || captured.Formats.Count == 0) return false;
        var matched = false;
        foreach (var (format, value) in captured.Formats)
        {
            if (Utf8TextFormats.Contains(format, StringComparer.OrdinalIgnoreCase))
            {
                if (!value.AsSpan().SequenceEqual(transcript)) return false;
                matched = true;
            }
            else if (!LegacyTextFormats.Contains(format, StringComparer.Ordinal)
                && !string.Equals(format, PrivacyHintFormat, StringComparison.Ordinal))
                return false;
        }
        return matched;
    }

    private async ValueTask<PlatformResult> TrySetTextAsync(string text, CancellationToken token, bool visible = false)
    {
        try
        {
            var policy = visible ? ClipboardHistoryPrivacyPolicy.Disabled : (ClipboardHistoryPrivacyPolicy)Volatile.Read(ref _clipboardHistoryPrivacyPolicy);
            return await _clipboard.SetTextAsync(text, policy, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch { return PlatformResult.Failure("clipboard_failed", "The clipboard operation failed."); }
    }
    private async ValueTask<PlatformResult> TryRestoreAsync(ClipboardSnapshot snapshot, CancellationToken token)
    {
        try { return await _clipboard.RestoreAsync(snapshot, token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch { return PlatformResult.Failure("clipboard_restore_failed", "The clipboard could not be restored."); }
    }
    private async ValueTask<TargetFocusState> TryFocusAsync(CapturedTarget target, CancellationToken token)
    {
        try { return await _targets.ValidateAndFocusAsync(target, token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch { return TargetFocusState.Unavailable; }
    }
    private static async ValueTask<AtSpiFocusInfo?> TryQueryFocusedAsync(IAtSpiTargetService atSpi, CancellationToken token)
    {
        try { return await atSpi.QueryFocusedAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch { return null; }
    }
    private async ValueTask<AtSpiFocusInfo?> TryFocusedFieldAsync(CancellationToken token)
    {
        try { return await _secureFieldGuard.GetFocusedFieldAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch { return null; }
    }
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelPendingClipboardRestore();
        TargetCapture? capture;
        lock (_gate)
        {
            _snapshot = null; _scheduledTranscript = null; _unscheduledTranscript = null; _emptyClipboardTranscript = null; _sessionOpen = false;
            _captureGeneration++;
            capture = _capture;
            _capture = null;
        }
        capture?.Cancel();
        if (_clipboard is IDisposable disposable) disposable.Dispose();
        try { _uinput.Dispose(); } catch { }
        GC.SuppressFinalize(this);
    }
}
