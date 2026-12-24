using System.IO;

namespace HyperWhisper.Services;

/// <summary>
/// The audio types file transcription accepts: the one list behind the Transcribe
/// File picker, the converter, and files opened with Open With or a command line.
/// The [Registry] section of setup-x64.iss and setup-arm64.iss registers the same
/// list; HyperWhisper.OpenedFiles.Tests fails when they differ.
/// </summary>
public static class SupportedAudioFiles
{
    public static readonly string[] Extensions = { ".wav", ".mp3", ".m4a" };

    /// <summary>Filter string for OpenFileDialog.</summary>
    public static string DialogFilter
    {
        get
        {
            var patterns = string.Join(";", Extensions.Select(extension => "*" + extension));
            return $"Audio Files ({patterns})|{patterns}|All Files (*.*)|*.*";
        }
    }

    public static bool IsSupported(string path) =>
        Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);
}
