// CLOUD LICENSE RECOVERY
// Repairs a licence that HyperWhisper Cloud wrongly refuses, once per upload.
//
// The transcribe service keeps its own cached verdict per account key. When that
// verdict is stale, a key that is valid gets a 401/403, which the core rightly
// treats as terminal, so the dictation used to fail. On that refusal this asks
// the licence server about the key, makes the transcribe service re-read its
// verdict (/usage?force_refresh=true writes the entry /transcribe reads), and
// sends the audio exactly once more. macOS counterpart:
// HyperWhisperCloudProvider.performTranscribeRequestWithLicenseRecovery.
//
// It can only refuse, never grant: every step that fails rethrows the first
// refusal, and the second upload is judged by the server like any other.

using HyperWhisper.Models;

namespace HyperWhisper.Services;

/// <param name="CurrentIdentity">The identity a request should be sent with now.</param>
/// <param name="ProbeAsync">
/// True when the licence server confirms the key. This is a read-only probe, where
/// macOS runs a full validation: a full one would store the answer, and a 403 from
/// a proxy is stored as an Invalid licence for 24 hours (#2060). A network that
/// refuses the upload is likely to refuse the check too, so that would turn one
/// failed dictation into a day without Cloud.
/// </param>
/// <param name="RefreshServerAsync">True when the transcribe service now accepts the key.</param>
internal sealed record CloudLicenseRecovery(
    Func<(string Identifier, bool IsLicensed)> CurrentIdentity,
    Func<string, CancellationToken, Task<bool>> ProbeAsync,
    Func<string, CancellationToken, Task<bool>> RefreshServerAsync)
{
    public static readonly CloudLicenseRecovery Live = new(
        () => LicenseManager.Instance.GetTranscriptionIdentifier(),
        async (key, ct) => (await LicenseManager.Instance.ProbeLicenseAsync(key, ct).ConfigureAwait(false)).IsValid,
        (key, ct) => HyperWhisperCloudManager.Instance.RefreshServerLicenseCacheAsync(key, ct));

    /// <summary>
    /// Runs <paramref name="send"/> with <paramref name="licenseKey"/>, and once more
    /// with the re-resolved key if the server refused it and the licence proves valid.
    /// The caller has already checked that <paramref name="licenseKey"/> is a licence.
    /// </summary>
    public async Task<T> SendAsync<T>(string licenseKey, Func<string, Task<T>> send, CancellationToken cancellationToken)
    {
        try
        {
            return await send(licenseKey).ConfigureAwait(false);
        }
        catch (TranscriptionException refusal) when (refusal.Code == TranscriptionErrorCode.Unauthorized)
        {
            LoggingService.Warn($"Cloud licence recovery: upload refused (status={refusal.HttpStatusCode}), checking the licence");
            string? repairedKey = null;
            try { repairedKey = await RepairAsync(licenseKey, cancellationToken).ConfigureAwait(false); }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                LoggingService.Warn($"Cloud licence recovery: a step failed ({ex.GetType().Name}), keeping the refusal");
            }
            if (repairedKey == null)
                throw;

            LoggingService.Info($"Cloud licence recovery: licence confirmed, sending once more (key changed={repairedKey != licenseKey})");
            return await send(repairedKey).ConfigureAwait(false);
        }
    }

    /// <summary>The key to send again with, or null when the refusal stands.</summary>
    private async Task<string?> RepairAsync(string licenseKey, CancellationToken cancellationToken)
    {
        var confirmed = await ProbeAsync(licenseKey, cancellationToken).ConfigureAwait(false);
        // The probe reports a cancel as a failed check, so ask the token.
        cancellationToken.ThrowIfCancellationRequested();
        if (!confirmed)
        {
            LoggingService.Warn("Cloud licence recovery: the licence was not confirmed, keeping the refusal");
            return null;
        }

        var (currentKey, isLicensed) = CurrentIdentity();
        if (!isLicensed)
        {
            LoggingService.Warn("Cloud licence recovery: no active licence any more, keeping the refusal");
            return null;
        }

        var refreshed = await RefreshServerAsync(currentKey, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (!refreshed)
        {
            LoggingService.Warn("Cloud licence recovery: the Cloud service still refuses the licence, keeping the refusal");
            return null;
        }

        return currentKey;
    }
}
