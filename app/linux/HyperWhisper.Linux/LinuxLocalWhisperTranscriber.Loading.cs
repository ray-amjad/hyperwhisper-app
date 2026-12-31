using HyperWhisper.LocalInference;
using HyperWhisper.ModelManagement;
using HyperWhisper.PortableApplication.Transcription;

namespace HyperWhisper.Linux;

/// <summary>When the Whisper model is read into memory: for a dictation, or before the first one.</summary>
internal sealed partial class LinuxLocalWhisperTranscriber
{
    private const string LoadActivityModelId = "whisper";
    private long _lastUsed;

    /// <summary>
    /// Loads the model of a mode before its first dictation, as macOS does at launch and on a mode
    /// change (TranscriptionModelManager.preload). A dictation that comes meanwhile waits for this
    /// load instead of starting its own. False when there is nothing to load, it
    /// does not fit into the free memory, or it failed.
    /// </summary>
    public async Task<bool> PrewarmAsync(string? modelId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (TryResolveModelPath(modelId).Path is not { } modelPath || !LinuxMemory.HasRoomFor(modelPath)) return false;
        var preference = _preferences.Resolve();
        if (preference.Unavailable) return false;
        try { await _loadGate.WaitAsync(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { return false; }
        try
        {
            if (_disposed) return false;
            if (await EnsureLoadedAsync(modelPath, preference, cancellationToken).ConfigureAwait(false) is not null) return false;
            _lastUsed = TimeProvider.System.GetTimestamp();
            return true;
        }
        finally { _loadGate.Release(); }
    }

    /// <summary>
    /// Frees the model when no dictation uses it and none has for <paramref name="minimumIdle"/>.
    /// The next dictation loads it again. True when memory was given back.
    /// </summary>
    public async Task<bool> UnloadIfIdleAsync(TimeSpan minimumIdle)
    {
        if (_disposed || !_loadGate.Wait(0)) return false;
        try
        {
            if (_loadedOptions is null || TimeProvider.System.GetElapsedTime(_lastUsed) < minimumIdle) return false;
            _loadedOptions = null;
            await _service.UnloadAsync().ConfigureAwait(false);
            return true;
        }
        finally { _loadGate.Release(); }
    }

    /// <summary>Under <see cref="_loadGate"/>. Null when the model is ready.</summary>
    private async Task<PortableTranscriptionResult?> EnsureLoadedAsync(
        string modelPath, LinuxWhisperRuntimePreference preference, CancellationToken cancellationToken)
    {
        // Verified: Whisper.net reads the file only when it is first used. Without this a damaged
        // model would load "fine" and fail the dictation, and a prewarm would read nothing.
        var loadOptions = new LocalWhisperLoadOptions(
            modelPath, preference.Backend, preference.GpuDevice, preference.AllowCpuFallback, VerifyModelOnLoad: true);
        if (_loadedOptions == loadOptions) return null;
        if (LocalModelLoadGuard.NeverCameBack(modelPath))
        {
            // The app closed while it read this file, and would again. The library now offers a new download.
            LocalModelHealth.MarkBroken(modelPath);
            return PortableTranscriptionResult.Failed(
                PortableTranscriptionErrorCode.BackendUnavailable,
                "The Whisper model could not be loaded by the selected runtime.",
                preference.DisplayName);
        }
        var token = LocalModelLoadActivity.Shared.Begin(LoadActivityModelId);
        try
        {
            _loadedOptions = null;
            using var note = LocalModelLoadGuard.Enter(modelPath);
            var loaded = await _service.LoadAsync(loadOptions, cancellationToken).ConfigureAwait(false);
            if (loaded.Failure?.Code == LocalWhisperErrorCode.ModelLoadFailed
                && preference is { AllowCpuFallback: true, Backend: not LocalWhisperBackend.Cpu })
                // A graphics card without room for the model fails like a damaged file. The
                // processor tells them apart, and it is the fallback the user allowed.
                loaded = await _service.LoadAsync(loadOptions with { Backend = LocalWhisperBackend.Cpu }, cancellationToken).ConfigureAwait(false);
            if (!loaded.IsSuccess)
            {
                if (loaded.Failure!.Code == LocalWhisperErrorCode.ModelLoadFailed
                    && (preference.AllowCpuFallback || preference.Backend == LocalWhisperBackend.Cpu)
                    && LinuxMemory.HasRoomFor(modelPath))
                    LocalModelHealth.MarkBroken(modelPath);
                return MapFailure(loaded, preference.DisplayName);
            }
            LocalModelHealth.ClearBroken(modelPath);
            // Once per load, like the head's other stderr notices; backend names only (#1002).
            if (preference.Notice is not null)
                try { Console.Error.WriteLine($"HyperWhisper whisper: CUDA requested but hyperwhisper-cuda is not installed; using {preference.Backend}."); } catch { }
            if (!preference.AllowCpuFallback
                && preference.Backend != LocalWhisperBackend.Cpu
                && !RuntimeMatches(preference.Backend, loaded.Runtime))
            {
                return PortableTranscriptionResult.Failed(
                    PortableTranscriptionErrorCode.BackendUnavailable,
                    "The selected Whisper GPU runtime was not activated and CPU fallback is disabled.",
                    preference.DisplayName);
            }
            _loadedOptions = loadOptions;
            return null;
        }
        finally { LocalModelLoadActivity.Shared.End(token); }
    }
}
