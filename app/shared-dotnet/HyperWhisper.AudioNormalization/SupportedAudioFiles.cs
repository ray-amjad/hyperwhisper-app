namespace HyperWhisper.AudioNormalization;

/// <summary>
/// The audio files the app imports, in one list: the normalizer, the file picker, opened files
/// (Open With, the command line) and the MimeType line of the Linux desktop entry all follow it.
/// </summary>
public static class SupportedAudioFiles
{
    // The MIME types file managers report for each extension. shared-mime-info has renamed some over
    // the years, and a desktop is only offered the exact name, so every spelling is listed.
    // audio/x-opus+ogg is left out on purpose: it is mostly .opus files, which the app does not import.
    private static readonly (string Extension, string[] MimeTypes)[] Formats =
    [
        (".wav", ["audio/x-wav", "audio/wav", "audio/vnd.wave"]),
        (".mp3", ["audio/mpeg"]),
        (".m4a", ["audio/mp4", "audio/x-m4a"]),
        (".flac", ["audio/flac", "audio/x-flac"]),
        (".ogg", ["audio/ogg", "audio/x-vorbis+ogg", "audio/x-flac+ogg", "audio/x-speex+ogg"]),
        (".webm", ["video/webm", "audio/webm"]),
    ];

    public static IReadOnlyList<string> Extensions { get; } = [.. Formats.Select(format => format.Extension)];
    public static IReadOnlyList<string> Patterns { get; } = [.. Formats.Select(format => "*" + format.Extension)];
    public static IReadOnlyList<string> MimeTypes { get; } = [.. Formats.SelectMany(format => format.MimeTypes)];

    /// <summary>By extension, as the normalizer decides. The file itself is not read.</summary>
    public static bool IsSupported(string path) =>
        Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);
}
