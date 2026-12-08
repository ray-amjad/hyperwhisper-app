using System;
using uniffi.hyperwhisper_core;

namespace HyperWhisper.SharedCore;

/// <summary>
/// Which app's reconnect numbers a live session runs under. The core keeps one
/// preset per app because the three copies it replaced disagreed; see
/// <c>shared-conformance/live-reconnect-vectors.json</c>.
/// </summary>
public enum PortableLiveReconnectPreset
{
    /// <summary>One attempt per drop after 1 s, 3 rapid drops, reset after 60 s up.</summary>
    MacOS,

    /// <summary>3 attempts per drop at 500 ms × attempt, 5 transcript-less reconnects.</summary>
    Windows,

    /// <summary>2 reconnects per session at 250 ms × attempt.</summary>
    SharedDotnet,
}

/// <summary>What a websocket close code means. Mirrors the core's <c>HwLiveCloseVerdict</c>.</summary>
public enum PortableLiveCloseVerdict
{
    /// <summary>An ordinary drop: a fresh socket may work.</summary>
    Transient,

    /// <summary>4001: the balance ran out mid-session.</summary>
    CreditsExhausted,

    /// <summary>4002: the session reached its maximum duration.</summary>
    MaxDuration,

    /// <summary>A protocol-level fatal code (1002, 1003, 1007, 1008, 1009, 1011).</summary>
    Terminal,
}

/// <summary>Why a live session ends instead of reconnecting. Mirrors <c>HwLiveGiveUp</c>.</summary>
public enum PortableLiveGiveUpReason
{
    CreditsExhausted,
    MaxDuration,
    TerminalClose,
    UpgradeRefused,
    RetriesExhausted,
    NoTranscript,
    ReconnectFailed,
}

/// <summary>The kind of <see cref="PortableLiveReconnectAction"/>.</summary>
public enum PortableLiveReconnectActionKind
{
    /// <summary>Wait <see cref="PortableLiveReconnectAction.DelayMs"/>, then open a fresh socket.</summary>
    Reconnect,

    /// <summary>End the session and report <see cref="PortableLiveReconnectAction.Reason"/>.</summary>
    Fail,

    /// <summary>End without a report: the app is stopping, or already reported the failure.</summary>
    Quiet,
}

/// <summary>What to do after a drop or a failed attempt. Mirrors <c>HwLiveReconnectAction</c>.</summary>
public readonly record struct PortableLiveReconnectAction(
    PortableLiveReconnectActionKind Kind,
    uint Attempt = 0,
    uint DelayMs = 0,
    PortableLiveGiveUpReason? Reason = null,
    ushort? CloseCode = null,
    PortableLiveUpgradeRefusal? Refusal = null)
{
    /// <summary>The conformance-vector spelling: <c>reconnect 1 500</c>, <c>fail noTranscript</c>, <c>quiet</c>.</summary>
    public string Describe() => Kind switch
    {
        PortableLiveReconnectActionKind.Reconnect => $"reconnect {Attempt} {DelayMs}",
        PortableLiveReconnectActionKind.Quiet => "quiet",
        _ => Reason switch
        {
            PortableLiveGiveUpReason.TerminalClose => $"fail terminalClose {CloseCode}",
            PortableLiveGiveUpReason.UpgradeRefused => Refusal == PortableLiveUpgradeRefusal.InsufficientCredits
                ? "fail upgradeRefused insufficientCredits"
                : "fail upgradeRefused unauthorized",
            { } reason => "fail " + char.ToLowerInvariant(reason.ToString()[0]) + reason.ToString()[1..],
            null => "fail",
        },
    };
}

/// <summary>The numbers behind a preset. Mirrors <c>HwLiveReconnectPolicy</c>.</summary>
public sealed record PortableLiveReconnectPolicy(
    uint MaxAttempts,
    bool FreshBudgetPerDrop,
    ulong? StableResetMs,
    bool RetryFailedAttempt,
    uint BackoffBaseMs,
    bool LinearBackoff,
    uint? MaxReconnectsWithoutTranscript);

/// <summary>
/// The reconnect state of one live session, owned by the shared core
/// (<c>hw_net::live::LiveReconnect</c>). The caller keeps the socket and the
/// timer, passes a monotonic time in milliseconds, and acts on the returned
/// <see cref="PortableLiveReconnectAction"/>. Thread-safe; dispose when done.
/// </summary>
public sealed class PortableLiveReconnect : IDisposable
{
    private readonly HwLiveReconnect _inner;

    public PortableLiveReconnect(PortableLiveReconnectPreset preset)
    {
        _inner = new HwLiveReconnect(SharedCoreBridge.LiveReconnectPolicyFor(preset));
    }

    /// <summary>Attempts counted against the current budget.</summary>
    public uint Attempts => _inner.Attempts();

    /// <summary>Successful reconnects since the last transcript frame.</summary>
    public uint ReconnectsWithoutTranscript => _inner.ReconnectsWithoutTranscript();

    /// <summary>Start over for a new session.</summary>
    public void Reset() => _inner.Reset();

    /// <summary>A socket opened at <paramref name="nowMs"/>: the first one, or a reconnect that landed.</summary>
    public void OnConnected(long nowMs) => _inner.OnConnected(ToMs(nowMs));

    /// <summary>A transcript frame arrived (any, even empty).</summary>
    public void OnTranscript() => _inner.OnTranscript();

    /// <summary>The app is ending the session itself; every later drop is quiet.</summary>
    public void OnStop() => _inner.OnStop();

    /// <summary>
    /// The socket dropped. <paramref name="closeCode"/> is the peer's close code,
    /// <paramref name="upgradeStatus"/> the HTTP status that came back instead of
    /// a 101, and <paramref name="ending"/> whether the app already decided the
    /// session is over.
    /// </summary>
    public PortableLiveReconnectAction OnDrop(long nowMs, int? closeCode, int? upgradeStatus, bool ending) =>
        SharedCoreBridge.ToPortable(_inner.OnDrop(ToMs(nowMs), ToCode(closeCode), ToCode(upgradeStatus), ending));

    /// <summary>The attempt the last reconnect action asked for failed.</summary>
    public PortableLiveReconnectAction OnAttemptFailed(int? upgradeStatus, bool ending) =>
        SharedCoreBridge.ToPortable(_inner.OnAttemptFailed(ToCode(upgradeStatus), ending));

    public void Dispose() => _inner.Dispose();

    private static ulong ToMs(long nowMs) => nowMs < 0 ? 0UL : (ulong)nowMs;

    private static ushort? ToCode(int? value) =>
        value is >= ushort.MinValue and <= ushort.MaxValue ? (ushort)value.Value : null;
}

public static partial class SharedCoreBridge
{
    /// <summary>What a websocket close code means for a live session.</summary>
    public static PortableLiveCloseVerdict LiveCloseVerdict(int closeCode)
    {
        if (closeCode is < ushort.MinValue or > ushort.MaxValue)
            return PortableLiveCloseVerdict.Transient;

        return HyperwhisperCoreMethods.LiveCloseVerdict((ushort)closeCode) switch
        {
            HwLiveCloseVerdict.CreditsExhausted => PortableLiveCloseVerdict.CreditsExhausted,
            HwLiveCloseVerdict.MaxDuration => PortableLiveCloseVerdict.MaxDuration,
            HwLiveCloseVerdict.Terminal => PortableLiveCloseVerdict.Terminal,
            _ => PortableLiveCloseVerdict.Transient,
        };
    }

    /// <summary>The numbers behind a reconnect preset.</summary>
    public static PortableLiveReconnectPolicy LiveReconnectPolicy(PortableLiveReconnectPreset preset)
    {
        var p = LiveReconnectPolicyFor(preset);
        return new PortableLiveReconnectPolicy(
            p.maxAttempts,
            p.freshBudgetPerDrop,
            p.stableResetMs,
            p.retryFailedAttempt,
            p.backoffBaseMs,
            p.backoff == HwLiveBackoff.Linear,
            p.maxReconnectsWithoutTranscript);
    }

    internal static HwLiveReconnectPolicy LiveReconnectPolicyFor(PortableLiveReconnectPreset preset) => preset switch
    {
        PortableLiveReconnectPreset.MacOS => HyperwhisperCoreMethods.LiveReconnectPolicyMacos(),
        PortableLiveReconnectPreset.Windows => HyperwhisperCoreMethods.LiveReconnectPolicyWindows(),
        _ => HyperwhisperCoreMethods.LiveReconnectPolicySharedDotnet(),
    };

    internal static PortableLiveReconnectAction ToPortable(HwLiveReconnectAction action) => action switch
    {
        HwLiveReconnectAction.Reconnect r => new PortableLiveReconnectAction(
            PortableLiveReconnectActionKind.Reconnect, r.attempt, r.delayMs),
        HwLiveReconnectAction.Fail f => f.reason switch
        {
            HwLiveGiveUp.TerminalClose t => new PortableLiveReconnectAction(
                PortableLiveReconnectActionKind.Fail, Reason: PortableLiveGiveUpReason.TerminalClose, CloseCode: t.code),
            HwLiveGiveUp.UpgradeRefused u => new PortableLiveReconnectAction(
                PortableLiveReconnectActionKind.Fail,
                Reason: PortableLiveGiveUpReason.UpgradeRefused,
                Refusal: u.refusal == HwLiveUpgradeRefusal.InsufficientCredits
                    ? PortableLiveUpgradeRefusal.InsufficientCredits
                    : PortableLiveUpgradeRefusal.Unauthorized),
            HwLiveGiveUp.CreditsExhausted => Fail(PortableLiveGiveUpReason.CreditsExhausted),
            HwLiveGiveUp.MaxDuration => Fail(PortableLiveGiveUpReason.MaxDuration),
            HwLiveGiveUp.NoTranscript => Fail(PortableLiveGiveUpReason.NoTranscript),
            HwLiveGiveUp.ReconnectFailed => Fail(PortableLiveGiveUpReason.ReconnectFailed),
            _ => Fail(PortableLiveGiveUpReason.RetriesExhausted),
        },
        _ => new PortableLiveReconnectAction(PortableLiveReconnectActionKind.Quiet),
    };

    private static PortableLiveReconnectAction Fail(PortableLiveGiveUpReason reason) =>
        new(PortableLiveReconnectActionKind.Fail, Reason: reason);
}
