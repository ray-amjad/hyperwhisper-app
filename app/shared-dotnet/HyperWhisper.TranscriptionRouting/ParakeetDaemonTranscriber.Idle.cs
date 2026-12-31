namespace HyperWhisper.TranscriptionRouting;

public sealed partial class ParakeetDaemonTranscriber
{
    private long _lastUsed;

    /// <summary>
    /// Stops the daemon, and with it the model in memory, when no dictation uses it and none has for
    /// <paramref name="minimumIdle"/>. The next dictation starts it again. True when it was stopped.
    /// </summary>
    public async Task<bool> UnloadIfIdleAsync(TimeSpan minimumIdle)
    {
        if (_disposed || !_gate.Wait(0)) return false;
        try
        {
            if (_process is null || TimeProvider.System.GetElapsedTime(_lastUsed) < minimumIdle) return false;
            await StopDaemonAsync(CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        finally { _gate.Release(); }
    }
}
