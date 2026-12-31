namespace HyperWhisper.PortableApplication.Transcription;

/// <summary>
/// Whether a finished recording can be read (macOS and Windows do the same). A file can be busy for a
/// moment after the capture ends, so there are four looks, 100 ms apart.
/// </summary>
public static class RecordingFileCheck
{
    private const int Looks = 4;
    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(100);

    public static Task<bool> BecomesReadableAsync(string path, CancellationToken cancellationToken) =>
        BecomesReadableAsync(path, Task.Delay, IsReadable, cancellationToken);

    internal static async Task<bool> BecomesReadableAsync(string path,
        Func<TimeSpan, CancellationToken, Task> wait, Func<string, bool> isReadable, CancellationToken cancellationToken)
    {
        for (var look = 1; ; look++)
        {
            if (isReadable(path)) return true;
            if (look == Looks) return false;
            await wait(Pause, cancellationToken).ConfigureAwait(false);
        }
    }

    internal static bool IsReadable(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            Span<byte> header = stackalloc byte[12];
            return stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) == header.Length
                && header[..4].SequenceEqual("RIFF"u8) && header[8..].SequenceEqual("WAVE"u8);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return false; }
    }
}
