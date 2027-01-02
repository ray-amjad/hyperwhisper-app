// TRANSCRIPTION RETRY HANDLER
// Handles retry-specific concerns for failed transcriptions in History view.
//
// RESPONSIBILITIES:
// - Validate retry eligibility
// - Manage retry status and count
// - Update transcript entity with results
// - Delegate actual transcription to orchestrator
//
// DESIGN:
// - Receives TranscriptViewModel for UI state updates
// - Returns TranscriptionResult for flexibility
// - Handles both cloud and local retries
// - Uses the shared TranscriptionRuntime orchestrator and local providers;
//   tests pass the transcription and History save as delegates (#1037)

using System.Collections.Concurrent;
using System.IO;
using NAudio.Wave;
using HyperWhisper.Data.Entities;
using HyperWhisper.Models;
using HyperWhisper.PortableApplication.Audio;
using HyperWhisper.ViewModels;
using HyperWhisper.Services.Onboarding;

namespace HyperWhisper.Services.Transcription;

/// <summary>
/// Handler for retry transcription operations from the History view.
/// Manages the full retry lifecycle: validation, transcription, and entity updates.
/// </summary>
public class TranscriptionRetryHandler : IDisposable
{
    // =========================================================================
    // DEPENDENCIES
    // =========================================================================

    /// <summary>
    /// The orchestrator's <c>TranscribeAsync</c>, as the retry calls it: audio path,
    /// mode, vocabulary, local provider, application context, token, recording ID.
    /// </summary>
    internal delegate Task<TranscriptionResult> TranscribeAudio(
        string audioPath,
        Mode mode,
        IReadOnlyList<string>? vocabulary,
        ITranscriptionProvider? localTranscriptionProvider,
        ApplicationContext? applicationContext,
        CancellationToken cancellationToken,
        Guid? recordingId);

    // History creates a new handler on each visit. Keep the live row until the
    // retry finishes so a reopened page observes its progress and final state.
    private static readonly ConcurrentDictionary<Guid, TranscriptViewModel> ActiveRetries = new();

    internal static IReadOnlyDictionary<Guid, TranscriptViewModel> SnapshotActiveRetries() =>
        new Dictionary<Guid, TranscriptViewModel>(ActiveRetries);

    private readonly TranscribeAudio _transcribe;
    private readonly TranscriptionService _localTranscriptionService;
    private readonly WhisperModelService _modelService;
    private readonly ParakeetTranscriptionService _parakeetTranscriptionService;
    private readonly ParakeetModelService _parakeetModelService;
    private readonly Action<Transcript> _saveTranscript;
    private readonly Action<Guid, Guid>? _saveRecordingId;
    private bool _disposed;

    // =========================================================================
    // CONSTRUCTOR
    // =========================================================================

    public TranscriptionRetryHandler()
        : this(TranscribeWith(TranscriptionRuntime.Orchestrator), SaveTo(HistoryService.Instance),
            HistoryService.Instance.SaveRecordingId)
    {
    }

    /// <summary>
    /// Test seam (#1037): the I/O edges of a retry, the transcription and the History
    /// saves (the row, a new recording ID), as plain delegates. The local providers stay the shared ones.
    /// </summary>
    internal TranscriptionRetryHandler(
        TranscribeAudio transcribe,
        Action<Transcript> saveTranscript,
        Action<Guid, Guid>? saveRecordingId = null)
    {
        _saveRecordingId = saveRecordingId;
        _transcribe = transcribe ?? throw new ArgumentNullException(nameof(transcribe));
        _saveTranscript = saveTranscript ?? throw new ArgumentNullException(nameof(saveTranscript));

        // The local transcription primitives come from TranscriptionRuntime
        // so the History retry path shares the same loaded model the GUI
        // and Local API see. Otherwise a retry on an <32GB box would force
        // a third Whisper instance + native load.
        _localTranscriptionService = TranscriptionRuntime.LocalProvider;
        _modelService = new WhisperModelService();
        _parakeetTranscriptionService = TranscriptionRuntime.ParakeetProvider;
        _parakeetModelService = new ParakeetModelService();

        LoggingService.Info("TranscriptionRetryHandler: Initialized");
    }

    internal static TranscribeAudio TranscribeWith(TranscriptionOrchestrator orchestrator) =>
        (audioPath, mode, vocabulary, localProvider, applicationContext, cancellationToken, recordingId) =>
            orchestrator.TranscribeAsync(
                audioPath,
                mode,
                vocabulary: vocabulary,
                localTranscriptionProvider: localProvider,
                applicationContext: applicationContext,
                cancellationToken: cancellationToken,
                recordingId: recordingId);

    private static Action<Transcript> SaveTo(HistoryService historyService) =>
        transcript => historyService.UpdateTranscript(transcript);

    // =========================================================================
    // PUBLIC API
    // =========================================================================

    /// <summary>The row stays visible while busy, but cannot start a second retry.</summary>
    public bool CanRetry(TranscriptViewModel? transcript) =>
        transcript != null && !ActiveRetries.ContainsKey(transcript.Id) && transcript.CanRetry;

    /// <summary>
    /// Retries transcription for a failed transcript.
    /// Updates the transcript entity and view model with results.
    /// </summary>
    /// <param name="transcript">The transcript view model to retry.</param>
    /// <param name="mode">Mode to use for retry (may differ from original).</param>
    /// <param name="cancellationToken">
    /// Cancelled when another file job replaces this retry. The row then stays exactly as it
    /// was, whatever the cancelled work returned or threw.
    /// </param>
    /// <returns>TranscriptionResult if successful.</returns>
    /// <exception cref="InvalidOperationException">If transcript cannot be retried.</exception>
    /// <exception cref="OperationCanceledException">If the retry was cancelled.</exception>
    public async Task<TranscriptionResult> RetryTranscriptionAsync(
        TranscriptViewModel transcript,
        Mode mode,
        CancellationToken cancellationToken = default)
    {
        // Validation
        if (!CanRetry(transcript))
        {
            throw new InvalidOperationException("Transcript cannot be retried");
        }

        if (mode == null)
        {
            throw new ArgumentNullException(nameof(mode));
        }

        LoggingService.Info($"TranscriptionRetryHandler: Retrying transcript {transcript.Id} with mode '{mode.Name}'");

        // One detached copy of the mode for the whole retry: the model load, the provider
        // choice, the request and the History label all read it. The editor edits the live
        // Mode in place, and the local model load below awaits, so reading the live mode
        // again after it could run a cloud retry under an on-device label.
        mode = WindowsOnboardingRestorePoint.Clone(mode);

        var modelLabel = HyperWhisper.Models.WindowsTranscriptionLabels.CaptureForHistory(mode);
        if (!ActiveRetries.TryAdd(transcript.Id, transcript))
            throw new InvalidOperationException("Transcript is already being retried");

        SilenceTrimOutcome? silenceTrim = null;
        try
        {
            transcript.IsRetrying = true;
            var result = await TranscribeSavedAudioAsync(
                transcript.AudioFilePath!,
                transcript.Duration,
                mode,
                token => EnsureRecordingIdAsync(transcript, token),
                trimmed => silenceTrim = trimmed,
                cancellationToken);

            // Update transcript entity with success
            UpdateTranscriptSuccess(transcript, mode, result, modelLabel);

            LoggingService.Info($"TranscriptionRetryHandler: Retry successful for transcript {transcript.Id}");

            return result;
        }
        catch (Exception ex) when (cancellationToken.IsCancellationRequested)
        {
            // Nothing was written to the row yet, so leaving now leaves it as it was.
            LoggingService.Info($"TranscriptionRetryHandler: Retry cancelled for transcript {transcript.Id} ({ex.GetType().Name})");
            if (ex is OperationCanceledException) throw;
            throw new OperationCanceledException("The retry was cancelled", ex, cancellationToken);
        }
        catch (Exception ex)
        {
            // Update transcript entity with failure
            UpdateTranscriptFailure(transcript, ex);

            LoggingService.Error($"TranscriptionRetryHandler: Retry failed for transcript {transcript.Id}: {ex.Message}");
            throw;
        }
        finally
        {
            SettleTrimmedCopy(transcript.Id, silenceTrim, cancellationToken);
            ActiveRetries.TryRemove(transcript.Id, out _);
            transcript.IsRetrying = false;
        }
    }

    /// <summary>
    /// Transcribes the audio of a new row ("Retry With...") and saves how it ended. A failure
    /// is on the row, as on macOS, and is not thrown.
    /// </summary>
    /// <exception cref="OperationCanceledException">If it was cancelled; the row is then untouched.</exception>
    public async Task TranscribeNewRowAsync(Transcript row, Mode mode, CancellationToken cancellationToken)
    {
        // One copy for the request and the History label, as in RetryTranscriptionAsync.
        mode = WindowsOnboardingRestorePoint.Clone(mode);
        var modelLabel = HyperWhisper.Models.WindowsTranscriptionLabels.CaptureForHistory(mode);
        SilenceTrimOutcome? silenceTrim = null;
        try
        {
            try
            {
                var result = await TranscribeSavedAudioAsync(
                    row.AudioFilePath!,
                    row.Duration,
                    mode,
                    _ => Task.FromResult(row.RecordingId ??= Guid.NewGuid()),
                    trimmed => silenceTrim = trimmed,
                    cancellationToken);
                ApplyResult(row, mode, result, modelLabel);
            }
            catch (Exception ex) when (cancellationToken.IsCancellationRequested)
            {
                if (ex is OperationCanceledException) throw;
                throw new OperationCanceledException("The transcription was cancelled", ex, cancellationToken);
            }
            catch (Exception ex)
            {
                LoggingService.Error($"TranscriptionRetryHandler: Transcribing row {row.Id} failed: {ex.Message}");
                ApplyFailure(row, FailureMessage(ex));
            }

            _saveTranscript(row);
        }
        finally
        {
            SettleTrimmedCopy(row.Id, silenceTrim, cancellationToken);
        }
    }

    /// <summary>
    /// The copy without silence stays with the row the transcription wrote. A cancelled one
    /// wrote nothing, so its copy goes. After the last write to the row.
    /// </summary>
    private static void SettleTrimmedCopy(Guid rowId, SilenceTrimOutcome? silenceTrim, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested) SilenceTrimService.DeleteTrimmedCopy(silenceTrim);
        else SilenceTrimService.KeepTrimmedCopy(rowId, silenceTrim);
    }

    /// <summary>Loads the mode's model when it needs one and transcribes saved audio. Writes nothing to a row.</summary>
    /// <param name="trimmed">Receives the copy without silence; the caller settles it (<see cref="SettleTrimmedCopy"/>).</param>
    private async Task<TranscriptionResult> TranscribeSavedAudioAsync(
        string savedAudioPath,
        double durationSeconds,
        Mode mode,
        Func<CancellationToken, Task<Guid>> getRecordingId,
        Action<SilenceTrimOutcome> trimmed,
        CancellationToken cancellationToken)
    {
        string? convertedPath = null;
        try
        {
            if (IsEmptyWaveRecording(savedAudioPath))
                throw new InvalidOperationException(MainViewModel.EmptyCaptureMessage);

            // Ensure local model is loaded for local modes. A Parakeet lease keeps the
            // model loaded until this retry's transcription has ended (#1608).
            using var parakeetModelLease = mode.ProviderType != "cloud"
                ? await EnsureLocalModelLoadedAsync(mode, cancellationToken)
                : null;

            // Select correct provider based on engine
            ITranscriptionProvider? localProvider = null;
            if (mode.ProviderType != "cloud")
            {
                localProvider = mode.LocalEngine == "parakeet"
                    ? _parakeetTranscriptionService
                    : _localTranscriptionService;
            }

            // An on-device Whisper retry gets the vocabulary a recording gets, so it
            // keeps its prompt on a retry (#1564). A cloud retry and a Parakeet-family
            // retry (its vocabulary pass, STEP 2b) still get none, as before.
            var vocabulary = localProvider is not null and not ILocalVocabularyCorrection
                ? VocabularyService.Instance.GetVocabularyWords(100)
                : null;

            var audioPath = savedAudioPath;
            if (FileTranscriptionService.RetryNeedsWav(mode, audioPath))
            {
                var converted = await FileTranscriptionService.ConvertToWhisperFormatAsync(audioPath, cancellationToken);
                if (converted.IsFailure)
                {
                    throw new InvalidOperationException(converted.Error);
                }
                convertedPath = audioPath = converted.Value!;
            }

            var recordingId = await getRecordingId(cancellationToken);

            // VAD SILENCE TRIMMING (Remove silence before transcription), as macOS
            // TranscriptionRetryController: the retry trims the original audio (or the WAV
            // made from it above) again with the current setting. Nothing is trimmed for a row
            // under 30 s, another MP3 or M4A row, or with the setting off; the original is
            // transcribed then.
            var silenceTrim = await SilenceTrimService.TrimForTranscriptionAsync(
                audioPath, durationSeconds, "Retry", cancellationToken);
            trimmed(silenceTrim);
            cancellationToken.ThrowIfCancellationRequested();

            var result = await _transcribe(
                silenceTrim.TranscriptionPath,
                mode,
                vocabulary,
                localProvider,
                null,
                cancellationToken,
                recordingId);
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }
        finally
        {
            if (convertedPath != null)
            {
                FileTranscriptionService.DeleteTempFile(convertedPath);
            }
        }
    }

    // =========================================================================
    // PRIVATE HELPERS
    // =========================================================================

    private static bool IsEmptyWaveRecording(string path)
    {
        if (!string.Equals(Path.GetExtension(path), ".wav", StringComparison.OrdinalIgnoreCase))
            return false;

        try
        {
            using var stream = File.OpenRead(path);
            using var wave = new WaveFileReader(stream);
            var frameSize = wave.WaveFormat.BlockAlign;
            if (frameSize <= 0) return false;

            wave.Position = 0;
            var dataStart = stream.Position;
            var available = stream.Length - dataStart;
            var bytes = Math.Min(wave.Length, available);
            // Recover unpatched samples only when no RIFF chunk follows the empty data chunk.
            if (wave.Length == 0 && !wave.ExtraChunks.Any(chunk => chunk.StreamPosition > dataStart))
                bytes = available;

            return frameSize == AudioRecorderService.RecordingBlockAlign
                ? AudioRecorderService.IsEmptyCapture(bytes)
                : bytes < frameSize;
        }
        catch (Exception ex) when (ex is IOException or FormatException or InvalidDataException or UnauthorizedAccessException)
        {
            // Leave unreadable or non-WAV audio to the usual decoder.
            return false;
        }
    }

    /// <summary>
    /// The row's recording ID. A row from before the column gets one, saved before the
    /// send. A refused save must not stop the retry: the ID then lives on the row in memory.
    /// </summary>
    private async Task<Guid> EnsureRecordingIdAsync(TranscriptViewModel transcript, CancellationToken cancellationToken)
    {
        var entity = transcript.ToEntity();
        if (entity.RecordingId is { } stored)
            return stored;

        var recordingId = Guid.NewGuid();
        entity.RecordingId = recordingId;
        if (_saveRecordingId is { } save)
        {
            // Off the UI thread: a locked database makes the write wait.
            await Task.Run(() =>
            {
                try
                {
                    save(entity.Id, recordingId);
                }
                catch (Exception ex)
                {
                    LoggingService.Warn($"TranscriptionRetryHandler: Could not save the recording ID of transcript {entity.Id}: {ex.GetType().Name}");
                }
            }, CancellationToken.None).WaitAsync(cancellationToken);
        }
        return recordingId;
    }

    /// <returns>The Parakeet model lease (#1608), or null for Whisper.</returns>
    private async Task<IDisposable?> EnsureLocalModelLoadedAsync(Mode mode, CancellationToken cancellationToken)
    {
        if (mode.LocalEngine == "parakeet")
        {
            return await EnsureParakeetModelLoadedAsync(mode, cancellationToken);
        }

        await EnsureWhisperModelLoadedAsync(mode, cancellationToken);
        return null;
    }

    private async Task EnsureWhisperModelLoadedAsync(Mode mode, CancellationToken cancellationToken)
    {
        var modelInfo = WhisperModelInfo.AllModels.FirstOrDefault(m => m.Type == mode.ModelType);
        if (modelInfo == null)
        {
            throw new InvalidOperationException($"Model type '{mode.ModelType}' not found");
        }

        var modelPath = _modelService.GetModelPath(modelInfo);

        // Skip if already loaded with same model, unless an unload is about to
        // dispose it (#1609): then queue behind the unload and load it again.
        if (_localTranscriptionService.IsLoadedAndStaying(modelPath))
        {
            return;
        }

        LoggingService.Info($"TranscriptionRetryHandler: Loading Whisper model {modelInfo.DisplayName}");
        await _localTranscriptionService.InitializeAsync(modelPath, progress => { }, cancellationToken);
    }

    private async Task<IDisposable> EnsureParakeetModelLoadedAsync(Mode mode, CancellationToken cancellationToken)
    {
        var modelInfo = ParakeetModelInfo.AllModels.FirstOrDefault(m => m.Id == mode.LocalParakeetModel);
        if (modelInfo == null)
        {
            throw new InvalidOperationException($"Parakeet model '{mode.LocalParakeetModel}' not found");
        }

        var modelDir = _parakeetModelService.GetModelDirectory(modelInfo);

        string? language = mode.Language == "auto" ? null : mode.Language;

        if (_parakeetTranscriptionService.NeedsReload(modelInfo.Id, mode.Language))
        {
            LoggingService.Info($"TranscriptionRetryHandler: Loading Parakeet model {modelInfo.DisplayName}");
        }

        // A retry must not end another job on the shared daemon (#1608): wait until it is
        // idle (a warm daemon that fits returns at once), and hold the model until the
        // retry has transcribed.
        return await _parakeetTranscriptionService.ReloadWhenIdleAsync(modelInfo.Id, modelDir, language, cancellationToken);
    }

    private void UpdateTranscriptSuccess(TranscriptViewModel transcript, Mode mode, TranscriptionResult result, HyperWhisper.PortableApplication.TranscriptionLabel? modelLabel)
    {
        var entity = transcript.ToEntity();
        ApplyResult(entity, mode, result, modelLabel);
        entity.RetryCount++;
        entity.LastRetryDate = DateTime.UtcNow;

        _saveTranscript(entity);

        // Update view model to reflect changes immediately
        transcript.Text = result.FinalText;
        transcript.TranscribedText = result.RawText;
        transcript.PostProcessedText = result.PostProcessedText;
        transcript.Status = TranscriptStatus.Completed;
        transcript.FailedReason = null;
        transcript.TranscriptionProvider = result.TranscriptionProvider;
        transcript.PostProcessingProvider = result.PostProcessingProvider;
        transcript.RetryCount++;
        transcript.LastRetryDate = DateTime.UtcNow;
        transcript.Mode = mode.Name;
        try { transcript.TranscriptionLabel = HyperWhisper.PortableApplication.TranscriptionLabels.ForHistory(entity); }
        catch (Exception) { }
    }

    private static void ApplyResult(Transcript entity, Mode mode, TranscriptionResult result, HyperWhisper.PortableApplication.TranscriptionLabel? modelLabel)
    {
        entity.Text = result.FinalText;
        entity.TranscribedText = result.RawText;
        entity.PostProcessedText = result.PostProcessedText;
        entity.Status = TranscriptStatus.Completed;
        entity.FailedReason = null;
        entity.TranscriptionProvider = result.TranscriptionProvider;
        entity.PostProcessingProvider = result.PostProcessingProvider;
        entity.Mode = mode.Name;
        // A retry is a new transcription: save the model it ran with (option A label).
        HyperWhisper.Models.WindowsTranscriptionLabels.Stamp(entity, modelLabel, result.Diagnostics?.BackendSttProvider);
    }

    private static void ApplyFailure(Transcript entity, string failureMessage)
    {
        entity.Status = TranscriptStatus.Failed;
        entity.FailedReason = failureMessage;
        entity.Text = $"Transcription failed: {failureMessage}";
    }

    private static string FailureMessage(Exception ex) =>
        ex is TranscriptionException txEx ? txEx.GetUserMessage() : ex.Message;

    private void UpdateTranscriptFailure(TranscriptViewModel transcript, Exception ex)
    {
        var failureMessage = FailureMessage(ex);

        var entity = transcript.ToEntity();
        ApplyFailure(entity, failureMessage);
        entity.RetryCount++;
        entity.LastRetryDate = DateTime.UtcNow;

        _saveTranscript(entity);

        // Update view model to reflect changes immediately
        transcript.Status = TranscriptStatus.Failed;
        transcript.FailedReason = failureMessage;
        transcript.Text = $"Transcription failed: {failureMessage}";
        transcript.RetryCount++;
        transcript.LastRetryDate = DateTime.UtcNow;
    }

    // =========================================================================
    // DISPOSAL
    // =========================================================================

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        // Orchestrator + local providers come from TranscriptionRuntime —
        // process-scoped and shared with the GUI and Local API. Don't
        // dispose them here.

        LoggingService.Info("TranscriptionRetryHandler: Disposed");
        GC.SuppressFinalize(this);
    }
}
