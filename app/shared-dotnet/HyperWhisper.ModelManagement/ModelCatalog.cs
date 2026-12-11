using HyperWhisper.SharedCore;

namespace HyperWhisper.ModelManagement;

public enum ManagedModelKind { Whisper, Parakeet, LocalLlm }
public enum ManagedModelLayout { SingleFile, FixedFiles, HuggingFaceTree }

public sealed record ModelArtifact(
    string RelativePath,
    Uri DownloadUri,
    long? ExactSizeBytes = null,
    string? Sha256 = null);

public sealed record ManagedModel(
    string Id,
    string DisplayName,
    ManagedModelKind Kind,
    ManagedModelLayout Layout,
    string StorageName,
    long ApproximateSizeBytes,
    bool IsEnglishOnly,
    IReadOnlyList<string> SupportedLanguages,
    IReadOnlyList<ModelArtifact> Artifacts,
    string? HuggingFaceRepository = null,
    string? Description = null,
    long? RecommendedVramBytes = null,
    bool IsRecommended = false,
    bool SupportsStreaming = false);

/// <summary>
/// The Linux head's local-model rows. Where each file comes from, its exact size and revision are
/// the shared core's local model registry (<c>shared-models/local-models.json</c>, read through
/// <see cref="SharedCoreBridge.LocalModelDownload"/>); this table keeps only what a head shows:
/// names, languages, VRAM hints and descriptions.
/// </summary>
public static class PortableModelCatalog
{
    /// <summary>
    /// The 14 languages Cohere Transcribe 2.0 decodes. It cannot detect the language, so the
    /// daemon falls back to English for a mode set to auto or to any other language. Declared
    /// before the tables: static initializers run in source order and the Parakeet table reads it.
    /// </summary>
    public static IReadOnlyList<string> CohereLanguages { get; } =
        ["ar", "de", "el", "en", "es", "fr", "it", "ja", "ko", "nl", "pl", "pt", "vi", "zh"];

    public static IReadOnlyList<ManagedModel> Whisper { get; } =
    [
        WhisperModel("tiny", "Tiny", false, 1),
        WhisperModel("tiny.en", "Tiny (English)", true, 1),
        WhisperModel("base", "Base", false, 1),
        WhisperModel("base.en", "Base (English)", true, 1),
        WhisperModel("small", "Small", false, 2),
        WhisperModel("small.en", "Small (English)", true, 2),
        WhisperModel("medium", "Medium", false, 5),
        WhisperModel("medium.en", "Medium (English)", true, 5),
        WhisperModel("large-v3-turbo", "Large v3 Turbo", false, 6),
        WhisperModel("large-v2", "Large v2", false, 10),
        WhisperModel("large-v3", "Large v3", false, 10),
    ];

    public static IReadOnlyList<ManagedModel> Parakeet { get; } =
    [
        FixedAsr("parakeet-v2", "Parakeet v2 (English)", true, ["en"], supportsStreaming: true),
        FixedAsr("parakeet-v3", "Parakeet v3 (Multilingual)", false,
            ["en", "de", "es", "fr", "it", "pt", "nl", "pl", "ro", "sv", "da", "fi", "no", "cs", "sk", "hu", "hr", "sl", "bg", "uk", "el", "lt", "lv", "et", "ca", "eu"], supportsStreaming: true),
        TreeAsr("qwen3-asr-0.6b", "Qwen3 ASR 0.6B",
            ["ja", "en", "zh", "ko", "es", "fr", "de", "it", "pt", "ru", "ar"]),
        FixedAsr("nemotron-3.5-ml-560ms", "Nemotron 3.5 Streaming (Multilingual)", false,
            [
                "en-US", "en-GB", "es-US", "es-ES", "fr-FR", "fr-CA", "it-IT", "pt-BR", "pt-PT",
                "nl-NL", "de-DE", "tr-TR", "ru-RU", "ar-AR", "hi-IN", "ja-JP", "ko-KR", "vi-VN",
                "uk-UA", "pl-PL", "sv-SE", "cs-CZ", "nb-NO", "da-DK", "bg-BG", "fi-FI", "hr-HR",
                "sk-SK", "zh-CN", "hu-HU", "ro-RO", "et-EE",
            ], supportsStreaming: true),
        // Cohere Transcribe 2.0 runs through the same daemon (--engine cohere_transcribe,
        // chosen from the registry's sherpaCohere engine). The 2B is one more row here once
        // the registry holds it: FixedAsr("cohere-transcribe-2.0", "Transcribe 2", false, CohereLanguages).
        FixedAsr("cohere-transcribe-2.0-nano", "Transcribe 2 Nano", false, CohereLanguages),
    ];

    /// <summary>
    /// The <c>--engine</c> value the packaged daemon loads <paramref name="modelId"/> with, from
    /// the registry's engine, so a new row of an existing engine needs no code here.
    /// </summary>
    public static string DaemonEngineFor(string modelId) =>
        SharedCoreBridge.LocalModelDownload(PortableLocalPlatform.Linux, modelId)?.Engine switch
        {
            PortableLocalEngine.SherpaQwen3 => "qwen3",
            PortableLocalEngine.SherpaNemotron => "nemotron_ml",
            PortableLocalEngine.SherpaCohere => "cohere_transcribe",
            _ => "nemo_transducer",
        };

    public static IReadOnlyList<ManagedModel> LocalLlm { get; } =
    [
        Llm("gemma-4-E2B-it-Q4_K_M.gguf", "Gemma 4 E2B (Recommended)", 4, "Fast and accurate, good all-rounder for local text cleanup.", true),
        Llm("gemma-4-E4B-it-Q4_K_M.gguf", "Gemma 4 E4B", 6, "Balanced local model with higher quality and more detail.", false),
        Llm("gemma-4-12b-it-Q4_K_M.gguf", "Gemma 4 12B", 10, "Mid-size dense model that balances quality and speed.", false),
        Llm("gemma-4-26B-A4B-it-UD-Q4_K_M.gguf", "Gemma 4 26B MoE", 18, "Higher quality mixture-of-experts model for capable systems.", false),
        Llm("gemma-4-31B-it-Q4_K_M.gguf", "Gemma 4 31B Dense", 20, "Highest quality dense local model, intended for high-memory machines.", false),
    ];

    public static IReadOnlyList<ManagedModel> All { get; } = [.. Whisper, .. Parakeet, .. LocalLlm];

    private static PortableLocalModelDownload Download(string id) =>
        SharedCoreBridge.RequireLocalModelDownload(PortableLocalPlatform.Linux, id);

    private static ModelArtifact Artifact(PortableLocalModelFile file) =>
        new(file.Path, new Uri(file.Url), file.ExactBytes, file.Sha256);

    private static ManagedModel WhisperModel(string id, string name, bool englishOnly, long vramGb)
    {
        var download = Download(id);
        var file = download.Files.Single();
        return new(id, name, ManagedModelKind.Whisper, ManagedModelLayout.SingleFile, file.Path, download.TotalBytes,
            englishOnly, englishOnly ? ["en"] : [], [Artifact(file)],
            RecommendedVramBytes: vramGb * 1024 * 1024 * 1024);
    }

    /// <summary>
    /// A flat sherpa-onnx transducer export. Every file carries its EXACT byte size (#1632, after
    /// #1598): the installed check demands it to the byte, so an encoder cut short counts as not
    /// installed instead of crashing the engine daemon. The download is pinned to the commit the
    /// sizes were measured at (on 2026-11-07 both Parakeet repos were re-exported and main's
    /// encoder grew by 98,013 bytes). Both live in the registry; change a size only together with
    /// its revision.
    /// </summary>
    private static ManagedModel FixedAsr(string id, string name, bool englishOnly,
        IReadOnlyList<string> languages, bool supportsStreaming = false)
    {
        var download = Download(id);
        return new(id, name, ManagedModelKind.Parakeet, ManagedModelLayout.FixedFiles, id, download.TotalBytes,
            englishOnly, languages, download.Files.Select(Artifact).ToArray(), download.Repo,
            SupportsStreaming: supportsStreaming);
    }

    private static ManagedModel TreeAsr(string id, string name, IReadOnlyList<string> languages)
    {
        var download = Download(id);
        return new(id, name, ManagedModelKind.Parakeet, ManagedModelLayout.HuggingFaceTree, id, download.TotalBytes,
            false, languages, [], download.Repo);
    }

    private static ManagedModel Llm(string file, string name, long vramGb, string description, bool recommended)
    {
        var download = Download(file);
        return new(file, name, ManagedModelKind.LocalLlm, ManagedModelLayout.SingleFile, download.Files.Single().Path,
            download.TotalBytes, false, [], [Artifact(download.Files.Single())], download.Repo, description,
            vramGb * 1024 * 1024 * 1024, recommended);
    }
}
