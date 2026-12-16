using System.Collections.Frozen;
using System.Text;
using HyperWhisper.Platform.Abstractions;

namespace HyperWhisper.Linux.Platform.Injection;

public sealed record LinuxTextInjectionCapabilities(bool ClipboardAvailable, string ClipboardBackend,
    bool UInputAvailable, bool PreservesAllClipboardFormats, bool SecureFieldGuardAvailable,
    bool CapturedTargetFocusAvailable,
    ClipboardHistoryPrivacyCapability ClipboardHistoryPrivacy = ClipboardHistoryPrivacyCapability.Unsupported);

internal sealed record ClipboardSnapshot(IReadOnlyDictionary<string, byte[]> Formats);
internal sealed record CapturedTarget(string OpaqueId);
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
    PlatformResult Paste();
}

public sealed class LinuxTextInjectionService : ITextInjectionService
{
    private readonly object _gate = new();
    private readonly ILinuxClipboardBackend _clipboard;
    private readonly IUInputPasteBackend _uinput;
    private readonly ISecureFieldGuard _secureFieldGuard;
    private readonly ICapturedTargetService _targets;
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
    private CapturedTarget? _capturedTarget;
    private CancellationTokenSource? _restoreCancellation;
    private int _clipboardHistoryPrivacyPolicy;
    private bool _disposed;

    public LinuxTextInjectionService() : this(new CommandClipboardBackend(), new UInputPasteBackend(),
        new AtSpiSecureFieldGuard(), CreateTargetService()) { }

    private static ICapturedTargetService CreateTargetService() =>
        string.Equals(Environment.GetEnvironmentVariable("XDG_SESSION_TYPE"), "wayland", StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"))
            ? new AtSpiCapturedTargetService() : new X11CapturedTargetService();

    internal LinuxTextInjectionService(ILinuxClipboardBackend clipboard, IUInputPasteBackend uinput,
        ISecureFieldGuard secureFieldGuard, ICapturedTargetService targets)
    {
        _clipboard = clipboard ?? throw new ArgumentNullException(nameof(clipboard));
        _uinput = uinput ?? throw new ArgumentNullException(nameof(uinput));
        _secureFieldGuard = secureFieldGuard ?? throw new ArgumentNullException(nameof(secureFieldGuard));
        _targets = targets ?? throw new ArgumentNullException(nameof(targets));
    }

    /// <summary>Milliseconds on a monotonic clock. A seam so a test can move time past the restore delay.</summary>
    internal Func<long> TickCountMs { get; set; } = static () => Environment.TickCount64;

    public bool IsCapturedTargetAvailable => _capturedTarget is not null && !_disposed;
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
    public void CaptureTarget()
    {
        if (_disposed) return;
        var result = _targets.Capture();
        _capturedTarget = result.IsSuccess ? result.Value : null;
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
        _capturedTarget = null;
        lock (_gate) _sessionOpen = false;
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
        var target = _capturedTarget;
        if (target is null)
        {
            if ((await TrySetTextAsync(text, cancellationToken).ConfigureAwait(false)).IsFailure)
                return TextInjectionOutcome.Failed;
            MarkTranscriptWritten(text);
            return TextInjectionOutcome.CopiedToClipboard;
        }

        var focus = await TryFocusAsync(target, cancellationToken).ConfigureAwait(false);
        if (focus == TargetFocusState.Ready
            && await TrySecureStateAsync(cancellationToken).ConfigureAwait(false) == SecureFieldState.Secure)
            return TextInjectionOutcome.SecureFieldSkipped;

        var copied = await TrySetTextAsync(text, cancellationToken).ConfigureAwait(false);
        if (copied.IsFailure) return TextInjectionOutcome.Failed;
        MarkTranscriptWritten(text);
        if (focus != TargetFocusState.Ready) return TextInjectionOutcome.CopiedToClipboard;
        if (await TryFocusAsync(target, cancellationToken).ConfigureAwait(false) != TargetFocusState.Ready)
            return TextInjectionOutcome.CopiedToClipboard;
        try
        {
            var result = await Task.Run(_uinput.Paste, cancellationToken).ConfigureAwait(false);
            return result.IsSuccess ? TextInjectionOutcome.Pasted : TextInjectionOutcome.CopiedToClipboard;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch { return TextInjectionOutcome.CopiedToClipboard; }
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

    private async ValueTask<PlatformResult> TrySetTextAsync(string text, CancellationToken token)
    {
        try
        {
            var policy = (ClipboardHistoryPrivacyPolicy)Volatile.Read(ref _clipboardHistoryPrivacyPolicy);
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
    private async ValueTask<SecureFieldState> TrySecureStateAsync(CancellationToken token)
    {
        try { return await _secureFieldGuard.GetFocusedFieldStateAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch { return SecureFieldState.Unknown; }
    }
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelPendingClipboardRestore();
        lock (_gate) { _snapshot = null; _scheduledTranscript = null; _unscheduledTranscript = null; _emptyClipboardTranscript = null; _sessionOpen = false; }
        _capturedTarget = null;
        if (_clipboard is IDisposable disposable) disposable.Dispose();
        try { _uinput.Dispose(); } catch { }
        GC.SuppressFinalize(this);
    }
}
