using System.Text.Json;
using uniffi.hyperwhisper_core;

namespace HyperWhisper.SharedCore;

/// <summary>
/// One cloud transcription attempt sequence, decided by the shared core
/// (<c>hw_net::attempt</c>, Rust-unification piece 11). The caller sends the
/// request, reports what came back, and does what the returned action says:
/// accept the response, run the recovery hook if asked then sleep and retry,
/// or give up with the core's failure. The core owns the retry policy, the
/// backoff budget, the jitter cap and the transport/timeout caps; the caller
/// keeps the HTTP client, the sleep, cancellation and the provider error parse.
/// </summary>
/// <remarks>
/// Both .NET heads drive it: Windows' <c>RustRetry.PerformAsync</c> and
/// shared-dotnet's <c>CloudTranscriptionService.SendWithRetryAsync</c>. macOS
/// drives the same functions from <c>RustRetry.swift</c>. The contract is
/// <c>shared-conformance/cloud-attempt-vectors.json</c>.
/// </remarks>
internal sealed class CloudAttemptSequence
{
    private readonly HwCloudAttemptPolicy _policy;
    private HwCloudAttemptState _state = HyperwhisperCoreMethods.CloudAttemptInitialState();

    /// <param name="budgetMs">Total backoff the sequence may sleep; null = the core's
    /// interactive default (30 s), 0 = unbounded.</param>
    /// <param name="maxTimeoutFailures">Per-attempt timeouts before giving up; null =
    /// the core's interactive default (2), 0 = no cap.</param>
    public CloudAttemptSequence(ulong? budgetMs = null, uint? maxTimeoutFailures = null)
    {
        var policy = HyperwhisperCoreMethods.CloudAttemptDefaultPolicy();
        if (budgetMs.HasValue) policy = policy with { @budgetMs = budgetMs.Value };
        if (maxTimeoutFailures.HasValue) policy = policy with { @maxTimeoutFailures = maxTimeoutFailures.Value };
        _policy = policy;
    }

    public HwCloudAttemptPolicy Policy => _policy;

    /// <summary>Attempts reported so far.</summary>
    public uint Attempt => _state.@attempt;

    /// <summary>Backoff admitted so far, in ms.</summary>
    public ulong SleptMs => _state.@sleptMs;

    /// <summary>An HTTP response came back. <paramref name="retryAfterSecs"/> is the
    /// parsed integer <c>Retry-After</c> header, if any.</summary>
    public HwCloudAttemptAction OnResponse(ushort status, string body, int? retryAfterSecs, double jitterUnit) =>
        Step(new HwCloudAttemptOutcome.Response(status, body, retryAfterSecs), jitterUnit);

    /// <summary>No HTTP response.</summary>
    public HwCloudAttemptAction OnTransportFailure(HwCloudTransportFailure failure, double jitterUnit) =>
        Step(new HwCloudAttemptOutcome.Transport(failure), jitterUnit);

    private HwCloudAttemptAction Step(HwCloudAttemptOutcome outcome, double jitterUnit)
    {
        var step = HyperwhisperCoreMethods.CloudAttemptNext(_policy, _state, outcome, jitterUnit);
        _state = step.@state;
        return step.@action;
    }
}

public static partial class SharedCoreBridge
{
    /// <summary>The core's interactive cap on connection-level transport failures (4).</summary>
    public static int CloudAttemptMaxConnectionFailures =>
        (int)HyperwhisperCoreMethods.CloudAttemptDefaultPolicy().@maxConnectionFailures;

    /// <summary>The core's interactive cap on per-attempt timeouts (2).</summary>
    public static int CloudAttemptMaxTimeoutFailures =>
        (int)HyperwhisperCoreMethods.CloudAttemptDefaultPolicy().@maxTimeoutFailures;

    /// <summary>
    /// The sleep admitted for a core delay: 0–30 % jitter
    /// (<paramref name="jitterUnit"/> in 0..1), then capped at what is left of
    /// the budget. <paramref name="budgetMs"/> 0 = no cap.
    /// </summary>
    public static ulong CloudAttemptAdmittedSleepMs(ulong coreDelayMs, ulong sleptMs, ulong budgetMs, double jitterUnit) =>
        HyperwhisperCoreMethods.CloudAttemptAdmittedSleepMs(coreDelayMs, sleptMs, budgetMs, jitterUnit);

    /// <summary>
    /// Replay <c>cloud-attempt-vectors.json</c> through the binding and return
    /// every mismatch (empty = all pass). Shared by the Linux bridge tests and
    /// the Windows smoke tests so both heads check the same thing.
    /// </summary>
    internal static IReadOnlyList<string> ReplayCloudAttemptVectors(string json)
    {
        var mismatches = new List<string>();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var defaults = HyperwhisperCoreMethods.CloudAttemptDefaultPolicy();
        var pinned = root.GetProperty("defaultPolicy");
        if (pinned.GetProperty("budgetMs").GetUInt64() != defaults.@budgetMs
            || pinned.GetProperty("maxConnectionFailures").GetUInt32() != defaults.@maxConnectionFailures
            || pinned.GetProperty("maxTimeoutFailures").GetUInt32() != defaults.@maxTimeoutFailures)
            mismatches.Add("defaultPolicy differs from cloud_attempt_default_policy()");

        var cases = root.GetProperty("cases");
        if (cases.GetArrayLength() < 10) mismatches.Add("cloud-attempt-vectors.json looks truncated");
        foreach (var c in cases.EnumerateArray())
        {
            var name = c.GetProperty("name").GetString();
            var policy = c.TryGetProperty("policy", out var p) && p.ValueKind == JsonValueKind.Object
                ? new HwCloudAttemptPolicy(
                    p.GetProperty("budgetMs").GetUInt64(),
                    p.GetProperty("maxConnectionFailures").GetUInt32(),
                    p.GetProperty("maxTimeoutFailures").GetUInt32())
                : defaults;
            var jitter = c.TryGetProperty("jitterUnit", out var j) ? j.GetDouble() : 0.0;
            var state = HyperwhisperCoreMethods.CloudAttemptInitialState();
            var index = 0;
            foreach (var step in c.GetProperty("steps").EnumerateArray())
            {
                var result = HyperwhisperCoreMethods.CloudAttemptNext(policy, state, ReadOutcome(step.GetProperty("outcome")), jitter);
                state = result.@state;
                var expected = step.GetProperty("expected");
                var wantAction = expected.GetProperty("action").GetRawText();
                var gotAction = ActionJson(result.@action);
                if (!JsonEquals(wantAction, gotAction))
                    mismatches.Add($"{name} step {index}: action {gotAction}, vectors say {wantAction}");
                var wantState = expected.GetProperty("state").GetRawText();
                var gotState = StateJson(result.@state);
                if (!JsonEquals(wantState, gotState))
                    mismatches.Add($"{name} step {index}: state {gotState}, vectors say {wantState}");
                index++;
            }
        }
        return mismatches;
    }

    private static HwCloudAttemptOutcome ReadOutcome(JsonElement o) => o.GetProperty("kind").GetString() switch
    {
        "response" => new HwCloudAttemptOutcome.Response(
            o.GetProperty("status").GetUInt16(),
            o.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "",
            o.TryGetProperty("retryAfterSecs", out var ra) && ra.ValueKind == JsonValueKind.Number ? ra.GetInt64() : null),
        "connection" => new HwCloudAttemptOutcome.Transport(HwCloudTransportFailure.Connection),
        "timeout" => new HwCloudAttemptOutcome.Transport(HwCloudTransportFailure.Timeout),
        "localFile" => new HwCloudAttemptOutcome.Transport(HwCloudTransportFailure.LocalFile),
        var other => throw new InvalidOperationException($"unknown outcome kind '{other}'"),
    };

    private static string ActionJson(HwCloudAttemptAction action) => action switch
    {
        HwCloudAttemptAction.Accept => JsonSerializer.Serialize(new { kind = "accept" }),
        HwCloudAttemptAction.Retry r => JsonSerializer.Serialize(new { kind = "retry", delayMs = r.@delayMs, runRecoveryHook = r.@runRecoveryHook }),
        HwCloudAttemptAction.GiveUp g => JsonSerializer.Serialize(new
        {
            kind = "giveUp",
            reason = g.@reason switch
            {
                HwCloudGiveUpReason.Policy => "policy",
                HwCloudGiveUpReason.Budget => "budget",
                HwCloudGiveUpReason.ConnectionCap => "connectionCap",
                HwCloudGiveUpReason.TimeoutCap => "timeoutCap",
                _ => "localFile",
            },
            failure = g.@failure switch
            {
                HwCloudAttemptFailure.Http h => (object)new { kind = "http", status = h.@status, retryAfterSecs = h.@retryAfterSecs },
                HwCloudAttemptFailure.Network n => new { kind = "network", timedOut = n.@timedOut, failures = n.@failures },
                _ => new { kind = "audioFileUnreadable" },
            },
        }),
        _ => "{}",
    };

    private static string StateJson(HwCloudAttemptState s) => JsonSerializer.Serialize(new
    {
        attempt = s.@attempt,
        sleptMs = s.@sleptMs,
        connectionFailures = s.@connectionFailures,
        timeoutFailures = s.@timeoutFailures,
        recoveryRequested = s.@recoveryRequested,
    });

    /// <summary>Order-insensitive JSON object comparison.</summary>
    private static bool JsonEquals(string a, string b)
    {
        using var da = JsonDocument.Parse(a);
        using var db = JsonDocument.Parse(b);
        return JsonElement.DeepEquals(da.RootElement, db.RootElement);
    }
}
