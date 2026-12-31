using HyperWhisper.Models;

namespace HyperWhisper.Services;

/// <summary><see cref="CloudAudioFormatRecovery"/> with the app's converter, limits and errors.</summary>
internal static class CloudAudioFormatRecoverySetup
{
    private const int UnsupportedMediaType = 415;

    /// <param name="isMuse">Meta Muse behind HyperWhisper Cloud takes less than the Cloud itself.</param>
    internal static CloudAudioFormatRecovery Create(string providerName, bool isMuse = false)
    {
        var cloudLimit = CloudTranscriptionProvider.HyperWhisperCloud.GetMaxFileSizeBytes();
        return new CloudAudioFormatRecovery
        {
            IsRefusedFormat = ex => ex is TranscriptionException { HttpStatusCode: UnsupportedMediaType },
            ToWavAsync = async (path, cancellationToken) =>
            {
                LoggingService.Warn("HyperWhisper Cloud refused the audio format (415): making a WAV and sending it once more");
                var result = await FileTranscriptionService.ConvertToWhisperFormatAsync(path, cancellationToken);
                return result.IsSuccess ? result.Value : null;
            },
            Delete = FileTranscriptionService.DeleteTempFile,
            MaxBytes = isMuse ? CloudTranscriptionProvider.Meta.GetMaxFileSizeBytes() : cloudLimit,
            TooLarge = bytes => bytes <= cloudLimit ? null : new TranscriptionException(
                TranscriptionErrorCode.FileTooLarge,
                $"Audio file ({bytes / 1_048_576.0:F1} MB) exceeds {providerName}'s {cloudLimit / 1_048_576} MB limit",
                providerName),
        };
    }
}
