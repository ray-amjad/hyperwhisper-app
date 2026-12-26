namespace HyperWhisper.AudioNormalization;

/// <summary>
/// The audio files the app imports, in one list: the normalizer, the file picker, opened files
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
    ];

    public static IReadOnlyList<string> Extensions { get; } = [.. Formats.Select(format => format.Extension)];
    public static IReadOnlyList<string> Patterns { get; } = [.. Formats.Select(format => "*" + format.Extension)];
    public static IReadOnlyList<string> MimeTypes { get; } = [.. Formats.SelectMany(format => format.MimeTypes)];
    public static IReadOnlyList<string> OpenWithTypes { get; } = [.. Formats.Select(format => format.OpenWithType)];

    /// <summary>By extension, as the normalizer decides. The file itself is not read.</summary>
    public static bool IsSupported(string path) =>
        Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);
}
