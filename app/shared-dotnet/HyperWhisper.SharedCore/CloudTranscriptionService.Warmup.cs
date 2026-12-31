namespace HyperWhisper.SharedCore;

/// <summary>Opens the connection to HyperWhisper Cloud before the recording is sent.</summary>
public sealed partial class CloudTranscriptionService
{
    /// <summary>As on macOS and Windows (HyperWhisperCloudProvider.warmupMinInterval).</summary>
    public static readonly TimeSpan WarmUpInterval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan WarmUpTimeout = TimeSpan.FromSeconds(5);

    private readonly object _warmUpLock = new();
    private DateTimeOffset? _warmedAt;

    /// <summary>The clock behind <see cref="WarmUpInterval"/>. Tests move it.</summary>
    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>
    /// HEAD /warmup over the client the upload uses, so the upload finds an open connection. It sends
    /// no key and no content. Once a minute is enough, unless <paramref name="force"/>; a failed one
    /// does not count. Never throws. True when the server answered.
    /// </summary>
    public async Task<bool> WarmUpAsync(string baseUrl, bool force = false, CancellationToken cancellationToken = default)
    {
        lock (_warmUpLock)
        {
            var now = Clock.GetUtcNow();
            if (_disposed || !force && now - _warmedAt < WarmUpInterval) return false;
            _warmedAt = now;
        }
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(WarmUpTimeout);
            using var request = new HttpRequestMessage(HttpMethod.Head, baseUrl.TrimEnd('/') + "/warmup");
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            return true;
        }
        catch (Exception)
        {
            lock (_warmUpLock) _warmedAt = null;
            return false;
        }
    }
}
