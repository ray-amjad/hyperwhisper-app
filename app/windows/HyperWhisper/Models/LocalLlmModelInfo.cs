using HyperWhisper.SharedCore;

namespace HyperWhisper.Models;

/// <summary>
/// Metadata for downloadable local LLM GGUF models used by offline post-processing.
/// IDs intentionally match the macOS local LLM catalog and LanguageModelInfo IDs.
/// </summary>
public class LocalLlmModelInfo
{
    public string Id { get; }
    public string DisplayName { get; }
    public string FileName { get; }
    public string HuggingFaceRepo { get; }
    public string HuggingFaceFile { get; }
    public string Size { get; }
    public long SizeInBytes { get; }
    public long RecommendedVramBytes { get; }
    public string Description { get; }
    public bool IsRecommended { get; }

    /// <summary>
    /// Where the GGUF is downloaded from: the shared local model registry's URL for a
    /// catalog row, else the file at main in <see cref="HuggingFaceRepo"/>.
    /// </summary>
    public string DownloadUrl => _downloadUrl ?? $"https://huggingface.co/{HuggingFaceRepo}/resolve/main/{HuggingFaceFile}";

    private readonly string? _downloadUrl;

    public double RecommendedVramGB => RecommendedVramBytes / (1024.0 * 1024.0 * 1024.0);

    public string RecommendedVramDisplay => $"~{RecommendedVramGB:F0} GB";

    public LocalLlmModelInfo(
        string id,
        string displayName,
        string fileName,
        string huggingFaceRepo,
        string huggingFaceFile,
        string size,
        long sizeInBytes,
        long recommendedVramBytes,
        string description,
        bool isRecommended,
        string? downloadUrl = null)
    {
        _downloadUrl = downloadUrl;
        Id = id;
        DisplayName = displayName;
        FileName = fileName;
        HuggingFaceRepo = huggingFaceRepo;
        HuggingFaceFile = huggingFaceFile;
        Size = size;
        SizeInBytes = sizeInBytes;
        RecommendedVramBytes = recommendedVramBytes;
        Description = description;
        IsRecommended = isRecommended;
    }

    public override string ToString() => $"{DisplayName} ({Size})";

    /// <summary>
    /// A catalog row: the file, repo, download size and URL are the shared local model
    /// registry's (shared-models/local-models.json); the name, label, VRAM hint and
    /// description are this head's.
    /// </summary>
    private static LocalLlmModelInfo Registry(
        string id,
        string displayName,
        string size,
        long recommendedVramGb,
        string description,
        bool isRecommended)
    {
        var download = SharedCoreBridge.RequireLocalModelDownload(PortableLocalPlatform.Windows, id);
        var file = download.Files.Single();
        return new LocalLlmModelInfo(id, displayName, file.Path, download.Repo, file.Path, size,
            download.TotalBytes, recommendedVramGb * 1024 * 1024 * 1024, description, isRecommended, file.Url);
    }

    public static readonly LocalLlmModelInfo[] AllModels =
    [
        Registry(
            id: "gemma-4-E2B-it-Q4_K_M.gguf",
            displayName: "Gemma 4 E2B (Recommended)",
            size: "3.1 GB",
            recommendedVramGb: 4,
            description: "Fast and accurate, good all-rounder for local text cleanup.",
            isRecommended: true),

        Registry(
            id: "gemma-4-E4B-it-Q4_K_M.gguf",
            displayName: "Gemma 4 E4B",
            size: "5 GB",
            recommendedVramGb: 6,
            description: "Balanced local model with higher quality and more detail.",
            isRecommended: false),

        Registry(
            id: "gemma-4-12b-it-Q4_K_M.gguf",
            displayName: "Gemma 4 12B",
            size: "7.1 GB",
            recommendedVramGb: 10,
            description: "Mid-size dense model that balances quality and speed.",
            isRecommended: false),

        Registry(
            id: "gemma-4-26B-A4B-it-UD-Q4_K_M.gguf",
            displayName: "Gemma 4 26B MoE",
            size: "16.9 GB",
            recommendedVramGb: 18,
            description: "Higher quality mixture-of-experts model for capable systems.",
            isRecommended: false),

        Registry(
            id: "gemma-4-31B-it-Q4_K_M.gguf",
            displayName: "Gemma 4 31B Dense",
            size: "18.3 GB",
            recommendedVramGb: 20,
            description: "Highest quality dense local model, intended for high-memory machines.",
            isRecommended: false)
    ];

    public static LocalLlmModelInfo GetDefault() => AllModels.First(m => m.IsRecommended);

    public static LocalLlmModelInfo? GetById(string? id) =>
        string.IsNullOrEmpty(id) ? null : AllModels.FirstOrDefault(m => m.Id == id);

    /// <summary>The GGUF a local AI rewrite loads for this id: an unknown id runs on the default.</summary>
    public static LocalLlmModelInfo GetByIdOrDefault(string? id) => GetById(id) ?? GetDefault();
}
