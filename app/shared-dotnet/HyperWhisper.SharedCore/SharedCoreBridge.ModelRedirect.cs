using uniffi.hyperwhisper_core;

namespace HyperWhisper.SharedCore;

/// <summary>
/// The head asking for a post-processing model redirect. A row of
/// <c>shared-conformance/pp-model-redirect-vectors.json</c> can be limited to some heads
/// (local <c>.gguf</c> models exist on macOS and Windows only).
/// </summary>
public enum PostProcessingRedirectHead
{
    MacOs,
    Windows,
    Linux,
}

public static partial class SharedCoreBridge
{
    /// <summary>
    /// The live model a retired post-processing model id now runs on <paramref name="head"/>,
    /// or <paramref name="modelId"/> unchanged (null stays null). The table is the core's
    /// (<c>hw_catalog::model_redirect</c>), read from
    /// <c>shared-conformance/pp-model-redirect-vectors.json</c>. Exact match, one hop, any
    /// provider: a retired id is unique across providers.
    /// </summary>
    public static string? MigratePostProcessingModelId(string? modelId, PostProcessingRedirectHead head) =>
        modelId is null ? null : HyperwhisperCoreMethods.PpMigrateModelId(ToHwPlatform(head), null, modelId);

    private static HwPpPlatform ToHwPlatform(PostProcessingRedirectHead head) => head switch
    {
        PostProcessingRedirectHead.MacOs => HwPpPlatform.Macos,
        PostProcessingRedirectHead.Windows => HwPpPlatform.Windows,
        _ => HwPpPlatform.Linux,
    };

    private static readonly Lazy<IReadOnlySet<string>> LiveOnlyIds = new(() =>
        new HashSet<string>(HyperwhisperCoreMethods.CloudSttLiveOnlyModelIds(), StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// Model ids HyperWhisper Cloud serves ONLY over its live WebSocket route. A pre-recorded
    /// POST carrying one of these is an HTTP 400 from the upstream vendor, on every dictation,
    /// for as long as the mode keeps it.
    ///
    /// NOT derivable from the per-model <c>streaming</c> flag, despite how that reads.
    /// <c>streaming: true</c> means "HyperWhisper Cloud routes this model live", and
    /// <c>deepgramNova3</c> carries it on BOTH <c>nova-3-general</c> and <c>nova-3-medical</c>,
    /// the default pre-recorded models. Filtering on that flag would delete Deepgram's default
    /// dictation model.
    ///
    /// The set is the core's (<c>hw_catalog::model_redirect</c>), read from
    /// <c>shared-conformance/live-only-models.json</c>; Windows and macOS ask the same function.
    /// </summary>
    public static IReadOnlySet<string> LiveOnlyCloudSttModelIds => LiveOnlyIds.Value;

    /// <summary>
    /// Whether <paramref name="modelId"/> is one of <see cref="LiveOnlyCloudSttModelIds"/>
    /// (trimmed, case-insensitive). False for null/blank: "no model chosen" resolves to the tier
    /// default, which is never live-only.
    /// </summary>
    public static bool IsLiveOnlyCloudSttModel(string? modelId) =>
        HyperwhisperCoreMethods.CloudSttIsLiveOnlyModel(modelId);
}
