using uniffi.hyperwhisper_core;

namespace HyperWhisper.SharedCore;

/// <summary>The platform a head downloads local models for.</summary>
public enum PortableLocalPlatform
{
    Macos,
    Windows,
    Linux,
}

/// <summary>The runtime that loads a local model.</summary>
public enum PortableLocalEngine
{
    WhisperCpp,
    SherpaTransducer,
    SherpaQwen3,
    SherpaNemotron,
    FluidAudio,
    LlamaGguf,
    /// <summary>sherpa-onnx's offline Cohere Transcribe recognizer (<c>cohere_transcribe</c>).</summary>
    SherpaCohere,
}

/// <summary>How a local model's files are laid out for download.</summary>
public enum PortableLocalLayout
{
    SingleFile,
    FixedFiles,
    /// <summary>The head lists the repo at the revision; there is no file list.</summary>
    HuggingFaceTree,
}

/// <summary>
/// One file of a local model. <paramref name="ExactBytes"/> is the size the install check
/// demands when the platform pins one; <paramref name="Sha256"/> is set only where the platform
/// verifies a hash.
/// </summary>
public sealed record PortableLocalModelFile(string Path, string Url, long? ExactBytes, string? Sha256);

/// <summary>A local model as one platform downloads it, from the shared registry.</summary>
public sealed record PortableLocalModelDownload(
    string Id,
    PortableLocalEngine Engine,
    PortableLocalLayout Layout,
    string Repo,
    string Revision,
    long TotalBytes,
    bool TotalBytesExact,
    IReadOnlyList<PortableLocalModelFile> Files);

public static partial class SharedCoreBridge
{
    /// <summary>
    /// Every local model <paramref name="platform"/> can download, in registry order. The values
    /// are the core's (<c>hw_catalog::local_models</c>, <c>shared-models/local-models.json</c>),
    /// pinned by <c>shared-conformance/local-model-vectors.json</c>.
    /// </summary>
    public static IReadOnlyList<PortableLocalModelDownload> LocalModelDownloads(PortableLocalPlatform platform) =>
        HyperwhisperCoreMethods.LocalModelDownloads(ToHw(platform)).Select(FromHw).ToList();

    /// <summary>The model <paramref name="id"/> (or an alias of it), or null when the platform does not offer it.</summary>
    public static PortableLocalModelDownload? LocalModelDownload(PortableLocalPlatform platform, string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        var model = HyperwhisperCoreMethods.LocalModelDownload(ToHw(platform), id);
        return model is null ? null : FromHw(model);
    }

    /// <summary>
    /// The model <paramref name="id"/> for a head's own table. A head only lists ids the registry
    /// holds, so a miss is a build fault and throws.
    /// </summary>
    public static PortableLocalModelDownload RequireLocalModelDownload(PortableLocalPlatform platform, string id) =>
        LocalModelDownload(platform, id)
        ?? throw new InvalidOperationException($"The local model registry has no {platform} download for '{id}'.");

    private static PortableLocalModelDownload FromHw(HwLocalModelDownload model) => new(
        model.@id,
        model.@engine switch
        {
            HwLocalEngine.WhisperCpp => PortableLocalEngine.WhisperCpp,
            HwLocalEngine.SherpaTransducer => PortableLocalEngine.SherpaTransducer,
            HwLocalEngine.SherpaQwen3 => PortableLocalEngine.SherpaQwen3,
            HwLocalEngine.SherpaNemotron => PortableLocalEngine.SherpaNemotron,
            HwLocalEngine.FluidAudio => PortableLocalEngine.FluidAudio,
            HwLocalEngine.LlamaGguf => PortableLocalEngine.LlamaGguf,
            HwLocalEngine.SherpaCohere => PortableLocalEngine.SherpaCohere,
            _ => throw new ArgumentOutOfRangeException(nameof(model), model.@engine, "unknown local engine"),
        },
        model.@layout switch
        {
            HwLocalLayout.SingleFile => PortableLocalLayout.SingleFile,
            HwLocalLayout.FixedFiles => PortableLocalLayout.FixedFiles,
            HwLocalLayout.HuggingFaceTree => PortableLocalLayout.HuggingFaceTree,
            _ => throw new ArgumentOutOfRangeException(nameof(model), model.@layout, "unknown local layout"),
        },
        model.@repo,
        model.@revision,
        checked((long)model.@totalBytes),
        model.@totalBytesExact,
        model.@files
            .Select(file => new PortableLocalModelFile(
                file.@path,
                file.@url,
                file.@exactBytes is { } bytes ? checked((long)bytes) : null,
                file.@sha256))
            .ToList());

    private static HwLocalPlatform ToHw(PortableLocalPlatform platform) => platform switch
    {
        PortableLocalPlatform.Macos => HwLocalPlatform.Macos,
        PortableLocalPlatform.Windows => HwLocalPlatform.Windows,
        _ => HwLocalPlatform.Linux,
    };
}
