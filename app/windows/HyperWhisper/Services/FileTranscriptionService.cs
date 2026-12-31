using System.IO;
using System.Runtime.InteropServices;
using NAudio.MediaFoundation;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using HyperWhisper.Data.Entities;
using HyperWhisper.Localization;
using HyperWhisper.Models;
using HyperWhisper.Utilities;

namespace HyperWhisper.Services;

/// <summary>
/// FILE TRANSCRIPTION SERVICE
///
/// Handles validation and conversion of audio and video files for transcription.
/// Local providers get a 16kHz mono WAV (Whisper requirement). Cloud providers get WAV, MP3
/// and M4A as they are, and a 16kHz mono MP3 made from any other type.
///
/// SUPPORTED FORMATS (<see cref="SupportedAudioFiles"/>):
/// - WAV, AIFF - read by NAudio itself
/// - MP3, M4A, FLAC - decoded by Media Foundation
/// - OGG and OPUS (Vorbis or Opus in Ogg) - decoded by <see cref="OggWaveStream"/>
/// - MP4, MOV, M4V - the audio track, decoded by Media Foundation
///
/// NAudio PIPELINE:
/// AudioFileDecoder → MonoFoldSampleProvider → WdlResamplingSampleProvider → WaveFileWriter
/// (16-bit PCM) or MediaFoundationEncoder (MP3)
/// </summary>
public static class FileTranscriptionService
{
    // =========================================================================
    // CONSTANTS
    // =========================================================================

    /// <summary>
    /// Whisper requires 16kHz sample rate for optimal performance.
    /// </summary>
    private const int WhisperSampleRate = 16000;

    /// <summary>
    /// Supported file extensions, all read by <see cref="AudioFileDecoder"/>.
    /// </summary>
    public static readonly string[] SupportedExtensions = SupportedAudioFiles.Extensions;

    /// <summary>
    /// File filter string for OpenFileDialog.
    /// </summary>
    public static string FileFilter => SupportedAudioFiles.DialogFilter;

    /// <summary>
    /// Shown for a 0-byte file. NAudio says "Unable to read beyond the end of the stream" (#1452).
    /// </summary>
    internal static string EmptyFileMessage => Loc.S("errors.fileEmpty");

    /// <summary>
    /// Shown for a file the decoders reject: a truncated or corrupt WAV, or a non-audio file
    /// with an audio extension. NAudio and Media Foundation word it as "Not a WAVE file - no
    /// RIFF header" or "The byte stream type of the given URL is unsupported" (#1452).
    /// </summary>
    internal static string UnreadableAudioMessage => Loc.S("errors.fileUnreadable");

    /// <summary>Shown for a video that has no audio track (the Mac's wording).</summary>
    internal static string VideoNoAudioMessage => Loc.S("errors.videoNoAudio");

    /// <summary>
    /// MF_E_INVALIDSTREAMNUMBER: the file opened as media but has no audio stream.
    /// </summary>
    private const int NoAudioStreamError = unchecked((int)0xC00D36B3);

    /// <summary>
    /// FACILITY_MF: every Media Foundation error HRESULT is 0xC00Dxxxx.
    /// </summary>
    private const int MediaFoundationErrorMask = unchecked((int)0xFFFF0000);
    private const int MediaFoundationErrorPrefix = unchecked((int)0xC00D0000);

    // =========================================================================
    // PUBLIC METHODS
    // =========================================================================

    /// <summary>
    /// Converts an audio file to 16kHz mono 16-bit PCM WAV format required by local providers.
    ///
    /// BEHAVIOR:
    /// - If file is already 16kHz mono 16-bit PCM WAV: returns original path (no conversion)
    /// - Otherwise: converts to temp file and returns new path
    ///
    /// CONVERSION PIPELINE:
    /// 1. AudioFileDecoder - Reads any supported format; an Extensible PCM/float WAV without ACM
    /// 2. AudioFileDecoder.ToMono - Averages any channel count down to mono
    /// 3. WdlResamplingSampleProvider - Resamples to 16kHz if needed
    /// 4. WaveFileWriter - Writes 16kHz mono 16-bit PCM WAV to temp file
    ///
    /// RESULT PATTERN:
    /// Returns Result&lt;string&gt; with:
    /// - Success: Path to 16kHz mono WAV (original or converted)
    /// - Failure: Error message for unsupported format or conversion failure
    /// </summary>
    /// <param name="inputPath">Path to the audio file to convert</param>
    /// <returns>Result with path to 16kHz mono WAV file</returns>
    public static Task<Result<string>> ConvertToWhisperFormatAsync(
        string inputPath,
        CancellationToken cancellationToken = default) =>
        ConvertAsync(inputPath, ".wav", WriteWaveFile16Cancellable, cancellationToken);

    /// <summary>
    /// Makes the file a cloud Mode uploads for a type <see cref="SupportedAudioFiles.IsConvertedForUpload"/>
    /// names: a temporary 16kHz mono MP3, the one format every provider takes. The caller
    /// owns the file. An MP3 over <paramref name="maxBytes"/> is deleted and refused with
    /// errors.fileTooLarge; the source's own size does not count.
    /// </summary>
    public static async Task<Result<string>> ConvertToUploadMp3Async(
        string inputPath,
        long maxBytes,
        CancellationToken cancellationToken = default)
    {
        var result = await ConvertAsync(inputPath, ".mp3", WriteMp3Cancellable, cancellationToken);
        if (result.IsFailure || new FileInfo(result.Value!).Length <= maxBytes)
        {
            return result;
        }

        LoggingService.Warn($"FileTranscriptionService: Extracted audio is over the provider's {maxBytes:N0} byte limit");
        DeleteTempFile(result.Value!);
        return Result<string>.Failure(Loc.S("errors.fileTooLarge", ByteSizeFormatter.FormatDecimal(maxBytes)));
    }

    /// <summary>
    /// The size a picked file is refused at. A type that is converted first has no limit of
    /// its own: a large video can hold little audio, so the converted file is measured
    /// instead (as on macOS).
    /// </summary>
    internal static long MaxSourceBytes(string path, long limit) =>
        SupportedAudioFiles.IsConvertedForUpload(path) ? long.MaxValue : limit;

    /// <summary>Whether <paramref name="mode"/> runs on Meta Muse, which takes only a 16kHz mono WAV.</summary>
    internal static bool RequiresMuseNormalization(Mode mode) =>
        mode.ProviderType?.Equals("cloud", StringComparison.OrdinalIgnoreCase) == true
        // A blank CloudProvider is HyperWhisper Cloud (issue #1521).
        && ((CloudTranscriptionProviderExtensions.FromModeCloudProvider(mode.CloudProvider)
                == CloudTranscriptionProvider.HyperWhisperCloud
             && string.Equals(mode.CloudAccuracyTier, "metaMuse", StringComparison.OrdinalIgnoreCase))
            || string.Equals(mode.CloudProvider, "meta", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Whether a History retry on <paramref name="mode"/> must turn a saved file that is not
    /// a WAV (the MP3 made from a video) into one: Muse and the Parakeet daemon read only
    /// WAV. Whisper decodes the file itself, and the other cloud providers take it.
    /// </summary>
    internal static bool RetryNeedsWav(Mode mode, string audioPath) =>
        !string.Equals(Path.GetExtension(audioPath), ".wav", StringComparison.OrdinalIgnoreCase)
        && (RequiresMuseNormalization(mode)
            || (mode.ProviderType != "cloud" && mode.LocalEngine == "parakeet"));

    private static async Task<Result<string>> ConvertAsync(
        string inputPath,
        string outputExtension,
        Action<string, ISampleProvider, CancellationToken> write,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // GUARD CLAUSE: Validate file exists
        if (!File.Exists(inputPath))
        {
            LoggingService.Error($"FileTranscriptionService: File not found - {LoggingService.DescribePath(inputPath)}");
            return Result<string>.Failure($"File not found: {inputPath}");
        }

        // GUARD CLAUSE: Validate file extension
        var extension = Path.GetExtension(inputPath).ToLowerInvariant();
        if (!SupportedExtensions.Contains(extension))
        {
            LoggingService.Warn("FileTranscriptionService: Unsupported format");
            return Result<string>.Failure($"Unsupported audio format: {extension}. Please use WAV, MP3, M4A, FLAC, AIFF, OGG, OPUS, MP4, MOV, or M4V.");
        }

        // GUARD CLAUSE: An empty file holds no audio
        if (new FileInfo(inputPath).Length == 0)
        {
            LoggingService.Warn($"FileTranscriptionService: File is empty - {LoggingService.DescribePath(inputPath)}");
            return Result<string>.Failure(EmptyFileMessage);
        }

        try
        {
            // Run conversion on background thread to avoid blocking UI
            return await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (outputExtension == ".wav" && IsAlready16KhzMonoPcmWav(inputPath))
                {
                    LoggingService.Debug($"FileTranscriptionService: File already in correct format - {LoggingService.DescribePath(inputPath)}");
                    return Result<string>.Success(inputPath);
                }

                // AudioFileDecoder, not AudioFileReader: a WAVE_FORMAT_EXTENSIBLE PCM or
                // float WAV (every ffmpeg WAV with more than two channels) would go to ACM
                // and fail with "NoDriver calling acmFormatSuggest" (#1450).
                using var reader = AudioFileDecoder.Open(inputPath);
                cancellationToken.ThrowIfCancellationRequested();

                // CONVERSION NEEDED: Create temp file for converted audio
                var tempPath = Path.Combine(Path.GetTempPath(), $"hyperwhisper_converted_{Guid.NewGuid()}{outputExtension}");
                LoggingService.Info($"FileTranscriptionService: Converting {LoggingService.DescribePath(inputPath)} " +
                                   $"(from {reader.WaveFormat.SampleRate}Hz {reader.WaveFormat.Channels}ch " +
                                   $"to {WhisperSampleRate}Hz mono)");

                try
                {
                    // STEP 1: Fold to mono by averaging every channel. NAudio's ToMono()
                    // handles exactly two channels and throws on a 5.1 file.
                    ISampleProvider sampleProvider = AudioFileDecoder.ToMono(reader.Samples);

                    // STEP 2: Resample to 16kHz if needed
                    if (reader.WaveFormat.SampleRate != WhisperSampleRate)
                    {
                        sampleProvider = new WdlResamplingSampleProvider(sampleProvider, WhisperSampleRate);
                    }

                    // STEP 3: Write the 16kHz mono 16-bit PCM WAV, or the MP3
                    write(tempPath, sampleProvider, cancellationToken);

                    LoggingService.Info($"FileTranscriptionService: Conversion complete - {LoggingService.DescribePath(tempPath)}");
                    return Result<string>.Success(tempPath);
                }
                catch
                {
                    // Clean up temp file on conversion failure
                    DeleteTempFile(tempPath);
                    throw; // Re-throw to be caught by outer try-catch
                }
            }, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            LoggingService.Info("FileTranscriptionService: Conversion cancelled");
            throw;
        }
        catch (Exception ex) when (IsVideoWithoutAudio(inputPath, ex))
        {
            LoggingService.Warn("FileTranscriptionService: Video has no audio track");
            return Result<string>.Failure(VideoNoAudioMessage, ex);
        }
        catch (Exception ex) when (IsUnreadableAudio(ex))
        {
            LoggingService.Warn($"FileTranscriptionService: File is not readable audio - {ex.GetType().Name}");
            return Result<string>.Failure(UnreadableAudioMessage, ex);
        }
        catch (Exception ex)
        {
            LoggingService.Error($"FileTranscriptionService: Conversion failed - {ex.GetType().Name}", ex);
            return Result<string>.Failure($"Failed to convert audio file: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// True when <paramref name="ex"/> says the file's bytes are not audio the decoders can
    /// read, as opposed to a fault of the machine (a locked file, a full disk, a missing
    /// codec driver), whose own message stays the clearer one.
    /// </summary>
    internal static bool IsUnreadableAudio(Exception ex) => ex switch
    {
        // A WAV cut off inside its header (WaveFileReader).
        EndOfStreamException => true,
        // "Not a WAVE file - no RIFF header", "Invalid WAV file - No fmt chunk found".
        FormatException => true,
        // Mp3FileReader: "Invalid MP3 file - no MP3 Frames Detected".
        InvalidDataException => true,
        // Media Foundation, e.g. MF_E_UNSUPPORTED_BYTESTREAM_TYPE (0xC00D36C4) for a text file named .mp3.
        COMException com => (com.HResult & MediaFoundationErrorMask) == MediaFoundationErrorPrefix,
        _ => false,
    };

    /// <summary>
    /// True for a video that opened but has no audio track. A file that is not a video at
    /// all fails with another code and stays <see cref="UnreadableAudioMessage"/>.
    /// </summary>
    internal static bool IsVideoWithoutAudio(string path, Exception ex) =>
        ex is COMException { HResult: NoAudioStreamError } && SupportedAudioFiles.IsVideo(path);

    /// <summary>
    /// Deletes a temporary file. Media Foundation can hold a cancelled encode's file for a
    /// moment after its writer is released, so a locked file is tried again.
    /// </summary>
    internal static void DeleteTempFile(string path)
    {
        const int attempts = 20;
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            try
            {
                File.Delete(path);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt == attempts)
                {
                    LoggingService.Warn($"FileTranscriptionService: Could not delete a temporary file - {ex.GetType().Name}");
                    return;
                }

                Thread.Sleep(50);
            }
        }
    }

    private static void WriteMp3Cancellable(
        string outputPath,
        ISampleProvider sampleProvider,
        CancellationToken cancellationToken)
    {
        var source = new CancellableWaveProvider(new SampleToWaveProvider16(sampleProvider), cancellationToken);
        try
        {
            // Not shut down afterwards: see StorageService.TryConvertWavToM4A.
            MediaFoundationApi.Startup();
            // 192 kbps is NAudio's request; the closest a 16kHz mono MP3 gets is about 48.
            MediaFoundationEncoder.EncodeToMp3(source, outputPath);
        }
        catch (COMException ex) when (source.HasAudio && !source.ReadFailed)
        {
            // The encoder failed, not the user's file: keep it out of IsUnreadableAudio.
            throw new InvalidOperationException(ex.Message, ex);
        }

        if (!source.HasAudio)
        {
            throw new InvalidDataException("The file holds no audio samples");
        }

        cancellationToken.ThrowIfCancellationRequested();
    }

    /// <summary>
    /// The encoder has no cancel of its own. It pulls a few seconds of audio at a time
    /// through <see cref="Read"/>, and an exception there unwinds it.
    /// </summary>
    private sealed class CancellableWaveProvider(IWaveProvider source, CancellationToken cancellationToken) : IWaveProvider
    {
        public WaveFormat WaveFormat => source.WaveFormat;

        public bool HasAudio { get; private set; }

        /// <summary>True when decoding the source threw, rather than the encoder.</summary>
        public bool ReadFailed { get; private set; }

        public int Read(byte[] buffer, int offset, int count)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var read = source.Read(buffer, offset, count);
                HasAudio |= read > 0;
                return read;
            }
            catch
            {
                ReadFailed = true;
                throw;
            }
        }
    }

    private static void WriteWaveFile16Cancellable(
        string outputPath,
        ISampleProvider sampleProvider,
        CancellationToken cancellationToken)
    {
        var waveProvider = new SampleToWaveProvider16(sampleProvider);
        using var writer = new WaveFileWriter(outputPath, waveProvider.WaveFormat);

        var bufferSize = Math.Max(waveProvider.WaveFormat.AverageBytesPerSecond / 10, waveProvider.WaveFormat.BlockAlign);
        bufferSize -= bufferSize % waveProvider.WaveFormat.BlockAlign;
        var buffer = new byte[bufferSize];

        int bytesRead;
        while ((bytesRead = waveProvider.Read(buffer, 0, buffer.Length)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            writer.Write(buffer, 0, bytesRead);
        }

        cancellationToken.ThrowIfCancellationRequested();
    }

    private static bool IsAlready16KhzMonoPcmWav(string inputPath)
    {
        if (!string.Equals(Path.GetExtension(inputPath), ".wav", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            using var reader = new WaveFileReader(inputPath);
            return reader.WaveFormat.SampleRate == WhisperSampleRate &&
                   reader.WaveFormat.Channels == 1 &&
                   reader.WaveFormat.Encoding == WaveFormatEncoding.Pcm &&
                   reader.WaveFormat.BitsPerSample == 16;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Gets the duration of an audio file in seconds.
    /// Uses AudioFileDecoder (NAudio's AudioFileReader, plus Extensible PCM/float WAVs).
    ///
    /// RESULT PATTERN:
    /// Returns Result&lt;double&gt; with:
    /// - Success: Duration in seconds
    /// - Failure: Error message if file can't be read
    /// </summary>
    /// <param name="filePath">Path to the audio file</param>
    /// <returns>Result with duration in seconds</returns>
    public static Result<double> GetAudioDuration(string filePath)
    {
        // GUARD CLAUSE: Validate file exists
        if (!File.Exists(filePath))
        {
            LoggingService.Error($"FileTranscriptionService: Cannot get duration - file not found: {LoggingService.DescribePath(filePath)}");
            return Result<double>.Failure($"File not found: {filePath}");
        }

        try
        {
            using var reader = AudioFileDecoder.Open(filePath);
            double duration = reader.TotalTime.TotalSeconds;
            LoggingService.Debug($"FileTranscriptionService: Audio duration = {duration:F2}s");
            return Result<double>.Success(duration);
        }
        catch (Exception ex)
        {
            LoggingService.Error($"FileTranscriptionService: Failed to read duration - {ex.GetType().Name}", ex);
            return Result<double>.Failure($"Failed to read audio duration: {ex.Message}", ex);
        }
    }

}
