using System.Buffers.Binary;
using HyperWhisper.Data.Entities;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.Platform.Abstractions.Audio;
using HyperWhisper.PortableApplication.Persistence;
using HyperWhisper.PortableApplication.Transcription;

namespace HyperWhisper.PortableApplication.Audio;

public sealed record WavePcmInfo(int SampleRate, short Channels, short BitsPerSample, long DataLength)
{
    public int BlockAlign => Channels * (BitsPerSample / 8);
    public double DurationSeconds => DataLength / (double)(SampleRate * BlockAlign);
}

/// <summary>
/// Crash-recovery view of the canonical PCM WAV header: the shared reader and builder in
/// <see cref="PcmWaveHeader"/>, plus this path's own <c>audio_recovery.*</c> error codes and its
/// repair policy.
/// </summary>
public static class CanonicalPcmWave
{
    public const int HeaderSize = PcmWaveHeader.HeaderSize;

    /// <summary>The file could not be read, or not repaired as on a full disk. It says nothing about the audio.</summary>
    internal const string ReadFailedCode = "audio_recovery.read_failed";

    public static PlatformResult<WavePcmInfo> InspectAndRepair(string path, bool repair)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open,
                repair ? FileAccess.ReadWrite : FileAccess.Read, FileShare.Read);
            var status = PcmWaveHeader.TryRead(stream, out var header);
            switch (status)
            {
                case PcmWaveHeaderStatus.Valid:
                    break;
                case PcmWaveHeaderStatus.TruncatedHeader:
                    return PlatformResult<WavePcmInfo>.Failure("audio_recovery.truncated_header", "The WAV header is incomplete.");
                case PcmWaveHeaderStatus.UnsupportedFormat:
                    return PlatformResult<WavePcmInfo>.Failure("audio_recovery.unsupported_wave", "Only 16-bit PCM WAV audio can be recovered.");
                case PcmWaveHeaderStatus.NoCompleteSamples:
                    return PlatformResult<WavePcmInfo>.Failure("audio_recovery.empty_wave", "The recording contains no complete audio samples.");
                case PcmWaveHeaderStatus.TooLarge:
                    return PlatformResult<WavePcmInfo>.Failure("audio_recovery.wave_too_large", "The recording is too large to recover safely.");
                default:
                    return PlatformResult<WavePcmInfo>.Failure("audio_recovery.invalid_wave", "The file is not canonical PCM WAV audio.");
            }

            var actual = header!.DataLength;
            // Repair rewrites the header AND truncates to it, so it must only ever run on a file
            // whose header does not describe the file it is in. `DeclaredLengthsAgree` tolerates
            // a trailing RIFF chunk for exactly that reason: a valid `LIST` or `JUNK` chunk after
            // the audio is not a disagreement, and truncating one away is unrecoverable.
            if (!header.DeclaredLengthsAgree)
            {
                if (!repair)
                    return PlatformResult<WavePcmInfo>.Failure("audio_recovery.incomplete_header", "The WAV length header is incomplete.");
                stream.SetLength(HeaderSize + actual);
                PcmWaveHeader.Write(stream, header.SampleRate, header.Channels, header.BitsPerSample, actual);
                stream.Flush(flushToDisk: true);
            }
            return PlatformResult<WavePcmInfo>.Success(
                new(header.SampleRate, header.Channels, header.BitsPerSample, actual));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or OverflowException)
        {
            return PlatformResult<WavePcmInfo>.Failure(ReadFailedCode, "The recording could not be inspected safely.");
        }
    }

    public static void WriteHeader(Stream stream, WavePcmInfo info, long dataLength)
        => PcmWaveHeader.Write(stream, info.SampleRate, info.Channels, info.BitsPerSample, dataLength);
}

public sealed record CrashAudioRecoverySummary(int Recovered, int Quarantined, int Skipped);

/// <summary>
/// Brings recordings an earlier run left without a History row back as failed rows to retry. Pass the
/// app's start time as <c>recordedBeforeUtc</c>: a recording of this run is the workflow's, which may
/// still be recording or transcribing it, and recovering it too would give it a second row.
/// </summary>
public sealed class CrashAudioRecoveryService(
    IAppPaths paths,
    ITranscriptionHistoryStore history,
    Func<string?> activeRecordingPath,
    int maximumCandidates = 256,
    DateTime? recordedBeforeUtc = null)
{
    private readonly string _root = Path.GetFullPath(paths.RecordingsDirectory).TrimEnd(Path.DirectorySeparatorChar);
    private readonly ITranscriptionHistoryStore _history = history ?? throw new ArgumentNullException(nameof(history));
    private readonly Func<string?> _active = activeRecordingPath ?? throw new ArgumentNullException(nameof(activeRecordingPath));
    private readonly int _maximum = maximumCandidates is > 0 and <= 4096 ? maximumCandidates : throw new ArgumentOutOfRangeException(nameof(maximumCandidates));

    public async Task<CrashAudioRecoverySummary> RecoverAsync(CancellationToken cancellationToken = default)
    {
        // Not made here: the folder of an absent drive would become an ordinary folder on this disk.
        if (!Directory.Exists(_root)) return new(0, 0, 0);
        CreatePrivateDirectory(_root);
        var existing = _history is HistoryRepository repository
            ? (await repository.ListAsync(cancellationToken)).SelectMany(item => new[] { item.AudioFilePath, item.TrimmedAudioFilePath })
                .Where(item => item is not null).Select(item => Path.GetFullPath(item!)).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
        var active = NormalizeContained(_active());
        var recovered = 0;
        var quarantined = 0;
        var skipped = 0;
        var candidates = 0;
        foreach (var candidate in Directory.EnumerateFiles(_root, "recording-*.wav", SearchOption.TopDirectoryOnly)
                     .OrderBy(path => path, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var full = NormalizeContained(candidate);
            // A row may name the M4A copy of a recording that could not be deleted after it.
            if (full is null || full == active || existing.Contains(full)
                || existing.Contains(Path.ChangeExtension(full, ".m4a")) || IsSymlink(full)) { skipped++; continue; }
            var recordedAt = File.GetLastWriteTimeUtc(full);
            if (recordedAt >= recordedBeforeUtc) { skipped++; continue; }
            // Counts only recordings without a row, or many kept ones would hide the rest for good.
            if (++candidates > _maximum) break;
            var inspected = CanonicalPcmWave.InspectAndRepair(full, repair: true);
            if (inspected.IsFailure)
            {
                // It could not be read or repaired, as on a full disk. The next start tries again.
                if (inspected.Error!.Code == CanonicalPcmWave.ReadFailedCode) { skipped++; continue; }
                if (Quarantine(full)) quarantined++; else skipped++;
                continue;
            }
            // A repair writes the file. It keeps its date, so a refused row is not mistaken for a
            // recording of this run, and age cleanup still counts from the recording.
            try { File.SetLastWriteTimeUtc(full, recordedAt); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            var transcript = new Transcript
            {
                Text = "Recovered recording — retry transcription when ready",
                Status = TranscriptStatus.Failed,
                FailedReason = "The application closed before this recording could be transcribed.",
                Date = recordedAt,
                Duration = inspected.Value!.DurationSeconds,
                AudioFilePath = full,
                TranscriptionProvider = "Recovered audio",
            };
            try { await _history.AddAsync(transcript, cancellationToken); }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                // The store refuses writes. The files stay as they are for the next start, and the
                // rest of this start goes on.
                skipped++;
                break;
            }
            existing.Add(full);
            recovered++;
        }
        return new(recovered, quarantined, skipped);
    }

    private string? NormalizeContained(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            var full = Path.GetFullPath(path);
            return Path.GetDirectoryName(full) == _root ? full : null;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException) { return null; }
    }

    private static bool IsSymlink(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch { return true; }
    }

    private bool Quarantine(string path)
    {
        try
        {
            var directory = Path.Combine(_root, "quarantine");
            CreatePrivateDirectory(directory);
            var destination = Path.Combine(directory, $"recovery-{Guid.NewGuid():N}.wav");
            File.Move(path, destination);
            if (OperatingSystem.IsLinux()) File.SetUnixFileMode(destination, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return false; }
    }

    private static void CreatePrivateDirectory(string path)
    {
        Directory.CreateDirectory(path);
        if (OperatingSystem.IsLinux())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }
}

public interface IVoiceActivityDetector
{
    ValueTask ResetAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    ValueTask<PlatformResult<bool>> ContainsSpeechAsync(
        ReadOnlyMemory<float> mono16KhzPcm,
        CancellationToken cancellationToken = default);
}

/// <summary>Bounded PCM detector fallback when the packaged Silero runtime is unavailable.</summary>
public sealed class PcmEnergyVoiceActivityDetector(float rootMeanSquareThreshold = 0.012f) : IVoiceActivityDetector
{
    private readonly float _threshold = rootMeanSquareThreshold is > 0 and < 1
        ? rootMeanSquareThreshold : throw new ArgumentOutOfRangeException(nameof(rootMeanSquareThreshold));

    public ValueTask<PlatformResult<bool>> ContainsSpeechAsync(
        ReadOnlyMemory<float> mono16KhzPcm,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (mono16KhzPcm.Length is 0 or > 16000)
            return ValueTask.FromResult(PlatformResult<bool>.Failure("vad.window_invalid", "The VAD PCM window is invalid."));
        double energy = 0;
        foreach (var sample in mono16KhzPcm.Span) energy += sample * sample;
        return ValueTask.FromResult(PlatformResult<bool>.Success(
            Math.Sqrt(energy / mono16KhzPcm.Length) >= _threshold));
    }
}

public sealed record VoiceActivityTrimResult(string TranscriptionPath, string? TrimmedAudioPath, bool WasTrimmed, string Reason);

/// <summary>
/// Where the PCM payload of a 16-bit PCM WAV starts and how long it is, for files that are not
/// the canonical 44-byte layout <see cref="CanonicalPcmWave"/> reads. NAudio's
/// <c>WaveFileWriter</c> (every Windows recording and file-import conversion) writes an 18-byte
/// <c>fmt </c> chunk, so its payload starts at byte 46, and other writers add <c>LIST</c> or
/// <c>fact</c> chunks before <c>data</c>. This walks the RIFF chunks instead of assuming offsets.
/// </summary>
public static class PcmWaveChunkLocator
{
    public static bool TryLocate(Stream stream, out WavePcmInfo? info, out long dataOffset)
    {
        info = null;
        dataOffset = 0;
        if (!stream.CanSeek || stream.Length < 12) return false;
        Span<byte> head = stackalloc byte[12];
        stream.Position = 0;
        stream.ReadExactly(head);
        if (!head[..4].SequenceEqual("RIFF"u8) || !head[8..12].SequenceEqual("WAVE"u8)) return false;
        int sampleRate = 0;
        short channels = 0, bits = 0;
        var haveFormat = false;
        Span<byte> chunk = stackalloc byte[8];
        Span<byte> format = stackalloc byte[16];
        var position = 12L;
        while (position + 8 <= stream.Length)
        {
            stream.Position = position;
            stream.ReadExactly(chunk);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
            var body = position + 8;
            if (chunk[..4].SequenceEqual("fmt "u8))
            {
                if (size < 16 || body + 16 > stream.Length) return false;
                stream.ReadExactly(format);
                if (BinaryPrimitives.ReadUInt16LittleEndian(format) != 1) return false;
                channels = BinaryPrimitives.ReadInt16LittleEndian(format[2..]);
                sampleRate = BinaryPrimitives.ReadInt32LittleEndian(format[4..]);
                bits = BinaryPrimitives.ReadInt16LittleEndian(format[14..]);
                haveFormat = channels > 0 && sampleRate > 0 && bits is 8 or 16 or 24 or 32;
            }
            else if (chunk[..4].SequenceEqual("data"u8))
            {
                if (!haveFormat) return false;
                var available = stream.Length - body;
                // A writer that never finalized its header declares 0 (or 0xFFFFFFFF): the payload
                // then runs to the end of the file, as CanonicalPcmWave resolves it.
                long length = size == 0 || size > available ? available : size;
                var blockAlign = channels * (bits / 8);
                length -= length % blockAlign;
                if (length <= 0) return false;
                info = new WavePcmInfo(sampleRate, channels, bits, length);
                dataOffset = body;
                return true;
            }
            position = body + size + (size % 2);
        }
        return false;
    }
}

/// <summary>
/// Removes non-speech audio from a 16 kHz mono 16-bit PCM WAV before a batch transcription.
/// Speech is decided per 32 ms window by an <see cref="IVoiceActivityDetector"/>. With the
/// default zero padding and zero merge gap every non-speech window is dropped. A caller can ask
/// for the macOS SilenceTrimmer's shape instead: speech segments closer than
/// <paramref name="mergeGapMilliseconds"/> are merged (the pause between them is kept), and
/// every kept segment is widened by <paramref name="speechPaddingMilliseconds"/> on both sides.
/// <para>
/// By default (Linux) the input must be the canonical 44-byte-header WAV and everything after
/// the header is read as audio, exactly as before Windows used this class.
/// <paramref name="followRiffChunks"/> (Windows only) also accepts a WAV whose <c>data</c> chunk
/// is not at byte 44 (NAudio's 46-byte header, <c>LIST</c>/<c>fact</c> chunks), found by a RIFF
/// chunk walk, and reads only the <c>data</c> payload, never a trailing chunk.
/// </para>
/// </summary>
public sealed class PortableWaveVoiceActivityTrimmer(
    IVoiceActivityDetector detector,
    Func<bool>? enabled = null,
    double minimumDurationSeconds = 30,
    int maximumDurationSeconds = 7200,
    int speechPaddingMilliseconds = 0,
    int mergeGapMilliseconds = 0,
    bool followRiffChunks = false) : IBatchAudioPreprocessor
{
    private const int WindowSamples = 512;
    private const int SamplesPerMillisecond = 16;
    private readonly IVoiceActivityDetector _detector = detector ?? throw new ArgumentNullException(nameof(detector));
    private readonly Func<bool> _enabled = enabled ?? (() => true);
    // The detector remembers the audio before each window, so two files must not take turns in it.
    private readonly SemaphoreSlim _detecting = new(1, 1);
    private readonly int _paddingWindows = speechPaddingMilliseconds >= 0
        ? (int)Math.Ceiling(speechPaddingMilliseconds * SamplesPerMillisecond / (double)WindowSamples)
        : throw new ArgumentOutOfRangeException(nameof(speechPaddingMilliseconds));
    private readonly int _mergeGapWindows = mergeGapMilliseconds >= 0
        ? mergeGapMilliseconds * SamplesPerMillisecond / WindowSamples
        : throw new ArgumentOutOfRangeException(nameof(mergeGapMilliseconds));

    public async Task<BatchAudioPreprocessResult> PreprocessAsync(string path, CancellationToken cancellationToken = default)
    {
        if (!_enabled()) return new(path, null, "vad.disabled");
        var result = await TrimAsync(path, Path.GetDirectoryName(Path.GetFullPath(path))!, cancellationToken).ConfigureAwait(false);
        return new(result.TranscriptionPath, result.TrimmedAudioPath, result.Reason);
    }

    public async Task<VoiceActivityTrimResult> TrimAsync(string path, string outputDirectory, CancellationToken cancellationToken = default)
    {
        var inspected = CanonicalPcmWave.InspectAndRepair(path, repair: false);
        WavePcmInfo info;
        long dataOffset = CanonicalPcmWave.HeaderSize;
        if (inspected.IsSuccess)
        {
            info = inspected.Value!;
        }
        else if (followRiffChunks && inspected.Error!.Code == "audio_recovery.invalid_wave"
                 && TryLocateChunks(path, out var located, out var offset))
        {
            info = located!;
            dataOffset = offset;
        }
        else
        {
            return new(path, null, false, inspected.Error!.Code);
        }
        if (info.SampleRate != 16000 || info.Channels != 1 || info.BitsPerSample != 16)
            return new(path, null, false, "vad.unsupported_format");
        if (info.DurationSeconds < minimumDurationSeconds) return new(path, null, false, "vad.short_audio");
        if (info.DurationSeconds > maximumDurationSeconds) return new(path, null, false, "vad.audio_too_long");

        var output = Path.Combine(Path.GetFullPath(outputDirectory), $"vad-{Guid.NewGuid():N}.wav");
        try
        {
            Directory.CreateDirectory(outputDirectory);
            if (OperatingSystem.IsLinux())
                File.SetUnixFileMode(outputDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            using var input = File.OpenRead(path);
            // Linux (the default) reads to the end of the file, as it always has.
            var dataEnd = followRiffChunks ? dataOffset + info.DataLength : input.Length;
            var bytes = new byte[WindowSamples * 2];
            var samples = new float[WindowSamples];

            // Pass 1: one speech decision per window, in order, so a stateful detector (Silero)
            // sees the stream exactly as before.
            var speechWindows = new List<bool>();
            input.Position = dataOffset;
            await _detecting.WaitAsync(cancellationToken);
            try
            {
                await _detector.ResetAsync(cancellationToken);
                while (input.Position < dataEnd)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var count = await ReadWindowAsync(input, bytes, dataEnd, cancellationToken);
                    if (count <= 0) break;
                    for (var index = 0; index < count / 2; index++)
                        samples[index] = BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(index * 2, 2)) / 32768f;
                    var speech = await _detector.ContainsSpeechAsync(samples.AsMemory(0, count / 2), cancellationToken);
                    if (speech.IsFailure) return Fallback(speech.Error!.Code);
                    speechWindows.Add(speech.Value == true);
                }
            }
            finally { _detecting.Release(); }
            if (!speechWindows.Contains(true)) return Fallback("vad.no_speech");
            var keep = KeptWindows(speechWindows, _paddingWindows, _mergeGapWindows);

            // Pass 2: copy the kept windows.
            var outputOptions = new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.Read,
                Options = FileOptions.WriteThrough,
            };
            if (OperatingSystem.IsLinux())
                outputOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            long written = 0;
            // Closed before any Fallback: Windows cannot delete a file that is still open.
            await using (var destination = new FileStream(output, outputOptions))
            {
                destination.Position = CanonicalPcmWave.HeaderSize;
                input.Position = dataOffset;
                for (var window = 0; window < keep.Length; window++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var count = await ReadWindowAsync(input, bytes, dataEnd, cancellationToken);
                    if (count <= 0) break;
                    if (!keep[window]) continue;
                    await destination.WriteAsync(bytes.AsMemory(0, count), cancellationToken);
                    written += count;
                }
                if (written > 0)
                {
                    CanonicalPcmWave.WriteHeader(destination, info, written);
                    await destination.FlushAsync(cancellationToken);
                }
            }
            if (written == 0) return Fallback("vad.no_speech");
            return new(output, output, true, "vad.trimmed");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return Fallback("vad.cancelled"); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return Fallback("vad.failed"); }

        VoiceActivityTrimResult Fallback(string reason)
        {
            try { if (File.Exists(output)) File.Delete(output); } catch { }
            return new(path, null, false, reason);
        }
    }

    /// <summary>
    /// The windows to keep: every speech window, the pauses of at most
    /// <paramref name="mergeGapWindows"/> between two speech windows, and
    /// <paramref name="paddingWindows"/> on each side of every kept run.
    /// </summary>
    internal static bool[] KeptWindows(IReadOnlyList<bool> speech, int paddingWindows, int mergeGapWindows)
    {
        var keep = new bool[speech.Count];
        var lastSpeech = -1;
        for (var index = 0; index < speech.Count; index++)
        {
            if (!speech[index]) continue;
            var gap = lastSpeech < 0 ? int.MaxValue : index - lastSpeech - 1;
            if (gap > 0 && gap <= mergeGapWindows)
                for (var fill = lastSpeech + 1; fill < index; fill++) keep[fill] = true;
            keep[index] = true;
            lastSpeech = index;
        }
        if (paddingWindows == 0) return keep;
        var padded = (bool[])keep.Clone();
        for (var index = 0; index < keep.Length; index++)
        {
            if (!keep[index]) continue;
            var from = Math.Max(0, index - paddingWindows);
            var to = Math.Min(keep.Length - 1, index + paddingWindows);
            for (var fill = from; fill <= to; fill++) padded[fill] = true;
        }
        return padded;
    }

    private static bool TryLocateChunks(string path, out WavePcmInfo? info, out long dataOffset)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return PcmWaveChunkLocator.TryLocate(stream, out info, out dataOffset);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            info = null;
            dataOffset = 0;
            return false;
        }
    }

    /// <summary>One full window (fewer bytes only at the end of the payload), whole samples only.</summary>
    private static async Task<int> ReadWindowAsync(Stream input, byte[] buffer, long dataEnd, CancellationToken cancellationToken)
    {
        var wanted = (int)Math.Min(buffer.Length, dataEnd - input.Position);
        if (wanted <= 0) return 0;
        var count = await input.ReadAtLeastAsync(buffer.AsMemory(0, wanted), wanted, throwOnEndOfStream: false, cancellationToken);
        return count - count % 2;
    }
}
