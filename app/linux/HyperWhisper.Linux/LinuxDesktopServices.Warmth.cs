using HyperWhisper.Data.Entities;
using HyperWhisper.TranscriptionRouting;

namespace HyperWhisper.Linux;

/// <summary>Speech models and connections that are made ready early, and models that are freed.</summary>
internal sealed partial class LinuxDesktopServices
{
    /// <summary>Loads a mode's Whisper model before its first dictation.</summary>
    public Task<bool> PrewarmLocalWhisperAsync(Mode mode, CancellationToken cancellationToken) =>
        _localWhisper is LinuxLocalWhisperTranscriber whisper
            // The same pick a dictation makes (TranscriptionWorkflowRequest).
            ? whisper.PrewarmAsync(mode.ModelType ?? mode.Model, cancellationToken)
            : Task.FromResult(false);

    /// <summary>Opens the connection to HyperWhisper Cloud when this mode uses it.</summary>
    public Task<bool> WarmUpCloudAsync(Mode mode, bool force, CancellationToken cancellationToken) =>
        AudioTranscriber is ModeAwareTranscriptionRouter router
            ? router.WarmUpCloudAsync(mode, force, cancellationToken)
            : Task.FromResult(false);

    /// <summary>Frees the speech models nobody has used for <paramref name="minimumIdle"/>. How many there were.</summary>
    public async Task<int> UnloadIdleSpeechModelsAsync(TimeSpan minimumIdle)
    {
        var freed = 0;
        if (_localWhisper is LinuxLocalWhisperTranscriber whisper && await whisper.UnloadIfIdleAsync(minimumIdle)) freed++;
        if (_localParakeet is ParakeetDaemonTranscriber daemon && await daemon.UnloadIfIdleAsync(minimumIdle)) freed++;
        return freed;
    }
}
