using System.IO;
using System.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HyperWhisper.Data.Entities;
using HyperWhisper.FileTranscription;
using HyperWhisper.Localization;
using HyperWhisper.Models;
using HyperWhisper.Services;
using HyperWhisper.Services.FileJobs;
using HyperWhisper.Services.Transcription;
using HyperWhisper.Utilities;

namespace HyperWhisper.ViewModels;

public partial class MainViewModel
{
    /// <summary>
    /// Where the transcribing ramp aims. No engine reports progress while it runs,
    /// so the progress window turns indeterminate once the ramp gets here (#1911).
    /// </summary>
    public const float FileTranscribingRampTarget = 0.80f;

    // =========================================================================
    // FILE TRANSCRIPTION
    // =========================================================================

    private FileJobGate? _fileJobs;

    /// <summary>
    /// The gate every file job claims, shared with History's Retry. Set only by tests.
    /// </summary>
    internal FileJobGate FileJobs
    {
        get => _fileJobs ?? FileJobGate.Shared;
        set => _fileJobs = value;
    }

    /// <summary>
    /// Test seam: transcribes a file job's saved audio. Null in the app, which goes
    /// through the orchestrator.
    /// </summary>
    internal Func<string, Mode, CancellationToken, Task<TranscriptionResult>>? TranscribeFileOverride { get; set; }

    /// <summary>
    /// True from the moment the Transcribe File dialog opens until its pick is dropped or
    /// starts, the busy question included. The tray disables its Transcribe File items on it.
    /// </summary>
    [ObservableProperty] private bool _isFileDialogOpen;

    /// <summary>
    /// The properties <see cref="CanOfferTrayFileTranscription"/> reads. The tray
    /// rebuilds its Transcribe File items when any of them changes.
    /// </summary>
    internal static readonly string[] TrayFileTranscriptionInputs =
    {
        nameof(IsRecording), nameof(IsTranscribing), nameof(IsModelLoading), nameof(IsFileDialogOpen)
    };

    /// <summary>
    /// Whether the tray's Transcribe File items are enabled (onboarding aside). A running
    /// FILE job leaves them on: a second pick asks before it replaces the first.
    /// </summary>
    internal bool CanOfferTrayFileTranscription =>
        !IsRecording && (!IsTranscribing || _fileTranscriptionActive) && !IsModelLoading
        && !IsFileDialogOpen && !FileJobs.IsAsking;

    /// <summary>
    /// Test seam: shows the Transcribe File dialog. Null shows the real dialog.
    /// </summary>
    internal Func<Microsoft.Win32.OpenFileDialog, bool?>? ShowFileDialogOverride { get; set; }

    /// <summary>
    /// Opens a file dialog and transcribes the selected audio file.
    /// Implements file transcription with the same provider routing as live recording.
    /// </summary>
    [RelayCommand]
    private async Task TranscribeFile()
    {
        if (SelectedMode == null)
        {
            LoggingService.Warn($"TranscribeFile: No mode selected - ModeCount={Modes.Count}");
            ShowErrorToastRequested?.Invoke(this, new ErrorToastEventArgs(
                Loc.S("errors.noModeSelected"),
                showSettingsButton: false));
            return;
        }

        await TranscribeFileWithModeAsync(SelectedMode);
    }

    public async Task TranscribeFileWithModeAsync(Mode mode)
    {
        // The dialog has no owner window, so the tray keeps pumping while it is
        // open. One dialog at a time: a second would let a pick land on top of
        // the job the first one started (issue #1535).
        if (IsFileDialogOpen)
        {
            LoggingService.Info("TranscribeFileWithModeAsync: A file dialog is already open; ignoring request");
            return;
        }

        if (!CanStartFileTranscription())
        {
            return;
        }

        // Open file dialog
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = Loc.S("file.transcribe.dialogTitle"),
            Filter = FileTranscriptionService.FileFilter,
            Multiselect = false
        };

        FileJobTicket? ticket;
        IsFileDialogOpen = true;
        try
        {
            if ((ShowFileDialogOverride?.Invoke(dialog) ?? dialog.ShowDialog()) != true)
            {
                return;
            }

            if (RefusePickDuringDictation())
            {
                return;
            }

            // Asks when a file job is running. Null: the user kept that one.
            ticket = await FileJobs.BeginAsync();
        }
        finally
        {
            IsFileDialogOpen = false;
        }

        if (ticket == null)
        {
            return;
        }

        try
        {
            // Again: a dictation can have started while the question was up or while the
            // replaced job unwound.
            if (RefusePickDuringDictation())
            {
                return;
            }

            await TranscribeFileAsync(dialog.FileName, mode, ticket);
        }
        finally
        {
            FileJobs.End(ticket);
        }
    }

    /// <summary>
    /// A dictation can still start from its shortcut while the dialog is open. Says so
    /// rather than drop the pick with only a log line.
    /// </summary>
    private bool RefusePickDuringDictation()
    {
        if (CanStartFileTranscription())
        {
            return false;
        }

        ShowErrorToastRequested?.Invoke(this, new ErrorToastEventArgs(
            Loc.S("errors.fileTranscriptionBusy"), showSettingsButton: false));
        return true;
    }

    /// <summary>
    /// Transcribes an audio file using the selected mode and provider.
    ///
    /// FLOW:
    /// 1. Validate file and mode selection
    /// 2. Check file size limits per provider
    /// 3. Show transcribing overlay
    /// 4. Convert file to 16kHz mono WAV (Whisper format)
    /// 5. Get audio duration
    /// 6. Save to permanent storage
    /// 7. Create processing transcript in History
    /// 8. Transcribe via orchestrator (same as live recording)
    /// 9. Update transcript with results
    /// 10. Smart paste/copy to clipboard
    /// 11. Show success and cleanup
    ///
    /// ERROR HANDLING:
    /// - File not found: Error toast
    /// - File too large: Error toast with max size
    /// - Conversion failed: Error toast with reason
    /// - Transcription failed: Create failed transcript in History for retry
    /// </summary>
    public async Task TranscribeFileAsync(string filePath)
    {
        if (!CanStartFileTranscription())
        {
            return;
        }

        if (SelectedMode == null)
        {
            LoggingService.Warn($"TranscribeFileAsync: No mode selected - ModeCount={Modes.Count}");
            ShowErrorToastRequested?.Invoke(this, new ErrorToastEventArgs(
                Loc.S("errors.noModeSelected"),
                showSettingsButton: false));
            return;
        }

        // Never asks: an opened file waits its turn (CanStartOpenedFile).
        if (FileJobs.TryBegin() is not { } ticket)
        {
            LoggingService.Warn("TranscribeFileAsync: A file job is running; ignoring request");
            return;
        }

        try
        {
            await TranscribeFileAsync(filePath, SelectedMode, ticket);
        }
        finally
        {
            FileJobs.End(ticket);
        }
    }

    /// <summary>
    /// Whether a file opened with Open With or a command line may start now. Unlike a
    /// pick, such a file waits its turn (<see cref="Services.OpenedFiles.OpenedFileQueue"/>),
    /// so everything that would refuse it or run beside it counts as busy.
    /// </summary>
    internal bool CanStartOpenedFile =>
        CanOfferTrayFileTranscription
        && _activeTranscriptionCts == null
        && !FileJobs.IsBusy
        && !OnboardingSession.IsActive;

    /// <summary>
    /// Transcribes one opened file with the Mode selected when it starts.
    /// </summary>
    internal async Task TranscribeOpenedFileAsync(string filePath)
    {
        try
        {
            await TranscribeFileAsync(filePath);
        }
        catch (Exception ex)
        {
            // Thrown before the job's own error handling began, for example a file on a
            // drive that went away. A tray pick reaches the app's unhandled-error dialog;
            // that would hold up the files behind this one.
            LoggingService.Error($"TranscribeOpenedFileAsync: {Path.GetFileName(filePath)} could not be started", ex);
            ShowErrorToastRequested?.Invoke(this, TranscriptionFailureToast(ex));
        }
    }

    /// <summary>
    /// Runs one file job. The caller holds <paramref name="ticket"/> and hands it back
    /// after this returns, when nothing of the job is left to run.
    /// </summary>
    private async Task TranscribeFileAsync(string filePath, Mode mode, FileJobTicket ticket)
    {
        // STEP 1: Validate file
        if (!File.Exists(filePath))
        {
            RejectFile(Loc.S("errors.fileNotFound"));
            return;
        }

        // A 0-byte file holds no audio. Checked here, not only in the WAV conversion,
        // so a cloud Mode does not upload it and show the provider's error (#1452).
        if (new FileInfo(filePath).Length == 0)
        {
            LoggingService.Warn($"TranscribeFileAsync: File is empty - {Path.GetFileName(filePath)}");
            RejectFile(FileTranscriptionService.EmptyFileMessage);
            return;
        }

        var requiresMuseNormalization = mode.ProviderType?.Equals("cloud", StringComparison.OrdinalIgnoreCase) == true
            // A blank CloudProvider is HyperWhisper Cloud (issue #1521).
            && ((CloudTranscriptionProviderExtensions.FromModeCloudProvider(mode.CloudProvider)
                    == CloudTranscriptionProvider.HyperWhisperCloud
                 && string.Equals(mode.CloudAccuracyTier, "metaMuse", StringComparison.OrdinalIgnoreCase))
                || string.Equals(mode.CloudProvider, "meta", StringComparison.OrdinalIgnoreCase));

        // STEP 2: Check file size per provider. Muse validates the normalized
        // artifact, because a larger compressed source can become a <=32 MB WAV.
        var fileInfo = new FileInfo(filePath);
        var maxSize = GetMaxFileSizeForProvider(mode);
        if (!requiresMuseNormalization && fileInfo.Length > maxSize)
        {
            RejectFile(Loc.S("errors.fileTooLarge", ByteSizeFormatter.FormatDecimal(maxSize)));
            return;
        }

        if (requiresMuseNormalization)
        {
            if (ExceedsMuseSourceLimit(fileInfo.Length))
            {
                RejectFile(Loc.S("errors.fileTooLarge", ByteSizeFormatter.FormatDecimal(MetaMuseAudioContract.MaximumSourceBytes)));
                return;
            }
            var sourceDuration = FileTranscriptionService.GetAudioDuration(filePath);
            if (sourceDuration.IsSuccess && sourceDuration.Value > 10 * 60)
            {
                RejectFile("Meta Muse supports audio up to 10 minutes.");
                return;
            }
        }

        // A Parakeet job counts as busy from before its load until it ends, so a Local API
        // or History Retry idle reload waits instead of swapping the model it loads, or
        // the one it is about to use after the WAV conversion (#1618). Disposed in the
        // finally below; the using covers the early return.
        using var parakeetJobLease = UsesLocalParakeet(mode)
            ? _parakeetTranscriptionService.ReserveForJob()
            : null;

        if (!await EnsureLocalProviderReadyForFileAsync(mode, ticket.Token))
        {
            return;
        }

        // FILE TRANSCRIPTION PROGRESS TRACKING
        var fileName = Path.GetFileName(filePath);
        bool isCancelled = false;
        var transcriptionCts = new CancellationTokenSource();
        _activeTranscriptionCts = transcriptionCts;
        var transcriptDeleted = false;

        // Another file job took this one's place. A cancel the user made first wins, and
        // deletes the row. Runs at once when it already happened during the model load.
        var replaced = false;
        using var replacement = ticket.Token.Register(() =>
        {
            if (transcriptionCts.IsCancellationRequested) return;
            replaced = true;
            // Now, not when the job has unwound: the user has already chosen.
            HideFileProgressRequested?.Invoke(this, EventArgs.Empty);
            transcriptionCts.Cancel();
        });

        // STEP 3: Show progress window
        // Before IsTranscribing, whose change makes the tray read both.
        _fileTranscriptionActive = true;
        IsTranscribing = true;
        // The toggle hotkey is ignored while IsTranscribing, so "Ready - Press ... to
        // record" would be untrue for the whole job (#1519).
        ShowJobStatus("status.fileTranscribing");
        if (!replaced)
        {
            ShowFileProgressRequested?.Invoke(this, new FileTranscriptionProgressEventArgs(
                fileName,
                onCancel: () =>
                {
                    isCancelled = true;
                    CancelActiveTranscription();
                }
            ));
        }

        Transcript? transcript = null;
        string? permanentPath = null;
        string? convertedTempPath = null;
        bool ownsPathForTranscription = false;
        double duration = 0;
        // Set only while the M4A compression is awaited, so a Cancel in that window can
        // hand the still-running encode to FinishRecordingCompressionAsync (#1499).
        Task<string?>? compression = null;

        try
        {
            transcriptionCts.Token.ThrowIfCancellationRequested();
            LoggingService.Info($"TranscribeFileAsync: Starting file transcription - {fileName}");

            // STEP 4: Preparing stage (0-15%) - Convert format if needed
            UpdateFileProgressRequested?.Invoke(this, 0.05f);
            string pathForTranscription;

            if (mode.ProviderType == "cloud" && !requiresMuseNormalization)
            {
                // Cloud providers accept mp3/m4a/wav natively — send original file as-is
                pathForTranscription = filePath;
                LoggingService.Info($"TranscribeFileAsync: Cloud mode - skipping WAV conversion, using original file");
            }
            else
            {
                // Local WhisperNet requires 16kHz mono WAV
                var convertResult = await FileTranscriptionService.ConvertToWhisperFormatAsync(
                    filePath,
                    transcriptionCts.Token);
                if (convertResult.IsFailure)
                {
                    throw new Exception(convertResult.Error);
                }
                pathForTranscription = convertResult.Value!;
                ownsPathForTranscription = !string.Equals(
                    Path.GetFullPath(pathForTranscription),
                    Path.GetFullPath(filePath),
                    StringComparison.OrdinalIgnoreCase);
                convertedTempPath = ownsPathForTranscription ? pathForTranscription : null;
                LoggingService.Info($"TranscribeFileAsync: Converted to canonical WAV: {pathForTranscription}");
            }
            transcriptionCts.Token.ThrowIfCancellationRequested();

            if (requiresMuseNormalization && new FileInfo(pathForTranscription).Length > 32L * 1024 * 1024)
            {
                throw new InvalidOperationException("The normalized audio exceeds Meta Muse's 32 MB upload limit.");
            }

            // STEP 5: Get duration
            UpdateFileProgressRequested?.Invoke(this, 0.10f);
            var durationResult = FileTranscriptionService.GetAudioDuration(pathForTranscription);
            if (durationResult.IsFailure)
            {
                throw new Exception(durationResult.Error);
            }
            transcriptionCts.Token.ThrowIfCancellationRequested();
            duration = durationResult.Value;
            if (requiresMuseNormalization && duration > 10 * 60)
            {
                throw new InvalidOperationException("Meta Muse supports audio up to 10 minutes.");
            }

            // STEP 6: Save file to permanent location
            UpdateFileProgressRequested?.Invoke(this, 0.15f);
            permanentPath = HistoryService.Instance.SaveAudioFile(pathForTranscription, ownsPathForTranscription);
            LoggingService.Info($"TranscribeFileAsync: Audio saved ({permanentPath}, {fileInfo.Length:N0} bytes, {duration:F2}s)");

            // STEP 7: Create processing transcript, off the UI thread (#1589)
            transcript = await CreateProcessingTranscriptOffUiThreadAsync(
                duration, mode.Name, permanentPath);
            transcriptionCts.Token.ThrowIfCancellationRequested();

            // STEP 8: Transcribing stage (15-85%) - Start slow animation to 80%
            // (will be cut short when transcription completes; a job that outlasts
            // the ramp turns the bar indeterminate, #1911)
            UpdateFileProgressRequested?.Invoke(this, FileTranscribingRampTarget);

            var vocabulary = _vocabularyService.GetVocabularyWords(100);
            // Read before the request: an edit to the mode while it runs must not relabel the row.
            var modelLabel = WindowsTranscriptionLabels.CaptureForHistory(mode);
            var result = TranscribeFileOverride != null
                ? await TranscribeFileOverride(permanentPath, mode, transcriptionCts.Token)
                : await _transcriptionOrchestrator.TranscribeAsync(
                    permanentPath, mode, vocabulary,
                    localTranscriptionProvider: GetLocalProvider(mode),
                    cancellationToken: transcriptionCts.Token,
                    // Already probed above (STEP 5) via NAudio for the same audio
                    // content (permanentPath is a byte-identical copy of
                    // pathForTranscription) — avoids AssemblyAIService re-reading
                    // the file a second time just for its sync-eligibility gate.
                    knownDurationSeconds: duration);
            // A replaced job whose text is already here keeps it.
            if (!replaced)
            {
                transcriptionCts.Token.ThrowIfCancellationRequested();
            }

            // STEP 9: Finishing stage (85-100%) - Update transcript with results
            UpdateFileProgressRequested?.Invoke(this, 0.85f);
            transcript.Text = result.FinalText;
            transcript.TranscribedText = result.RawText;
            transcript.PostProcessedText = result.PostProcessedText;
            transcript.Status = TranscriptStatus.Completed;
            transcript.TranscriptionProvider = result.TranscriptionProvider;
            transcript.PostProcessingProvider = result.PostProcessingProvider;
            WindowsTranscriptionLabels.Stamp(transcript, modelLabel);

            // STORAGE: Optionally compress to M4A for space savings (local mode saves WAV).
            // The encode runs on the thread pool and this awaits it, so the window, the
            // tray, the hotkeys and the progress window's Cancel stay live (#1499). The
            // code after the await is back on the dispatcher.
            if (ShouldConvertImportedAudioToM4A(
                    _storageService.StoreAsM4A, pathForTranscription, permanentPath))
            {
                compression = StartRecordingCompression(_storageService.TryConvertWavToM4A, permanentPath);
                var compressedPath = await compression.WaitAsync(transcriptionCts.Token);
                compression = null; // Recorded below; the cancel path must not finish it again.
                if (!string.IsNullOrEmpty(compressedPath))
                {
                    if (HistoryService.Instance.GetTranscript(transcript.Id) == null)
                    {
                        // The user deleted the row while it compressed. Its delete could
                        // not remove the WAV (the encoder held it open) and never knew
                        // about the M4A.
                        LoggingService.Info($"TranscribeFileAsync: Transcript {transcript.Id} was removed while its audio compressed; deleting the M4A");
                        HistoryService.Instance.DeleteAudioFile(compressedPath);
                    }
                    else
                    {
                        transcript.AudioFilePath = compressedPath;
                    }
                }
            }

            HistoryService.Instance.UpdateTranscript(transcript);
            LoggingService.Info($"TranscribeFileAsync: Transcription complete - {result.FinalText.Length} chars");

            // STEP 10: Navigate to History to show result
            UpdateFileProgressRequested?.Invoke(this, 0.95f);
            CurrentPage = NavigationPage.History;

            // STEP 11: Complete and cleanup
            UpdateFileProgressRequested?.Invoke(this, 1.0f);
            await Task.Delay(500); // Brief pause to show 100%
            HideFileProgressRequested?.Invoke(this, EventArgs.Empty);

            // Clean up temp file if conversion created one (local mode only)
            if (convertedTempPath != null && convertedTempPath != permanentPath && File.Exists(convertedTempPath))
            {
                try
                {
                    File.Delete(convertedTempPath);
                    LoggingService.Debug($"TranscribeFileAsync: Deleted temp file - {convertedTempPath}");
                }
                catch (Exception ex)
                {
                    LoggingService.Warn($"TranscribeFileAsync: Failed to delete temp file: {ex.Message}");
                }
            }
        }
        // Whatever the cancelled work threw: a replaced job reports no failure.
        catch (Exception ex) when (replaced)
        {
            LoggingService.Info($"TranscribeFileAsync: Replaced by another file job ({ex.GetType().Name})");
            if (transcript?.Status != TranscriptStatus.Completed)
            {
                StatusText = CancelledStatusText(cancelledFileTranscription: true);
            }

            if (transcript != null)
            {
                KeepReplacedImport(transcript);

                // The encode cannot be stopped part-way (#1499): point the row at the M4A
                // when it ends. Never throws.
                if (compression != null)
                {
                    _ = FinishRecordingCompressionAsync(
                        compression, transcript.Id,
                        HistoryService.Instance.UpdateAudioFilePath,
                        HistoryService.Instance.DeleteAudioFile);
                }
            }
            else if (!string.IsNullOrEmpty(permanentPath))
            {
                HistoryService.Instance.DeleteAudioFile(permanentPath);
            }
        }
        catch (OperationCanceledException) when (transcriptionCts.IsCancellationRequested || isCancelled)
        {
            LoggingService.Info("TranscribeFileAsync: File transcription cancelled by user");
            HideFileProgressRequested?.Invoke(this, EventArgs.Empty);
            // The audio came off disk and the microphone was never opened, so
            // "Recording cancelled" would describe something that did not happen (#506).
            StatusText = CancelledStatusText(cancelledFileTranscription: true);

            if (transcript != null)
            {
                // A delete SQLite refused (#974) keeps the row, as main did: the failed
                // Result leaves transcriptDeleted false, so the finally safety net marks the
                // row terminal. HistoryService already logged it.
                var deleteResult = HistoryService.Instance.DeleteTranscript(transcript.Id);
                transcriptDeleted = deleteResult.IsSuccess && deleteResult.Value;

                // Cancelled while the M4A compression ran (#1499). The encode cannot be
                // stopped part-way and holds the WAV open, so the delete above could not
                // remove it. Clean up once it ends: both files if the row went, else
                // point the kept row at the M4A. Both helpers never throw.
                if (compression != null && permanentPath != null)
                {
                    _ = transcriptDeleted
                        ? DeleteRecordingAfterCompressionAsync(
                            compression, permanentPath, HistoryService.Instance.DeleteAudioFile)
                        : FinishRecordingCompressionAsync(
                            compression, transcript.Id,
                            HistoryService.Instance.UpdateAudioFilePath,
                            HistoryService.Instance.DeleteAudioFile);
                }
            }
            else if (!string.IsNullOrEmpty(permanentPath))
            {
                HistoryService.Instance.DeleteAudioFile(permanentPath);
            }
        }
        catch (Exception ex)
        {
            LoggingService.Error($"TranscribeFileAsync failed: {ex.Message}", ex);
            HideFileProgressRequested?.Invoke(this, EventArgs.Empty);

            if (transcript != null)
            {
                if (ex is TranscriptionException txEx && txEx.Code == TranscriptionErrorCode.NoSpeechDetected && permanentPath != null)
                {
                    var failureWritten = MarkTranscriptAsNoSpeechFailure(transcript, txEx.ProviderName);

                    // Skip the diagnostic capture and toast if the guard no-op'd
                    // because the transcript was already persisted as Completed by
                    // another path.
                    if (failureWritten)
                    {
                        TranscriptionDiagnosticsService.CaptureNoSpeechDiagnostic(
                            transcriptId: transcript.Id,
                            audioPath: permanentPath,
                            fallbackDurationSeconds: duration,
                            mode: mode,
                            diagnosticStage: "file_transcription",
                            diagnosticSource: "provider_no_speech",
                            transcriptionProviderDisplayName: txEx.ProviderName,
                            providerDiagnostics: txEx.ProviderDiagnostics,
                            exception: txEx);

                        ShowErrorToastRequested?.Invoke(this, TranscriptionFailureToast(txEx));
                        StatusText = Loc.S("status.failed", txEx.GetUserMessage());
                    }
                }
                else
                {
                    var failureWritten = MarkTranscriptAsGenericFailure(transcript, ex);
                    if (failureWritten)
                    {
                        ShowErrorToastRequested?.Invoke(this, TranscriptionFailureToast(ex));
                        // The toast's words, not the raw exception text (#2807).
                        StatusText = Loc.S("status.failed",
                            ex is TranscriptionException userEx ? userEx.GetUserMessage() : ex.Message);
                    }
                }
            }
            else
            {
                ShowErrorToastRequested?.Invoke(this, TranscriptionFailureToast(ex));
                StatusText = Loc.S("status.failed",
                    ex is TranscriptionException userEx ? userEx.GetUserMessage() : ex.Message);
            }
        }
        finally
        {
            // SAFETY NET: Ensure the transcript is never left stuck in Processing.
            // The isCancelled early-returns above bail out without writing a terminal
            // status, which would leave the History row spinning forever.
            if (!transcriptDeleted)
            {
                EnsureTranscriptTerminalStatus(transcript);
            }

            if (convertedTempPath != null && convertedTempPath != permanentPath && File.Exists(convertedTempPath))
            {
                try
                {
                    File.Delete(convertedTempPath);
                    LoggingService.Debug($"TranscribeFileAsync: Deleted temp file - {convertedTempPath}");
                }
                catch (Exception ex)
                {
                    LoggingService.Warn($"TranscribeFileAsync: Failed to delete temp file: {ex.Message}");
                }
            }

            // Before the Whisper reload below, which must not replace a result the job left.
            var jobLeftResult = EndJobStatus();

            // Before IsTranscribing: its idle housekeeping may dispose the daemon now.
            parakeetJobLease?.Dispose();
            _parakeetFileJobOwnsDaemon = false;
            IsTranscribing = false;
            _fileTranscriptionActive = false;
            RestoreSelectedModeModelAfterFileJob(keepStatusText: jobLeftResult);
            if (ReferenceEquals(_activeTranscriptionCts, transcriptionCts))
            {
                _activeTranscriptionCts = null;
            }
            transcriptionCts.Dispose();
        }
    }

    /// <summary>
    /// The row of an import another file job replaced stays in History, with its audio for
    /// Retry: failed as cancelled, or completed when its text had already arrived. The user's
    /// own Cancel deletes the row instead. Never throws.
    /// </summary>
    internal static void KeepReplacedImport(Transcript transcript)
    {
        if (transcript.Status != TranscriptStatus.Completed)
        {
            var reason = CancelledStatusText(cancelledFileTranscription: true);
            transcript.Status = TranscriptStatus.Failed;
            transcript.FailedReason = reason;
            transcript.Text = reason;
        }

        try
        {
            HistoryService.Instance.UpdateTranscript(transcript, keepLiveAudioPath: true);
        }
        catch (Exception ex)
        {
            LoggingService.Warn($"KeepReplacedImport: Failed to save transcript {transcript.Id}: {ex.Message}");
        }
    }

    internal static bool ShouldConvertImportedAudioToM4A(
        bool storeAsM4A, string pathForTranscription, string historyPath) =>
        storeAsM4A
        && string.Equals(
            Path.GetExtension(pathForTranscription), ".wav", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(
            Path.GetFullPath(pathForTranscription),
            Path.GetFullPath(historyPath),
            StringComparison.OrdinalIgnoreCase);

    /// <summary>The mode transcribes on the local Parakeet daemon, as EnsureLocalProviderReadyForFileAsync reads it.</summary>
    private static bool UsesLocalParakeet(Mode mode) =>
        mode.ProviderType?.Equals("cloud", StringComparison.OrdinalIgnoreCase) != true
        && mode.LocalEngine == "parakeet";

    internal static bool ExceedsMuseSourceLimit(long sourceBytes) =>
        sourceBytes > MetaMuseAudioContract.MaximumSourceBytes;

    /// <summary>
    /// A file refused before the job starts: the toast, and the status bar says it
    /// failed rather than keeping what the last job left (#1519).
    /// </summary>
    private void RejectFile(string message)
    {
        ShowErrorToastRequested?.Invoke(this, new ErrorToastEventArgs(message, showSettingsButton: false));
        StatusText = Loc.S("status.failed", message);
    }

    /// <summary>
    /// False while a dictation records or transcribes. A running file job does not count:
    /// <see cref="FileJobs"/> decides about that one.
    /// </summary>
    private bool CanStartFileTranscription()
    {
        if (IsRecording || (!_fileTranscriptionActive && (IsTranscribing || _activeTranscriptionCts != null)))
        {
            LoggingService.Warn("File transcription requested during a dictation; ignoring request");
            return false;
        }

        return true;
    }

    /// <summary>
    /// Provider file size limits (matches macOS FileTranscriptionFlow.swift).
    ///
    /// LIMITS:
    /// - Local: No limit (only constrained by available memory/disk)
    /// - Cloud: Uses the selected CloudProvider's declared max size
    /// - Missing cloud provider: falls back to a conservative 25 MB
    /// </summary>
    private long GetMaxFileSizeForProvider(Mode mode)
    {
        if (mode.ProviderType?.Equals("local", StringComparison.OrdinalIgnoreCase) == true)
        {
            return long.MaxValue;
        }

        if (mode.ProviderType?.Equals("cloud", StringComparison.OrdinalIgnoreCase) == true)
        {
            var provider = CloudTranscriptionProviderExtensions.FromModeCloudProvider(mode.CloudProvider);
            return provider != CloudTranscriptionProvider.None
                ? provider.GetMaxFileSizeBytes()
                : 25L * 1024 * 1024;
        }

        return long.MaxValue;
    }

    /// <param name="replaced">
    /// Cancelled when another file job replaces this one. It ends a Whisper load. A Parakeet
    /// load runs on, since its daemon is often the one the replacement needs, and the job
    /// sees the cancel right after.
    /// </param>
    private async Task<bool> EnsureLocalProviderReadyForFileAsync(Mode mode, CancellationToken replaced)
    {
        if (mode.ProviderType?.Equals("cloud", StringComparison.OrdinalIgnoreCase) == true)
        {
            return true;
        }

        if (mode.LocalEngine == "parakeet")
        {
            var model = ParakeetModelInfo.AllModels.FirstOrDefault(m => m.Id == mode.LocalParakeetModel);
            if (model == null || !_parakeetModelService.IsModelDownloaded(model))
            {
                RejectFile(Loc.S("errors.modelNotDownloaded", mode.LocalParakeetModel ?? "Unknown"));
                return false;
            }

            string? language = mode.Language == "auto" ? null : mode.Language;

            // A warm daemon can be reused for file transcription unless
            // NeedsReload's per-engine rules say the switch requires a respawn.
            if (!_parakeetTranscriptionService.NeedsReload(model.Id, mode.Language))
            {
                return true;
            }

            // #1534: serialize with the other model loads. The Whisper unload can
            // wait out a running job with the UI thread free, so without the lock a
            // mode switch or dictation start could start a second daemon meanwhile.
            if (!await WaitForModelLoadLockAsync(replaced)) return false;
            try
            {
                // Re-check after acquiring the lock: a load queued ahead of this
                // one may already have started the daemon this file needs. No
                // SelectedMode re-check here: the file job asked for THIS mode.
                if (!_parakeetTranscriptionService.NeedsReload(model.Id, mode.Language))
                {
                    return true;
                }

                IsModelLoading = true;
                StatusText = Loc.S("status.model.parakeet.loading", model.DisplayName);
                // Set before the unload: it reads as pending to a Whisper load,
                // which must not queue behind it and then dispose this job's
                // daemon (#1609). Cleared when the file job ends.
                _parakeetFileJobOwnsDaemon = true;
                await UnloadWhisperForParakeetIfLowMemoryAsync("EnsureLocalProviderReadyForFileAsync");
                await _parakeetTranscriptionService.InitializeAsync(
                    _parakeetModelService.GetModelDirectory(model),
                    language);
                IsModelLoaded = true;
                // The bar describes the selected mode, not this job's (#1639).
                UpdateModelStatus();
                return true;
            }
            catch (Exception ex) when (replaced.IsCancellationRequested)
            {
                EndReplacedModelLoad(ex);
                return false;
            }
            catch (Exception ex)
            {
                _parakeetFileJobOwnsDaemon = false;
                StatusText = Loc.S("status.failed", ex.Message);
                ShowFileJobModelLoadFailed(mode);
                LoggingService.Error($"EnsureLocalProviderReadyForFileAsync: Parakeet model load failed - {ex.Message}", ex);
                ShowErrorToastRequested?.Invoke(this, new ErrorToastEventArgs(
                    Loc.S("errors.modelLoadFailed"),
                    showSettingsButton: false));
                return false;
            }
            finally
            {
                IsModelLoading = false;
                _modelLoadLock.Release();
            }
        }

        if (!PlatformHelper.SupportsWhisperTranscription)
        {
            RejectFile(Loc.S("errors.modelLoadFailed"));
            return false;
        }

        var whisperModel = WhisperModelInfo.AllModels.FirstOrDefault(m => m.Type == mode.ModelType);
        if (whisperModel == null || !_modelService.IsModelDownloaded(whisperModel))
        {
            RejectFile(Loc.S("errors.modelNotDownloaded", mode.ModelType ?? "Unknown"));
            return false;
        }

        var modelPath = _modelService.GetModelPath(whisperModel);
        if (_transcriptionService.IsLoadedAndStaying(modelPath))
        {
            return true;
        }

        if (!await WaitForModelLoadLockAsync(replaced)) return false;
        try
        {
            if (_transcriptionService.IsLoadedAndStaying(modelPath))
            {
                return true;
            }

            // Inside the lock (#1534), as in LoadWhisperModelAsync: dispose the
            // daemon a Parakeet load queued ahead of this one may have started.
            if (_parakeetTranscriptionService.IsInitialized)
            {
                LoggingService.Info("EnsureLocalProviderReadyForFileAsync: Disposing Parakeet daemon before Whisper file transcription");
                _parakeetTranscriptionService.DisposeModel();
            }

            IsModelLoading = true;
            StatusText = Loc.S("status.model.loading", whisperModel.DisplayName);
            await _transcriptionService.InitializeAsync(modelPath, p => { }, replaced);
            IsModelLoaded = true;
            UpdateModelStatus();
            return true;
        }
        catch (Exception ex) when (replaced.IsCancellationRequested)
        {
            EndReplacedModelLoad(ex);
            return false;
        }
        catch (Exception ex)
        {
            StatusText = Loc.S("status.failed", ex.Message);
            ShowFileJobModelLoadFailed(mode);
            LoggingService.Error($"EnsureLocalProviderReadyForFileAsync: Whisper model load failed - {ex.Message}", ex);
            ShowErrorToastRequested?.Invoke(this, new ErrorToastEventArgs(
                Loc.S("errors.modelLoadFailed"),
                showSettingsButton: false));
            return false;
        }
        finally
        {
            IsModelLoading = false;
            _modelLoadLock.Release();
        }
    }

    /// <summary>
    /// Takes <see cref="_modelLoadLock"/> for a file job's load. False, without the lock, when
    /// another file job replaced this one while it queued behind an unrelated load: its
    /// replacement must not wait for that load too. Nothing was loaded, so nothing to put back.
    /// </summary>
    private async Task<bool> WaitForModelLoadLockAsync(CancellationToken replaced)
    {
        try
        {
            await _modelLoadLock.WaitAsync(replaced);
            return true;
        }
        catch (OperationCanceledException)
        {
            LoggingService.Info("EnsureLocalProviderReadyForFileAsync: Replaced by another file job while queued for a model load");
            StatusText = CancelledStatusText(cancelledFileTranscription: true);
            return false;
        }
    }

    /// <summary>
    /// A model load ended by an exception after another file job replaced this one: no
    /// failure to report, and TranscribeFileAsync returns before the finally that puts the
    /// selected mode's model back.
    /// </summary>
    private void EndReplacedModelLoad(Exception ex)
    {
        LoggingService.Info($"EnsureLocalProviderReadyForFileAsync: Replaced by another file job during the model load ({ex.GetType().Name})");
        _parakeetFileJobOwnsDaemon = false;
        StatusText = CancelledStatusText(cancelledFileTranscription: true);
        RestoreSelectedModeModelAfterFileJob(keepStatusText: true);
    }

    /// <summary>
    /// A file job's model failed to load, so TranscribeFileAsync returns before the
    /// finally that restores the selected mode. Set StatusText first. When the job
    /// ran on the selected mode, the model part of the bar says the load failed, and
    /// retrying that load would only fail again. Another mode's failure is the job's
    /// own (its toast and status line say it), but its load may already have taken
    /// the selected mode's model out: the Whisper load disposes the loaded model or
    /// the Parakeet daemon first, and the Parakeet load can unload Whisper on a
    /// low-memory machine. So put the selected mode's model back, as the job's end
    /// does (#1639). Either way the Whisper load it held out runs now, and waits on
    /// _modelLoadLock, so it lands after this failure is up and keeps it (#1519).
    /// </summary>
    private void ShowFileJobModelLoadFailed(Mode jobMode)
    {
        if (SelectedMode?.Id == jobMode.Id)
        {
            ModelStatus = Loc.S("status.model.loadFailed");
            LoadWhisperHeldOutByParakeetFileJob(keepStatusText: true);
        }
        else
        {
            RestoreSelectedModeModelAfterFileJob(keepStatusText: true);
        }
    }

    /// <summary>
    /// Puts the model part of the status bar back on the selected mode once a file
    /// job ends, and loads that mode's model again if the job took it out (#1639).
    /// A job on another mode replaces the loaded Whisper model, or starts a Parakeet
    /// daemon that unloads Whisper on a low-memory machine and is disposed at the
    /// end; the bar then kept naming the job's model, or showed the selected one as
    /// only Downloaded. The load is the same one a mode switch does, and a no-op when
    /// the model is still up. Covers the Whisper load the job held out (#1609).
    /// </summary>
    private void RestoreSelectedModeModelAfterFileJob(bool keepStatusText)
    {
        _whisperLoadHeldForParakeetFileJob = false;
        UpdateModelStatus();

        var mode = SelectedMode;
        if (mode == null || mode.ProviderType == "cloud" || !PlatformHelper.SupportsLocalTranscription) return;
        if (!IsLocalModelDownloaded(mode)) return;

        LoadSelectedModeModelInBackground(mode, keepStatusText);
    }

    // async void for the reason LoadModelInBackground gives.
    private async void LoadSelectedModeModelInBackground(Mode mode, bool keepStatusText)
    {
        try
        {
            if (mode.LocalEngine == "parakeet")
                await LoadParakeetModelAsync(keepStatusText);
            else
                await LoadWhisperModelAsync(keepStatusText);
        }
        catch (Exception ex) { ReportBackgroundModelLoadFailure("file_job_end", mode, ex); }
    }

}
