// RUST RETRY WRAPPER (Wave 3 / Win-2; the decision moved into the core in
// Rust-unification piece 11)
//
// Every decision of a cloud attempt sequence is the core's (hw_net::attempt,
// through SharedCoreBridge.CloudAttempt's CloudAttemptSequence): retry or give
// up, the backoff (1s, 2s, 4s, ... honouring Retry-After clamped to 10s), the
// 8-attempt ceiling, the 30s backoff budget (issue #379), the 0-30% jitter
// capped at the remaining budget, the transport caps (4 connection-level
// failures, 2 per-attempt timeouts) and when to run the one-shot recovery hook.
// macOS RustRetry.swift and shared-dotnet CloudTranscriptionService drive the
// same state machine; shared-conformance/cloud-attempt-vectors.json pins it.
//
// This wrapper keeps the I/O: the HttpClient (resolved per attempt), the
// per-attempt timeout, cancellation, Retry-After header parsing, the sleep,
// the recovery hook's body and the provider's give-up error parse.
//
// sleptMs is BACKOFF ONLY - the time a failed request itself took is never
// charged to the budget, so a long upload still gets its retries.

using System.Net.Http;
using HyperWhisper.Models;
using HyperWhisper.SharedCore;
using uniffi.hyperwhisper_core;

namespace HyperWhisper.Services.Transcription;

internal static class RustRetry
{
    /// <summary>Max attempts that may end in a connection-level transport error
    /// (HttpRequestException) before failing terminally. The core's value.</summary>
    internal static int MaxTransportAttempts => SharedCoreBridge.CloudAttemptMaxConnectionFailures;

    /// <summary>Max attempts that may end in a per-attempt timeout before failing
    /// terminally. The core's value.</summary>
    internal static int MaxTimeoutAttempts => SharedCoreBridge.CloudAttemptMaxTimeoutFailures;

    /// <summary>
    /// Source-compatible overload for providers with a fixed <see cref="HttpClient"/>
    /// for the life of the service. Services that can swap their client mid-sequence
    /// (DNS-recovery rebuild) must use the <c>Func&lt;HttpClient&gt;</c> shape so each
    /// attempt resolves the CURRENT client instead of pinning the pre-rebuild one.
    /// </summary>
    internal static Task<HttpResponse> PerformAsync(
        HttpClient client,
        Func<HttpRequest> buildRequest,
        Func<HttpResponse, TranscriptionException> parseError,
        CancellationToken cancellationToken,
        Func<Exception, Task>? onTransportError = null,
        TimeSpan? perAttemptTimeout = null,
        ulong? budgetMs = null)
    {
        return PerformAsync(() => client, buildRequest, parseError, cancellationToken, onTransportError, perAttemptTimeout, budgetMs);
    }

    /// <summary>
    /// Drive <paramref name="buildRequest"/>'s output through the executor and the
    /// core's attempt state machine.
    /// <list type="bullet">
    /// <item>On a 2xx response, returns the captured <see cref="HttpResponse"/>.</item>
    /// <item>On anything else, reports the outcome to the core and sleeps and
    /// retries, or gives up, as it says.</item>
    /// <item>On caller cancellation, throws <see cref="OperationCanceledException"/>.</item>
    /// <item>On an HTTP give-up, throws the caller-mapped <see cref="TranscriptionException"/>
    /// from <paramref name="parseError"/>, its rate-limit retry-after filled in from
    /// the header; on a transport give-up, a <c>NetworkError</c>.</item>
    /// </list>
    /// <paramref name="onTransportError"/> runs at most once per call, when the core
    /// asks for it (the first transport retry), before the sleep.
    /// <paramref name="clientProvider"/> is resolved fresh on EVERY attempt.
    /// <paramref name="perAttemptTimeout"/>, when set, bounds each attempt; expiry is
    /// a timeout failure. <paramref name="budgetMs"/>: null = the core's interactive
    /// default (30s), 0 = unbounded.
    /// </summary>
    internal static async Task<HttpResponse> PerformAsync(
        Func<HttpClient> clientProvider,
        Func<HttpRequest> buildRequest,
        Func<HttpResponse, TranscriptionException> parseError,
        CancellationToken cancellationToken,
        Func<Exception, Task>? onTransportError = null,
        TimeSpan? perAttemptTimeout = null,
        ulong? budgetMs = null)
    {
        var sequence = new CloudAttemptSequence(budgetMs);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var request = buildRequest();

            // Per-attempt timeout: linked CTS created INSIDE the loop so each
            // attempt gets the full budget (backoff sleeps run on the caller
            // token and must not consume the next attempt's budget).
            using var attemptCts = perAttemptTimeout.HasValue
                ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
                : null;
            attemptCts?.CancelAfter(perAttemptTimeout!.Value);
            var attemptToken = attemptCts?.Token ?? cancellationToken;

            HttpResponse? response = null;
            Exception? transportError = null;
            int? retryAfter = null;
            HwCloudAttemptAction action;
            try
            {
                response = await RustHttpExecutor
                    .ExecuteAsync(request, clientProvider(), attemptToken)
                    .ConfigureAwait(false);
                var ok = response.@status is >= 200 and <= 299;
                retryAfter = ok ? null : ParseRetryAfterHeader(response);
                action = sequence.OnResponse(
                    response.@status,
                    ok ? string.Empty : System.Text.Encoding.UTF8.GetString(response.@body),
                    retryAfter,
                    Random.Shared.NextDouble());
            }
            // Ordering is load-bearing: genuine caller cancellation must be
            // tested against the CALLER token (the linked attempt token is also
            // cancelled when the per-attempt timeout fires) and never retried.
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
            {
                // No HTTP response. The caller token is NOT cancelled here
                // (filtered above), so any cancellation is the per-attempt timeout.
                transportError = ex;
                action = sequence.OnTransportFailure(
                    ex is OperationCanceledException ? HwCloudTransportFailure.Timeout : HwCloudTransportFailure.Connection,
                    Random.Shared.NextDouble());
            }

            switch (action)
            {
                case HwCloudAttemptAction.Accept:
                    return response!;

                case HwCloudAttemptAction.Retry retry:
                    if (transportError != null)
                    {
                        LoggingService.Warn(
                            $"RustRetry: transport failure on attempt {sequence.Attempt} - retrying in {retry.@delayMs}ms: {transportError.Message}");
                    }
                    if (retry.@runRecoveryHook && transportError != null && onTransportError != null)
                    {
                        await onTransportError(transportError).ConfigureAwait(false);
                    }
                    await SleepAsync(retry.@delayMs, cancellationToken).ConfigureAwait(false);
                    continue;

                case HwCloudAttemptAction.GiveUp giveUp:
                    LoggingService.Warn(
                        $"RustRetry: giving up after attempt {sequence.Attempt} ({giveUp.@reason}) - {sequence.SleptMs}ms of backoff slept of {sequence.Policy.@budgetMs}ms"
                        + (response != null ? $" (status {response.@status})" : string.Empty));
                    if (giveUp.@failure is HwCloudAttemptFailure.Network network)
                    {
                        throw new TranscriptionException(
                            TranscriptionErrorCode.NetworkError,
                            giveUp.@reason == HwCloudGiveUpReason.TimeoutCap
                                ? $"Request timed out after {network.@failures} attempts: {transportError?.Message}"
                                : transportError?.Message ?? "The network request failed.",
                            providerName: null,
                            innerException: transportError);
                    }
                    // The core's RateLimited carries no Retry-After (it doesn't
                    // read the header); enrich the give-up error with the value we
                    // parsed here so the "try again in N seconds" UI is preserved.
                    throw EnrichRateLimited(parseError(response!), retryAfter);

                default:
                    throw new InvalidOperationException($"Unknown attempt action {action}");
            }
        }
    }

    /// <summary>
    /// When <paramref name="error"/> is a RateLimited with no RetryAfterSeconds,
    /// fill in the <c>Retry-After</c> value parsed from the response header.
    /// Otherwise pass the error through unchanged.
    /// </summary>
    private static TranscriptionException EnrichRateLimited(TranscriptionException error, int? retryAfter)
    {
        if (retryAfter.HasValue
            && error.Code == TranscriptionErrorCode.RateLimited
            && !error.RetryAfterSeconds.HasValue)
        {
            return new TranscriptionException(
                error.Code,
                error.Message,
                error.ProviderName,
                error.HttpStatusCode,
                // Clamp to ≥0 so a negative Retry-After can't surface a
                // "try again in -1 seconds" message to the user.
                Math.Max(0, retryAfter.Value),
                error.InnerException,
                error.ProviderDiagnostics);
        }
        return error;
    }

    /// <summary>
    /// Parse the integer <c>Retry-After</c> header from a binding
    /// <see cref="HttpResponse"/> (case-insensitive). Mirrors macOS
    /// <c>parseRetryAfterHeader</c>.
    /// </summary>
    private static int? ParseRetryAfterHeader(HttpResponse response)
    {
        foreach (var header in response.@headers)
        {
            if (string.Equals(header.@name, "Retry-After", StringComparison.OrdinalIgnoreCase))
            {
                if (int.TryParse(header.@value.Trim(), out var seconds))
                {
                    return seconds;
                }
                return null;
            }
        }
        return null;
    }

    /// <summary>
    /// Adds 0-30% jitter and caps the actual admitted sleep at the declared
    /// remaining budget - the core's rule (<c>cloud_attempt_admitted_sleep_ms</c>).
    /// <paramref name="jitterUnit"/> is a pure test seam; null draws from
    /// <see cref="Random.Shared"/>.
    /// </summary>
    internal static ulong AdmittedSleepMs(
        ulong coreDelayMs,
        ulong sleptMs,
        ulong budgetMs,
        double? jitterUnit = null)
    {
        return SharedCoreBridge.CloudAttemptAdmittedSleepMs(
            coreDelayMs, sleptMs, budgetMs, jitterUnit ?? Random.Shared.NextDouble());
    }

    private static Task SleepAsync(ulong admittedDelayMs, CancellationToken cancellationToken)
    {
        return Task.Delay(TimeSpan.FromMilliseconds(admittedDelayMs), cancellationToken);
    }
}
