using System.Buffers.Binary;
using System.IO;

namespace HyperWhisper.Services;

/// <summary>
/// What the WAV of a recording says about itself. <paramref name="AudioBytes"/> counts whole
/// frames only. <paramref name="IsFinished"/>: its header covers that audio, so a stop wrote
/// it; a killed recording still has the zero sizes NAudio starts with.
/// </summary>
internal readonly record struct RecordingAudio(
    long DataSizeOffset, long AudioStart, long AudioBytes, bool IsFinished, double DurationSeconds);

/// <summary>
/// The WAV files <see cref="AudioRecorderService"/> records into: where they are, which of
/// them are dictations, and their header.
/// <para>
/// The header is the only mark that a recording ended. NAudio's WaveFileWriter fills in the
/// sizes when it is disposed, so a stop or a cancel leaves a finished header and a crash
/// leaves sizes of 0. A cancelled or saved recording whose temp file could not be deleted is
/// therefore never taken for an interrupted one.
/// </para>
/// No WPF or database types: HyperWhisper.InterruptedRecordings.Tests runs this on Linux.
/// </summary>
internal static class InterruptedRecordingFiles
{
    private const string Prefix = "hyperwhisper_";
    private const string OnboardingPrefix = Prefix + "onboarding_";

    /// <summary>The shortest WAV header there is; a file no longer than this holds no audio.</summary>
    private const int ShortestHeader = 44;

    /// <summary>
    /// Per profile: %TEMP% is shared, and a scratch profile can run beside the user's own
    /// app, so neither may find the other's recordings.
    /// </summary>
    internal static string Folder => AppPaths.IsAppDataRootOverridden
        ? AppPaths.ProfileTempRecordingsDirectory
        : Path.GetTempPath();

    /// <summary>A new recording's path. An onboarding one is named apart: it never becomes a History row.</summary>
    internal static string NewPath(bool onboarding)
    {
        var folder = Folder;
        Directory.CreateDirectory(folder);
        return Path.Combine(folder, $"{(onboarding ? OnboardingPrefix : Prefix)}{Guid.NewGuid()}.wav");
    }

    internal static bool IsOnboarding(string path) => TryParse(path, OnboardingPrefix, out _);

    /// <summary>
    /// True for a dictation, with the id in its name. The other <c>hyperwhisper_</c> files,
    /// such as FileTranscriptionService's <c>hyperwhisper_converted_</c>, are not recordings.
    /// </summary>
    internal static bool IsDictation(string path, out Guid id) => TryParse(path, Prefix, out id);

    private static bool TryParse(string path, string prefix, out Guid id)
    {
        id = Guid.Empty;
        var name = Path.GetFileName(path);
        return name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && name.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)
            && Guid.TryParseExact(name[prefix.Length..^4], "D", out id);
    }

    /// <summary>
    /// Reads the header, or returns null when the file is not a WAV. Throws an IOException
    /// when any process has the file open, which is how a live recording is told apart.
    /// </summary>
    internal static RecordingAudio? Read(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        return ReadHeader(file);
    }

    /// <summary>Makes the header cover the whole frames in the file. A finished file is left as it is.</summary>
    internal static void Finish(string path)
    {
        using var file = OpenToEdit(path);
        if (ReadHeader(file) is not { AudioBytes: > 0 } audio)
            throw new InvalidDataException("The recording holds no readable audio.");
        if (audio.IsFinished) return;

        var end = audio.AudioStart + audio.AudioBytes;
        if (file.Length > end) file.SetLength(end);
        // The data size goes last: it is what makes the file count as finished.
        WriteSize(file, 4, checked((uint)(end - 8)));
        WriteSize(file, audio.DataSizeOffset, checked((uint)audio.AudioBytes));
        file.Flush(flushToDisk: true);
    }

    /// <summary>
    /// Puts a stopped recording back into the state a crash leaves, so the next start
    /// recovers it: the app is quitting and nothing will transcribe it. Never throws.
    /// </summary>
    internal static void MarkInterrupted(string path)
    {
        try
        {
            using var file = OpenToEdit(path);
            if (ReadHeader(file) is { AudioBytes: > 0 } audio)
                WriteSize(file, audio.DataSizeOffset, 0);
        }
        catch (Exception ex)
        {
            LoggingService.Warn($"InterruptedRecordingFiles: could not keep {LoggingService.DescribePath(path)} for the next start ({ex.GetType().Name})");
        }
    }

    /// <summary>
    /// Throws away a recording whose stop failed. A file that cannot be deleted gets a
    /// finished header, so it does not come back. Never throws.
    /// </summary>
    internal static void Discard(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try
            {
                Finish(path);
            }
            catch (Exception finishEx)
            {
                LoggingService.Warn($"InterruptedRecordingFiles: could not discard {LoggingService.DescribePath(path)} ({ex.GetType().Name}, {finishEx.GetType().Name})");
            }
        }
    }

    private static RecordingAudio? ReadHeader(FileStream file)
    {
        if (file.Length <= ShortestHeader) return default(RecordingAudio);

        using var reader = new BinaryReader(file, System.Text.Encoding.ASCII, leaveOpen: true);
        file.Position = 0;
        if (!reader.ReadBytes(4).AsSpan().SequenceEqual("RIFF"u8)) return null;
        file.Position = 8;
        if (!reader.ReadBytes(4).AsSpan().SequenceEqual("WAVE"u8)) return null;

        int bytesPerSecond = 0, frameBytes = 0;
        while (file.Position <= file.Length - 8)
        {
            var chunk = reader.ReadBytes(4);
            var sizeOffset = file.Position;
            var size = reader.ReadUInt32();
            var start = file.Position;

            if (chunk.AsSpan().SequenceEqual("data"u8))
            {
                if (bytesPerSecond <= 0 || frameBytes <= 0) return null;
                var audioBytes = (file.Length - start) / frameBytes * frameBytes;
                return new RecordingAudio(sizeOffset, start, audioBytes, size >= audioBytes, (double)audioBytes / bytesPerSecond);
            }

            if (chunk.AsSpan().SequenceEqual("fmt "u8) && size >= 16 && start + 16 <= file.Length)
            {
                file.Position = start + 8;
                bytesPerSecond = reader.ReadInt32();
                frameBytes = reader.ReadUInt16();
            }

            file.Position = start + size;
        }

        return null;
    }

    private static void WriteSize(FileStream file, long offset, uint size)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, size);
        file.Position = offset;
        file.Write(bytes);
    }

    /// <summary>
    /// A virus scanner can hold a file that was just closed: a reader is no obstacle, and
    /// anything stricter gets a moment to let go. A live recording refuses this open too.
    /// </summary>
    private static FileStream OpenToEdit(string path)
    {
        const int attempts = 3;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
            }
            catch (IOException ex) when (attempt < attempts && ex is not FileNotFoundException)
            {
                Thread.Sleep(50);
            }
        }
    }
}
