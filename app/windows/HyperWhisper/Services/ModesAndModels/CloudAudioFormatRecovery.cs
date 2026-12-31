using System.IO;
using System.Runtime.ExceptionServices;

namespace HyperWhisper.Services;

/// <summary>
/// HTTP 415 from HyperWhisper Cloud: the speech service behind it cannot read this file type.
/// The audio is made into a 16 kHz mono WAV and sent once more (macOS CloudAudioFormatRecovery).
/// </summary>
internal sealed class CloudAudioFormatRecovery
{
    internal const string WavContentType = "audio/wav";

    /// <summary>True for the refusal of the file type.</summary>
    internal required Func<Exception, bool> IsRefusedFormat { get; init; }

    /// <summary>Makes the WAV: its path, the input path when it already is one, or null when it cannot.</summary>
    internal required Func<string, CancellationToken, Task<string?>> ToWavAsync { get; init; }

    internal required Action<string> Delete { get; init; }

    /// <summary>The most this route takes.</summary>
    internal required long MaxBytes { get; init; }

    /// <summary>The error for a WAV over the limit, or null to keep the refusal.</summary>
    internal required Func<long, Exception?> TooLarge { get; init; }

    /// <param name="send">Sends a file. The content type is null for the file as it came.</param>
    internal async Task<T> SendAsync<T>(
        string audioPath, Func<string, string?, Task<T>> send, CancellationToken cancellationToken)
    {
        ExceptionDispatchInfo refusal;
        try
        {
            return await send(audioPath, null);
        }
        catch (Exception ex) when (IsRefusedFormat(ex))
        {
            refusal = ExceptionDispatchInfo.Capture(ex);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var wav = await ToWavAsync(audioPath, cancellationToken);
        var isOwnFile = wav != null && !string.Equals(wav, audioPath, StringComparison.OrdinalIgnoreCase);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!isOwnFile) refusal.Throw();

            var bytes = new FileInfo(wav!).Length;
            if (bytes > MaxBytes)
            {
                if (TooLarge(bytes) is { } tooLarge) throw tooLarge;
                refusal.Throw();
            }

            return await send(wav!, WavContentType);
        }
        finally
        {
            if (isOwnFile) Delete(wav!);
        }
    }
}
