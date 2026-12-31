using HyperWhisper.Data.Entities;
using HyperWhisper.SharedCore;

namespace HyperWhisper.TranscriptionRouting;

public sealed partial class ModeAwareTranscriptionRouter
{
    /// <summary>
    /// True when a recording in this mode goes to HyperWhisper Cloud's own server. Microsoft and
    /// Google speech do too, as on macOS (TranscriptionProviderRouter.isHyperWhisperCloudActive).
    /// </summary>
    public static bool UsesHyperWhisperCloud(Mode mode)
    {
        ArgumentNullException.ThrowIfNull(mode);
        if (!string.Equals(mode.ProviderType, "cloud", StringComparison.OrdinalIgnoreCase)) return false;
        return TryMapProvider(SharedCoreBridge.EffectiveModeCloudProvider(mode.CloudProvider), out var provider)
            && provider is CloudTranscriptionProvider.HyperWhisperCloud
                or CloudTranscriptionProvider.AzureMai or CloudTranscriptionProvider.GoogleChirp;
    }

    /// <summary>Opens the connection early for a mode that will use it; does nothing for any other mode.</summary>
    public Task<bool> WarmUpCloudAsync(Mode mode, bool force = false, CancellationToken cancellationToken = default) =>
        UsesHyperWhisperCloud(mode) ? _cloud.WarmUpAsync(force, cancellationToken) : Task.FromResult(false);
}
