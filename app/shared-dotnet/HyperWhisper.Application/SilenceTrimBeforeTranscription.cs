namespace HyperWhisper.PortableApplication.Audio;

/// <summary>
/// What <see cref="SilenceTrimBeforeTranscription.RunAsync"/> decided. <see cref="TranscriptionPath"/>
/// is the file to transcribe: the trimmed WAV when <see cref="TrimmedAudioPath"/> is set, the
/// original otherwise. <see cref="TranscriptionDurationSeconds"/> is that file's duration.
/// </summary>
public sealed record SilenceTrimOutcome(
    string TranscriptionPath,
    string? TrimmedAudioPath,
    double TranscriptionDurationSeconds,
    double OriginalDurationSeconds,
    string Reason)
{
    public bool WasTrimmed => TrimmedAudioPath is not null;
    public double SilenceRemovedSeconds => WasTrimmed ? OriginalDurationSeconds - TranscriptionDurationSeconds : 0;
}

/// <summary>
/// The "Remove silence before transcription" step of a batch transcription (macOS
/// <c>VADProcessingService.processAudioForTranscription</c>): skip it when the setting is off or
/// the audio is shorter than 30 s, run the trimmer, and keep its output only when it passes the
/// macOS checks. Every other outcome, including a failure, transcribes the original file. A
/// rejected trimmed file is deleted here. An accepted one is a scratch copy that belongs to the
/// caller, which deletes it once the transcription ends (it is not kept with the transcript).
/// </summary>
public sealed class SilenceTrimBeforeTranscription(PortableWaveVoiceActivityTrimmer trimmer)
{
    /// <summary>macOS <c>AudioConstants.vadMinimumDuration</c>.</summary>
    public const double MinimumDurationSeconds = 30.0;

    /// <summary>macOS <c>AudioConstants.minimumSilenceRemoved</c>: less than this is not worth a second file.</summary>
    public const double MinimumSilenceRemovedSeconds = 0.5;

    /// <summary>macOS <c>AudioConstants.minimumTrimmedDuration</c>: shorter means the trim went too far.</summary>
    public const double MinimumTrimmedDurationSeconds = 0.3;

    /// <summary>macOS <c>AudioConstants.minimumTrimmedFileSize</c>: a WAV this small is little more than a header.</summary>
    public const long MinimumTrimmedFileBytes = 5_000;

    /// <summary>macOS SilenceTrimmer: Silero's 30 ms speech pad plus its own 50 ms.</summary>
    public const int SpeechPaddingMilliseconds = 80;

    /// <summary>macOS SilenceTrimmer <c>mergeGapMs</c>: shorter pauses between speech stay in.</summary>
    public const int MergeGapMilliseconds = 200;

    private readonly PortableWaveVoiceActivityTrimmer _trimmer = trimmer ?? throw new ArgumentNullException(nameof(trimmer));

    /// <summary>
    /// The Windows trimmer: <paramref name="detector"/> (Silero in the app), the macOS segment
    /// shape, and the RIFF chunk walk NAudio's 46-byte WAV header needs.
    /// </summary>
    public static SilenceTrimBeforeTranscription Create(IVoiceActivityDetector detector) =>
        new(new PortableWaveVoiceActivityTrimmer(
            detector,
            minimumDurationSeconds: MinimumDurationSeconds,
            speechPaddingMilliseconds: SpeechPaddingMilliseconds,
            mergeGapMilliseconds: MergeGapMilliseconds,
            followRiffChunks: true));

    /// <param name="audioPath">The saved recording or import. Never modified or deleted.</param>
    /// <param name="durationSeconds">The duration the caller already knows (recording length or probe).</param>
    /// <param name="enabled">The user's "Remove silence before transcription" setting.</param>
    /// <param name="outputDirectory">Where the trimmed scratch WAV goes (an app-owned temp folder).</param>
    public async Task<SilenceTrimOutcome> RunAsync(
        string audioPath,
        double durationSeconds,
        bool enabled,
        string outputDirectory,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(audioPath);
        ArgumentException.ThrowIfNullOrEmpty(outputDirectory);
        SilenceTrimOutcome Original(string reason) => new(audioPath, null, durationSeconds, durationSeconds, reason);

        if (!enabled) return Original("vad.disabled");
        if (durationSeconds < MinimumDurationSeconds) return Original("vad.short_audio");

        VoiceActivityTrimResult trim;
        try
        {
            trim = await _trimmer.TrimAsync(audioPath, outputDirectory, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Original("vad.cancelled");
        }
        catch (Exception)
        {
            // Graceful degradation, as macOS: a trim that throws never fails the transcription.
            return Original("vad.failed");
        }
        if (!trim.WasTrimmed || trim.TrimmedAudioPath is null) return Original(trim.Reason);

        var trimmedPath = trim.TrimmedAudioPath;
        var original = CanonicalPcmWave.InspectAndRepair(audioPath, repair: false);
        var originalSeconds = original.IsSuccess ? original.Value!.DurationSeconds : durationSeconds;
        if (!original.IsSuccess && TryInspect(audioPath, out var located)) originalSeconds = located;
        var trimmed = CanonicalPcmWave.InspectAndRepair(trimmedPath, repair: false);
        var trimmedSeconds = trimmed.IsSuccess ? trimmed.Value!.DurationSeconds : 0;
        long trimmedBytes;
        try { trimmedBytes = new FileInfo(trimmedPath).Length; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { trimmedBytes = 0; }

        var reason = Validate(originalSeconds, trimmedSeconds, trimmed.IsSuccess && File.Exists(trimmedPath), trimmedBytes);
        if (reason is not null)
        {
            TryDelete(trimmedPath);
            return Original(reason);
        }
        return new(trimmedPath, trimmedPath, trimmedSeconds, originalSeconds, "vad.trimmed");
    }

    /// <summary>
    /// The macOS <c>validateTrimResult</c> checks, in its order. Null when the trimmed file is
    /// kept; otherwise the reason it is not.
    /// </summary>
    public static string? Validate(double originalSeconds, double trimmedSeconds, bool trimmedFileExists, long trimmedFileBytes)
    {
        if (originalSeconds - trimmedSeconds <= MinimumSilenceRemovedSeconds) return "vad.no_significant_silence";
        if (trimmedSeconds < MinimumTrimmedDurationSeconds) return "vad.trimmed_too_short";
        if (!trimmedFileExists || trimmedFileBytes <= MinimumTrimmedFileBytes) return "vad.trimmed_file_invalid";
        return null;
    }

    private static bool TryInspect(string path, out double seconds)
    {
        seconds = 0;
        try
        {
            using var stream = File.OpenRead(path);
            if (!PcmWaveChunkLocator.TryLocate(stream, out var info, out _)) return false;
            seconds = info!.DurationSeconds;
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// Deletes the trimmed scratch copy of <paramref name="outcome"/> once its transcription has
    /// ended, however it ended. Never touches the original and never throws. False when the copy
    /// could not be deleted (the caller logs it).
    /// </summary>
    public static bool DeleteTrimmedCopy(SilenceTrimOutcome? outcome)
    {
        return outcome?.TrimmedAudioPath is not { } path || TryDelete(path);
    }

    private static bool TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return false; }
    }
}
