using HyperWhisper.SharedCore;

namespace HyperWhisper.Models;

/// <summary>
/// WHISPER MODEL METADATA
///
/// Purpose:
/// Represents a Whisper GGML model available for download and use.
/// Contains metadata for display in the UI and download management.
///
/// MODEL FORMAT:
/// All models use GGML binary format (.bin files).
/// Downloaded from Hugging Face: https://huggingface.co/ggerganov/whisper.cpp/tree/main
///
/// VRAM REQUIREMENTS:
/// Each model has a recommended minimum VRAM for GPU acceleration.
/// If the user's GPU has less VRAM than required, transcription will be slow
/// due to memory paging between GPU and system RAM.
///
/// VRAM estimates based on:
/// - Model file size (weights)
/// - Runtime memory overhead (activations, KV cache)
/// - Approximately 2-3x the model file size for full GPU operation
///
/// NOTE: This file was rewritten to remove dependency on Whisper.net.
/// The old version used Whisper.net.Ggml.GgmlType enum.
/// </summary>
public class WhisperModelInfo
{
    /// <summary>
    /// Model type identifier (e.g., "tiny", "base", "medium").
    /// Used to construct the filename: ggml-{Type}.bin
    /// </summary>
    public string Type { get; }

    /// <summary>
    /// Human-readable display name for the UI.
    /// </summary>
    public string DisplayName { get; }

    /// <summary>
    /// Approximate download size (for user information).
    /// </summary>
    public string Size { get; }

    /// <summary>
    /// Whether this is an English-only model (faster but only supports English).
    /// </summary>
    public bool IsEnglishOnly { get; }

    /// <summary>
    /// EXACT size in bytes of ggml-{Type}.bin on Hugging Face. The install check
    /// demands this size to the byte (#1598), so a wrong value here makes the model
    /// impossible to install. Measured from
    /// https://huggingface.co/api/models/ggerganov/whisper.cpp/tree/main on 2026-10-09;
    /// the catalog value lives in the shared local model registry
    /// (shared-models/local-models.json).
    /// </summary>
    public long SizeInBytes { get; }

    /// <summary>
    /// Where ggml-{Type}.bin is downloaded from, from the shared local model registry.
    /// Null for a model the registry does not list (a test fixture); such a model cannot
    /// be downloaded.
    /// </summary>
    public string? DownloadUrl { get; }

    /// <summary>
    /// Recommended minimum VRAM in bytes for GPU acceleration.
    ///
    /// GPU MEMORY USAGE:
    /// The model requires approximately 2-3x the file size in VRAM:
    /// - Model weights (equal to file size)
    /// - Activation memory (depends on audio length, typically 0.5-1x)
    /// - KV cache and buffers (0.5-1x)
    ///
    /// If the GPU has less VRAM than this value, transcription will be slow
    /// due to memory paging between GPU VRAM and system RAM.
    /// </summary>
    public long RecommendedVramBytes { get; }

    /// <summary>
    /// Recommended VRAM in gigabytes.
    /// </summary>
    public double RecommendedVramGB => RecommendedVramBytes / (1024.0 * 1024.0 * 1024.0);

    /// <summary>
    /// Human-readable VRAM requirement string (e.g., "~2 GB").
    /// </summary>
    public string RecommendedVramDisplay => $"~{RecommendedVramGB:F0} GB";

    public WhisperModelInfo(string type, string displayName, string size, bool isEnglishOnly, long sizeInBytes, long recommendedVramBytes, string? downloadUrl = null)
    {
        Type = type;
        DisplayName = displayName;
        Size = size;
        IsEnglishOnly = isEnglishOnly;
        SizeInBytes = sizeInBytes;
        RecommendedVramBytes = recommendedVramBytes;
        DownloadUrl = downloadUrl;
    }

    /// <summary>
    /// A catalog row: the file, its exact size and its URL are the shared registry's; the
    /// name, size label and VRAM hint are this head's.
    /// </summary>
    private static WhisperModelInfo Registry(string type, string displayName, string size, bool isEnglishOnly, long recommendedVramGb)
    {
        var file = SharedCoreBridge.RequireLocalModelDownload(PortableLocalPlatform.Windows, type).Files.Single();
        return new WhisperModelInfo(type, displayName, size, isEnglishOnly, file.ExactBytes ?? 0,
            recommendedVramGb * 1024 * 1024 * 1024, file.Url);
    }

    public override string ToString() => $"{DisplayName} ({Size})";

    /// <summary>
    /// All available Whisper models for download.
    ///
    /// DOWNLOAD URLS AND EXACT SIZES: the shared local model registry
    /// (shared-models/local-models.json), read through SharedCoreBridge.
    ///
    /// VRAM REQUIREMENTS (recommended minimum for full GPU acceleration):
    /// Based on OpenAI documentation and community benchmarks:
    /// - Tiny/Base: ~1 GB (works on any GPU, 39-74M params, 78-148 MB files)
    /// - Small: ~2 GB (244M params, 488 MB file)
    /// - Medium: ~5 GB (769M params, 1.5 GB file)
    /// - Large v3 Turbo: ~6 GB (809M params, 1.5 GB file, optimized for speed)
    /// - Large v2/v3: ~10 GB (1550M params, 3.1 GB files, requires RTX 3080+)
    ///
    /// These values are conservative estimates. The actual VRAM usage depends on:
    /// - Audio length (longer audio = more activation memory)
    /// - Batch size (we use batch size 1)
    /// - DirectCompute implementation overhead
    /// </summary>
    public static readonly WhisperModelInfo[] AllModels = new[]
    {
        // Tiny models - fastest, lowest accuracy (~1 GB VRAM, 39M parameters)
        Registry("tiny", "Tiny", "78 MB", false, 1),
        Registry("tiny.en", "Tiny (English)", "78 MB", true, 1),

        // Base models - good balance for quick transcription (~1 GB VRAM, 74M parameters)
        Registry("base", "Base", "148 MB", false, 1),
        Registry("base.en", "Base (English)", "148 MB", true, 1),

        // Small models - better accuracy, moderate speed (~2 GB VRAM, 244M parameters)
        Registry("small", "Small", "488 MB", false, 2),
        Registry("small.en", "Small (English)", "488 MB", true, 2),

        // Medium models - high accuracy, slower (~5 GB VRAM, 769M parameters)
        Registry("medium", "Medium", "1.5 GB", false, 5),
        Registry("medium.en", "Medium (English)", "1.5 GB", true, 5),

        // Large v3 Turbo - 809M parameters, optimized for speed (~6 GB VRAM, much faster than full Large)
        Registry("large-v3-turbo", "Large v3 Turbo", "1.5 GB", false, 6),

        // Large models - highest accuracy, slowest (~10 GB VRAM - requires RTX 3080+ or similar)
        Registry("large-v2", "Large v2", "3.1 GB", false, 10),
        Registry("large-v3", "Large v3", "3.1 GB", false, 10),
    };

}
