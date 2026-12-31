namespace HyperWhisper.AudioNormalization;

/// <summary>
/// The audio and video files the app imports, in one list: the normalizer, the file picker, opened files
/// (Open With, the command line) and the MimeType line of the Linux desktop entry all follow it.
/// </summary>
public static class SupportedAudioFiles
{
    // OpenWithType is the one name in the MimeType line of the Linux desktop entry. GIO, the library
    // behind most file managers, reads all aliases of a type in alphabetical order and makes the first
    // app it meets the default. So only the LAST alias is declared: any earlier one (audio/vnd.wave,
    // audio/flac, audio/mp4) puts HyperWhisper before a player that declares a later one.
    // .ogg goes by the parent type, because some players declare nothing closer than application/ogg.
    // audio/mpeg is not the last alias, but each of the 36 player entries measured has it if it has MP3 at all.
    // MimeTypes is for the file picker, where the order does not matter.
    private static readonly (string Extension, string OpenWithType, string[] MimeTypes)[] Formats =
    [
        (".wav", "audio/x-wav", ["audio/x-wav", "audio/wav", "audio/vnd.wave"]),
        (".mp3", "audio/mpeg", ["audio/mpeg"]),
        (".m4a", "audio/x-m4a", ["audio/mp4", "audio/x-m4a"]),
        (".flac", "audio/x-flac", ["audio/flac", "audio/x-flac"]),
        (".ogg", "application/x-ogg", ["audio/ogg", "audio/x-vorbis+ogg", "audio/x-flac+ogg", "audio/x-speex+ogg"]),
        (".webm", "video/webm", ["video/webm", "audio/webm"]),
        (".aiff", "audio/x-aiff", ["audio/aiff", "audio/x-aiff"]),
        (".aif", "audio/x-aiff", ["audio/aiff", "audio/x-aiff"]),
        (".aac", "audio/x-aac", ["audio/aac", "audio/x-aac"]),
        (".caf", "audio/x-caf", ["audio/x-caf"]),
        (".mp4", "video/x-m4v", ["video/mp4", "video/x-m4v"]),
        (".m4v", "video/x-m4v", ["video/mp4", "video/x-m4v"]),
        (".mov", "video/quicktime", ["video/quicktime"]),
    ];

    private static readonly string[] Video = [".mp4", ".m4v", ".mov", ".webm"];

    // No provider is known to take all of these as they are, and a video can be far over an upload
    // limit while its sound is small. So a cloud mode gets a small MP3 made from the file.
    private static readonly string[] ConvertedForUpload = [".aiff", ".aif", ".aac", ".caf", ".mp4", ".m4v", ".mov"];

    public static IReadOnlyList<string> Extensions { get; } = [.. Formats.Select(format => format.Extension)];
    public static IReadOnlyList<string> Patterns { get; } = [.. Formats.Select(format => "*" + format.Extension)];
    public static IReadOnlyList<string> MimeTypes { get; } = [.. Formats.SelectMany(format => format.MimeTypes).Distinct()];
    public static IReadOnlyList<string> OpenWithTypes { get; } = [.. Formats.Select(format => format.OpenWithType).Distinct()];

    /// <summary>By extension, as the normalizer decides. The file itself is not read.</summary>
    public static bool IsSupported(string path) =>
        Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    /// <summary>A file that can hold pictures without any sound.</summary>
    public static bool IsVideo(string path) =>
        Video.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    /// <summary>A cloud mode uploads an MP3 made from this file instead of the file itself.</summary>
    public static bool IsConvertedForUpload(string path) =>
        ConvertedForUpload.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);
}
