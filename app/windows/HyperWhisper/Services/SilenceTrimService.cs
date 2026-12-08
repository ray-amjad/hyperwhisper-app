// SILENCE TRIM SERVICE
// Windows half of "Remove silence before transcription" (macOS VADProcessingService).
//
// The decision and the trim live in HyperWhisper.Application
// (SilenceTrimBeforeTranscription + PortableWaveVoiceActivityTrimmer), where the portable
// tests cover them. This wrapper reads the setting, moves the work off the dispatcher and logs.
//
// Detector: PcmEnergyVoiceActivityDetector (RMS per 32 ms window). macOS runs Silero; the
// Parakeet daemon's silero_vad.onnx is deliberately not used here.
//
// Runs for batch recordings, file imports and History retries only. Streaming sessions are
// never trimmed, as on macOS.

using HyperWhisper.PortableApplication.Audio;

namespace HyperWhisper.Services;

public static class SilenceTrimService
{
    private static readonly SilenceTrimBeforeTranscription Trimmer = SilenceTrimBeforeTranscription.CreateDefault();

    /// <summary>
    /// Trims <paramref name="audioPath"/> when the setting is on and the audio qualifies. Never
    /// throws (a cancelled token returns the original; the caller checks the token after). The
    /// trimmed WAV is written next to the original, so it sits in the recordings folder the
    /// History delete and auto-delete sweep already clean, and it belongs to the caller: record
    /// it on the transcript's <c>TrimmedAudioFilePath</c> or delete it.
    /// </summary>
    /// <param name="context">Call-site label for the log ("Recording", "FileImport", "Retry").</param>
    /// <param name="enabled">The setting; null reads <see cref="SettingsService.EnableVAD"/>.</param>
    public static async Task<SilenceTrimOutcome> TrimForTranscriptionAsync(
        string audioPath,
        double durationSeconds,
        string context,
        CancellationToken cancellationToken,
        bool? enabled = null)
    {
        var isEnabled = enabled ?? SettingsService.Instance.EnableVAD;
        if (!isEnabled || durationSeconds < SilenceTrimBeforeTranscription.MinimumDurationSeconds)
        {
            // The common case (short dictations): decided without leaving the calling thread.
            return await Trimmer.RunAsync(audioPath, durationSeconds, isEnabled, cancellationToken: cancellationToken)
                .ConfigureAwait(true);
        }

        SilenceTrimOutcome outcome;
        try
        {
            // Off the dispatcher: the trimmer reads the whole file twice.
            outcome = await Task.Run(
                () => Trimmer.RunAsync(audioPath, durationSeconds, isEnabled, cancellationToken: cancellationToken),
                CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            LoggingService.Warn($"[{context}] VAD: trim failed, using the original audio: {ex.Message}");
            return new SilenceTrimOutcome(audioPath, null, durationSeconds, durationSeconds, "vad.failed");
        }

        if (outcome.WasTrimmed)
        {
            LoggingService.Info($"[{context}] VAD trimmed {outcome.SilenceRemovedSeconds:F1}s of silence " +
                $"(original: {outcome.OriginalDurationSeconds:F1}s -> trimmed: {outcome.TranscriptionDurationSeconds:F1}s)");
        }
        else
        {
            LoggingService.Info($"[{context}] VAD kept the original audio ({outcome.Reason}, {durationSeconds:F1}s)");
        }
        return outcome;
    }
}
