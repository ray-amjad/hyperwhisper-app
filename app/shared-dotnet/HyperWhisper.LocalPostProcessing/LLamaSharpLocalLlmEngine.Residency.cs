namespace HyperWhisper.LocalPostProcessing;

/// <summary>When the weights come into memory before a request, and when they leave it.</summary>
public sealed partial class LLamaSharpLocalLlmEngine
{
    public async ValueTask<bool> PrewarmAsync(string modelPath, LocalLlmBackend backend, bool allowCpuFallback,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!File.Exists(modelPath) || !_runtimeAvailable(backend)) return false;
        try { await _gate.WaitAsync(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { return false; }
        try
        {
            if (_disposed || UsableBackend(ConfigureNativeBackendOnce(backend, allowCpuFallback), backend, allowCpuFallback)
                is not { } usable) return false;
            var request = new LocalLlmGenerationRequest(
                modelPath, usable, string.Empty, string.Empty, allowCpuFallback, Timeout.InfiniteTimeSpan, 1);
            return await EnsureModelLoadedAsync(request, cancellationToken).ConfigureAwait(false) is null;
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// What a request can run on once the process has loaded its one native build, which now happens
    /// when a mode is selected and so before somebody may change the setting. The same backend runs;
    /// the processor runs in every build; another card falls back to the processor when that is
    /// allowed. Null means the change needs a restart.
    /// </summary>
    public static LocalLlmBackend? UsableBackend(LocalLlmBackend loaded, LocalLlmBackend requested, bool allowCpuFallback) =>
        loaded == requested ? requested
        : requested == LocalLlmBackend.Cpu || allowCpuFallback ? LocalLlmBackend.Cpu
        : null;

    public ValueTask<bool> UnloadIfIdleAsync()
    {
        if (_disposed || !_gate.Wait(0)) return ValueTask.FromResult(false);
        try
        {
            var loaded = _weights is not null;
            Unload();
            return ValueTask.FromResult(loaded);
        }
        finally { _gate.Release(); }
    }
}
