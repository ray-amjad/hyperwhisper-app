using System.IO;

namespace HyperWhisper.Services;

/// <summary>
/// The audio and video types file transcription accepts: the one list behind the Transcribe
/// File picker, the converter, and files opened with Open With or a command line.
/// The [Registry] section of setup-x64.iss and setup-arm64.iss registers the same
/// list; HyperWhisper.OpenedFiles.Tests fails when they differ.
/// </summary>
public static class SupportedAudioFiles
{
    /// <summary>The types a cloud provider gets as they are. Every other type is converted first.</summary>
    private static readonly string[] UploadedAsIs = { ".wav", ".mp3", ".m4a" };

    /// <summary>The video types, whose audio track is transcribed.</summary>
    private static readonly string[] VideoExtensions = { ".mp4", ".mov", ".m4v" };

    // No .ogg: Media Foundation does not decode it in an unpackaged app.
    public static readonly string[] Extensions =
        [.. UploadedAsIs, ".flac", ".aiff", ".aif", .. VideoExtensions];

    /// <summary>Filter string for OpenFileDialog.</summary>
    public static string DialogFilter
    {
        get
        {
            var patterns = string.Join(";", Extensions.Select(extension => "*" + extension));
            return $"Audio and Video Files ({patterns})|{patterns}|All Files (*.*)|*.*";
        }
    }

    public static bool IsSupported(string path) =>
        Has(Extensions, path);

    public static bool IsVideo(string path) => Has(VideoExtensions, path);

    /// <summary>
    /// Whether a cloud Mode uploads an MP3 made from this file instead of the file itself.
    /// </summary>
    public static bool IsConvertedForUpload(string path) =>
        IsSupported(path) && !Has(UploadedAsIs, path);

    private static bool Has(string[] extensions, string path) =>
        extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);
}
