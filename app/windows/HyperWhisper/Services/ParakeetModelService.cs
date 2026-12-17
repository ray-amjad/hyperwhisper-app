using System.IO;
using System.Net.Http;
using System.Text.Json;
using HyperWhisper.Localization;
using HyperWhisper.Models;

namespace HyperWhisper.Services;

/// <summary>
/// PARAKEET MODEL DOWNLOAD AND MANAGEMENT SERVICE
///
/// Downloads and manages Parakeet ONNX models from HuggingFace.
/// Each model consists of multiple ONNX files stored in a directory.
///
/// ATOMIC DOWNLOAD STRATEGY:
/// Files are downloaded to a temp directory ({model-id}.temp/) first,
/// then renamed to the final directory on success. This prevents
/// partial downloads from being mistaken as complete models.
///
/// STORAGE: %LOCALAPPDATA%\HyperWhisper\Models\Parakeet\{model-id}\
/// </summary>
public class ParakeetModelService
{
    // =========================================================================
    // PROPERTIES
    // =========================================================================

    /// <summary>
    /// Root directory for all Parakeet models.
    /// </summary>
    public static string ModelsDirectory => Path.Combine(
        AppPaths.ModelsDirectory,
        "Parakeet"
    );

    // =========================================================================
    // CONSTRUCTOR
    // =========================================================================

    /// <summary>
    /// Set only by the smoke tests, to feed <see cref="DownloadModelAsync"/> scripted
    /// Hugging Face replies. Null in the app: each download builds its own client.
    /// </summary>
    private readonly HttpClient? _httpClient;

    public ParakeetModelService()
    {
        EnsureModelsDirectory();
    }

    internal ParakeetModelService(HttpClient httpClient) : this() => _httpClient = httpClient;

    private void EnsureModelsDirectory()
    {
        if (!Directory.Exists(ModelsDirectory))
        {
            // The root is %LOCALAPPDATA%\HyperWhisper\Models, so printing it printed
            // the user's Windows account name.
            LoggingService.Info("ParakeetModelService: Creating the models directory");
            Directory.CreateDirectory(ModelsDirectory);
        }
    }

    // =========================================================================
    // MODEL PATH MANAGEMENT
    // =========================================================================

    /// <summary>
    /// Gets the directory path for a model.
    /// Unlike WhisperModelService which returns a file path,
    /// Parakeet models are directories containing multiple ONNX files.
    /// </summary>
    public string GetModelDirectory(ParakeetModelInfo model)
    {
        return Path.Combine(ModelsDirectory, model.Id);
    }

    /// <summary>
    /// Checks if a model is fully downloaded.
    ///
    /// Parakeet (flat): verifies every file in <see cref="ParakeetModelInfo.OnnxFileNames"/>
    /// exists and, where <see cref="ParakeetModelInfo.FileSizes"/> pins it, is that
    /// exact byte size (#1598).
    /// Qwen3 (tree): the exact filenames vary by export (int8 vs fp32), so verify
    /// structurally — a conv-frontend, an encoder, a decoder ONNX, and a non-empty
    /// <c>tokenizer/</c> directory.
    /// Either way, a model that failed to load this session
    /// (<see cref="LocalModelHealth"/>) counts as not installed.
    /// </summary>
    public bool IsModelDownloaded(ParakeetModelInfo model)
    {
        var modelDir = GetModelDirectory(model);
        if (!Directory.Exists(modelDir)) return false;
        if (LocalModelHealth.IsBroken(modelDir)) return false;

        if (model.Engine == ParakeetEngine.Qwen3)
        {
            bool HasOnnx(string prefix) => Directory
                .EnumerateFiles(modelDir, prefix + "*.onnx", SearchOption.TopDirectoryOnly)
                .Any();

            var tokenizerDir = Path.Combine(modelDir, "tokenizer");

            return HasOnnx("conv_frontend")
                && HasOnnx("encoder")
                && HasOnnx("decoder")
                && Directory.Exists(tokenizerDir)
                && Directory.EnumerateFileSystemEntries(tokenizerDir).Any();
        }

        return HasRequiredFiles(model, modelDir);
    }

    /// <summary>
    /// True when every file in <see cref="ParakeetModelInfo.OnnxFileNames"/> exists
    /// in <paramref name="directory"/> and each pinned file is its exact size.
    /// </summary>
    internal static bool HasRequiredFiles(ParakeetModelInfo model, string directory)
    {
        try
        {
            foreach (var fileName in model.OnnxFileNames)
            {
                var path = Path.Combine(directory, fileName);
                if (!File.Exists(path)) return false;

                if (model.FileSizes != null
                    && model.FileSizes.TryGetValue(fileName, out var expected)
                    && new FileInfo(path).Length != expected)
                {
                    return false;
                }
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            LoggingService.Warn($"ParakeetModelService: Failed to inspect {model.Id}: {ex.Message}");
            return false;
        }
    }

    // =========================================================================
    // MODEL DOWNLOAD
    // =========================================================================

    /// <summary>
    /// Downloads all ONNX files for a model from HuggingFace.
    ///
    /// DOWNLOAD PROCESS:
    /// 1. Download each file to {model-id}.temp/ directory
    /// 2. Aggregate progress across files weighted by expected size
    /// 3. On success, rename temp dir to final dir
    /// 4. On failure/cancellation, delete temp dir
    ///
    /// URL PATTERN:
    /// https://huggingface.co/{repo}/resolve/{revision}/{filename}
    /// </summary>
    public async Task<Result<string>> DownloadModelAsync(
        ParakeetModelInfo model,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        EnsureModelsDirectory();

        var finalDir = GetModelDirectory(model);
        var tempDir = finalDir + ".temp";

        LoggingService.Info($"========== STARTING PARAKEET MODEL DOWNLOAD ==========");
        LoggingService.Info($"  Model: {model.DisplayName}");
        LoggingService.Info($"  Id: {model.Id}");
        LoggingService.Info($"  Repo: {model.HuggingFaceRepo} @ {model.Revision}");
        LoggingService.Info($"  Files: {string.Join(", ", model.OnnxFileNames)}");
        LoggingService.Info($"  Destination: {finalDir}");
        LoggingService.Info($"  Expected size: {model.Size}");

        // Clean up any previous temp directory
        if (Directory.Exists(tempDir))
        {
            try { Directory.Delete(tempDir, true); }
            catch { /* Ignore cleanup errors */ }
        }

        // Dispose only a client this call created; an injected one belongs to the caller.
        using var ownedClient = _httpClient is null ? new HttpClient { Timeout = TimeSpan.FromHours(2) } : null;
        var httpClient = _httpClient ?? ownedClient!;

        try
        {
            long totalBytesDownloaded = 0;
            long totalExpectedBytes = model.SizeInBytes;

            // Resolve the repo-relative paths to download. Parakeet ships a fixed
            // flat list; Qwen3 is a tree (conv_frontend/encoder/decoder + a
            // tokenizer/ directory) enumerated from the HuggingFace API so the
            // exact tokenizer contents need not be hard-coded.
            var filesToDownload = model.IsHuggingFaceTreeDownload
                ? await EnumerateRepoFilesAsync(httpClient, model.HuggingFaceRepo, cancellationToken)
                : model.OnnxFileNames.ToList();

            if (filesToDownload.Count == 0)
            {
                CleanupTempDirectory(tempDir);
                LoggingService.Error($"ParakeetModelService: No files found in repo {model.HuggingFaceRepo}");
                return Result<string>.Failure(Loc.S("settings.models.download.failed", "no files found in model repository"));
            }

            // Resolve every destination before anything is created or fetched: a
            // tree path is network input, and one that is rooted (C:/..., //host/...),
            // climbs out (../x) or names an NTFS stream (tokenizer:ads) fails the
            // whole download here, with nothing written.
            var destinations = filesToDownload
                .Select(relativePath => HuggingFaceTreePaths.Contained(tempDir, relativePath))
                .ToList();

            Directory.CreateDirectory(tempDir);

            for (int i = 0; i < filesToDownload.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var relativePath = filesToDownload[i];
                var downloadUrl = HuggingFaceTreePaths.ResolveUrl(model.HuggingFaceRepo, relativePath, model.Revision);
                var filePath = destinations[i];

                // Tree models contain subdirectories (e.g. tokenizer/) — ensure parents exist.
                var parentDir = Path.GetDirectoryName(filePath);
                if (!string.IsNullOrEmpty(parentDir)) Directory.CreateDirectory(parentDir);

                LoggingService.Info($"  Downloading file {i + 1}/{filesToDownload.Count}: {relativePath}");
                LoggingService.Debug($"  URL: {downloadUrl}");

                using var response = await httpClient.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                response.EnsureSuccessStatusCode();

                using var downloadStream = await response.Content.ReadAsStreamAsync(cancellationToken);
                using var fileStream = File.Create(filePath);

                var buffer = new byte[81920]; // 80 KB buffer
                int bytesRead;

                while ((bytesRead = await downloadStream.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken);
                    totalBytesDownloaded += bytesRead;

                    double progressValue = (double)totalBytesDownloaded / totalExpectedBytes;
                    progress?.Report(Math.Min(progressValue, 1.0));
                }

                LoggingService.Info($"  File complete: {relativePath} ({new FileInfo(filePath).Length:N0} bytes)");
            }

            // A short body (a dropped connection the server closed cleanly) must not
            // be installed: check the pinned sizes before the rename (#1598).
            if (!model.IsHuggingFaceTreeDownload && !HasRequiredFiles(model, tempDir))
            {
                CleanupTempDirectory(tempDir);
                LoggingService.Warn($"ParakeetModelService: Downloaded files for {model.Id} do not match the pinned sizes");
                return Result<string>.Failure(Loc.S("settings.models.download.failed", "the downloaded model files are incomplete"));
            }

            // Atomic rename: temp -> final
            if (Directory.Exists(finalDir))
            {
                Directory.Delete(finalDir, true);
            }
            Directory.Move(tempDir, finalDir);

            // A fresh copy replaces the one that failed to load (#1598).
            LocalModelHealth.ClearBroken(finalDir);

            LoggingService.Info($"  Download complete: {totalBytesDownloaded:N0} total bytes");
            LoggingService.Info($"========== PARAKEET MODEL DOWNLOAD COMPLETE ==========");

            return Result<string>.Success(finalDir);
        }
        catch (OperationCanceledException)
        {
            CleanupTempDirectory(tempDir);
            LoggingService.Warn($"ParakeetModelService: Download cancelled, cleaned up temp directory");
            return Result<string>.Failure(Loc.S("settings.models.download.cancelled"));
        }
        catch (Exception ex)
        {
            CleanupTempDirectory(tempDir);
            LoggingService.Error($"ParakeetModelService: Download failed", ex);
            return Result<string>.Failure(Loc.S("settings.models.download.failed", ex.Message), ex);
        }
    }

    /// <summary>
    /// Deletes a downloaded model and its directory.
    /// </summary>
    public Result DeleteModel(ParakeetModelInfo model)
    {
        var modelDir = GetModelDirectory(model);

        try
        {
            if (Directory.Exists(modelDir))
            {
                // The model id, not its directory - same account-name leak as above.
                LoggingService.Info($"ParakeetModelService: Deleting model {model.Id}");
                Directory.Delete(modelDir, true);
            }

            LocalModelHealth.ClearBroken(modelDir);
            return Result.Success();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            LoggingService.Error($"ParakeetModelService: Failed to delete model {model.DisplayName}", ex);
            return Result.Failure(ex.Message, ex);
        }
    }

    /// <summary>
    /// Enumerates every downloadable file (recursively, including subdirectories
    /// such as <c>tokenizer/</c>) in a HuggingFace model repo via the public tree
    /// API. Skips repo metadata (.gitattributes, README). Returns repo-relative
    /// forward-slash paths suitable for the <c>/resolve/main/{path}</c> endpoint.
    /// </summary>
    private static async Task<List<string>> EnumerateRepoFilesAsync(
        HttpClient httpClient, string repo, CancellationToken cancellationToken)
    {
        var files = new List<string>();

        // The HF tree API paginates via a cursor advertised in the Link: rel="next"
        // header. Follow every page so a repo larger than one page never silently
        // truncates the download, but only on https://huggingface.co at this repo's
        // tree path, never the same page twice, and at most MaximumTreePages pages.
        Uri? nextUrl = HuggingFaceTreePaths.FirstTreePage(repo);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var pageNumber = 0;

        while (nextUrl is not null)
        {
            HuggingFaceTreePaths.ValidateTreePage(nextUrl, repo, ++pageNumber, visited);
            LoggingService.Info($"  Enumerating model repo tree: {nextUrl}");

            using var response = await httpClient.GetAsync(nextUrl, cancellationToken);

            // The client follows redirects (the file downloads need that for the HF
            // CDN), so a valid tree URL can answer 302 to anywhere. Pin where the
            // page actually came from, not only the URL asked for.
            HuggingFaceTreePaths.ValidateTreeResponse(response.RequestMessage?.RequestUri ?? nextUrl, repo);
            response.EnsureSuccessStatusCode();

            await using (var stream = await response.Content.ReadAsStreamAsync(cancellationToken))
            using (var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken))
            {
                foreach (var entry in doc.RootElement.EnumerateArray())
                {
                    if (!entry.TryGetProperty("type", out var typeProp) || typeProp.GetString() != "file")
                        continue;
                    if (!entry.TryGetProperty("path", out var pathProp))
                        continue;

                    var path = pathProp.GetString();
                    if (string.IsNullOrEmpty(path)) continue;

                    // Skip repo metadata and bundled sample audio that aren't part
                    // of the model (the sherpa exports ship a test_wavs/ directory).
                    if (path.Equals(".gitattributes", StringComparison.OrdinalIgnoreCase)) continue;
                    if (path.Equals("README.md", StringComparison.OrdinalIgnoreCase)) continue;
                    if (path.StartsWith("test_wavs/", StringComparison.OrdinalIgnoreCase)) continue;

                    HuggingFaceTreePaths.ValidateRelativePath(path);
                    files.Add(path);
                }
            }

            nextUrl = GetNextPageLink(response);
        }

        return files;
    }

    /// <summary>
    /// Extracts the <c>rel="next"</c> URL from an RFC 5988 <c>Link</c> header, or
    /// null when there is no next page.
    /// </summary>
    private static Uri? GetNextPageLink(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Link", out var values)) return null;

        foreach (var value in values)
        {
            foreach (var part in value.Split(','))
            {
                var segments = part.Split(';');
                if (segments.Length < 2) continue;
                if (!segments.Any(s => s.Trim().Equals("rel=\"next\"", StringComparison.OrdinalIgnoreCase)))
                    continue;

                var urlPart = segments[0].Trim();
                if (urlPart.Length > 2 && urlPart.StartsWith('<') && urlPart.EndsWith('>'))
                {
                    // A next link that is not an absolute URL is refused, not ignored:
                    // dropping it would install a truncated tree.
                    return Uri.TryCreate(urlPart.Substring(1, urlPart.Length - 2), UriKind.Absolute, out var next)
                        ? next
                        : throw new InvalidDataException("Model repository pagination was invalid.");
                }
            }
        }

        return null;
    }

    private static void CleanupTempDirectory(string tempDir)
    {
        if (Directory.Exists(tempDir))
        {
            try { Directory.Delete(tempDir, true); }
            catch { /* Ignore cleanup errors */ }
        }
    }
}
