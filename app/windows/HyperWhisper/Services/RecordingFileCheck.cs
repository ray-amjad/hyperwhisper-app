using System.IO;

namespace HyperWhisper.Services;

/// <summary>
/// Whether the audio file of a stopped recording can be read. A virus scanner or a slow
/// drive can hold it for a moment, so a failed look is repeated, as on macOS.
/// </summary>
internal static class RecordingFileCheck
{
    internal const int Looks = 4;
    internal static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(100);

    internal static async Task<bool> BecomesReadableAsync(
        string path, Func<TimeSpan, Task>? wait = null, Func<string, bool>? isReadable = null)
    {
        wait ??= Task.Delay;
        isReadable ??= IsReadable;
        for (var look = 1; !isReadable(path); look++)
        {
            if (look == Looks) return false;
            await wait(Pause);
        }
        return true;
    }

    /// <summary>Opens the file; a WAV must also start with its RIFF/WAVE header.</summary>
    internal static bool IsReadable(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> header = stackalloc byte[12];
            if (stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) < header.Length) return false;
            if (!path.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)) return true;

            return header[..4].SequenceEqual("RIFF"u8) && header[8..].SequenceEqual("WAVE"u8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
