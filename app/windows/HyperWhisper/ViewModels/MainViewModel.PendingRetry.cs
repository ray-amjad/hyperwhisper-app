// RETRY ON THE RECORDING BAR
// A stopped recording whose audio file cannot be read is kept: History gets a failed row
// and the bar offers Retry. Retry completes that same row and delivers the text like a
// dictation (macOS retryTranscriptionFromPendingPath).

using System.IO;
using HyperWhisper.Data.Entities;
using HyperWhisper.Localization;
using HyperWhisper.Models;
using HyperWhisper.Services;
using HyperWhisper.Services.Transcription;

namespace HyperWhisper.ViewModels;

public partial class MainViewModel
{
    private sealed record PendingRetry(Transcript Row, Guid ModeId);

    private PendingRetry? _pendingRetry;
    private bool _pendingRetryRunning;

    /// <summary>The bar shows Retry and Close until one is clicked or a new recording starts.</summary>
    public event EventHandler? ShowRetryRequested;

    /// <summary>The mode of the recording was deleted: the user picks another one of these.</summary>
    public event EventHandler<IReadOnlyList<Mode>>? PickRetryModeRequested;

    /// <summary>Test seam: whether the saved recording can be read.</summary>
    internal Func<string, Task<bool>>? RecordingReadableOverride { get; set; }

    /// <summary>Test seam: the user's modes at the moment of a retry.</summary>
    internal Func<IReadOnlyList<Mode>>? RetryModesOverride { get; set; }

    private Task<bool> RecordingBecomesReadableAsync(string path) =>
        RecordingReadableOverride?.Invoke(path) ?? RecordingFileCheck.BecomesReadableAsync(path);

    /// <summary>Fails the row, says why, and leaves Retry on the bar.</summary>
    private void OfferRetryOfUnreadableRecording(Transcript row, Mode mode)
    {
        LoggingService.Error("TranscriptionFlow: The recording cannot be read after the stop; offering a retry");
        MarkTranscriptAsGenericFailure(row, new IOException("Audio file could not be read"));
        ShowErrorToastRequested?.Invoke(this, new ErrorToastEventArgs(Loc.S("audio.error.readFile"), showSettingsButton: false));
        StatusText = Loc.S("status.failed", Loc.S("audio.error.readFile"));
        _pendingRetry = new PendingRetry(row, mode.Id);
        ShowRetryRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Close on the bar. The failed row and its audio stay in History.</summary>
    public void ClosePendingRetry()
    {
        _pendingRetry = null;
        HideOverlayRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Retry on the bar, with <paramref name="picked"/> when its own mode was deleted.</summary>
    public async Task RetryPendingRecordingAsync(Mode? picked = null)
    {
        if (_pendingRetry is not { } pending || _pendingRetryRunning || IsRecording) return;

        if (!File.Exists(pending.Row.AudioFilePath))
        {
            ClosePendingRetry();
            ShowErrorToastRequested?.Invoke(this, new ErrorToastEventArgs(
                Loc.S("recording.retry.failed.missing"), showSettingsButton: false));
            return;
        }

        // Never another mode without asking: it can be a cloud mode, and this recording
        // may come from an on-device one.
        var modes = RetryModesOverride?.Invoke() ?? ModeService.Instance.GetAllModes();
        var mode = modes.FirstOrDefault(m => m.Id == (picked?.Id ?? pending.ModeId));
        if (mode == null)
        {
            PickRetryModeRequested?.Invoke(this, modes);
            return;
        }

        _pendingRetryRunning = true;
        try
        {
            if (await FileJobs.BeginAsync() is not { } ticket) return;

            try
            {
                // The question can stay up for a while: a new recording drops the retry.
                if (ReferenceEquals(_pendingRetry, pending) && ActiveRecordingMode == null && !IsTranscribing)
                    await RunPendingRetryAsync(pending, mode, ticket.Token);
            }
            finally
            {
                FileJobs.End(ticket);
            }
        }
        finally
        {
            _pendingRetryRunning = false;
        }
    }

    private async Task RunPendingRetryAsync(PendingRetry pending, Mode mode, CancellationToken replaced)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(replaced);
        using var handler = NewPendingRetryHandler();
        _activeTranscriptionCts = cts;
        _hotkeyBlocked = true;
        IsTranscribing = true;
        ShowJobStatus("recording.state.transcribing");
        ShowTranscribingRequested?.Invoke(this, EventArgs.Empty);
        // The clipboard as it is now: the one saved for the recording is as old as that.
        _pasteService?.StartRecordingSession();
        try
        {
            var result = await handler.RetryTranscriptionAsync(new TranscriptViewModel(pending.Row), mode, cts.Token);
            _activeTranscriptionCts = null;
            _pendingRetry = null;

            var text = PrepareInsertText(mode, result);
            var (pasteResult, lostTranscript) = await DeliverInsertTextAsync(text);
            SettleClipboard(pasteResult, text);
            if (_storageService.StoreAsM4A && pending.Row.AudioFilePath is { } audioPath)
            {
                // Never throws, as after a dictation.
                _ = FinishRecordingCompressionAsync(
                    StartRecordingCompression(_storageService.TryConvertWavToM4A, audioPath),
                    pending.Row.Id,
                    HistoryService.Instance.UpdateAudioFilePath,
                    HistoryService.Instance.DeleteAudioFile);
            }

            if (ShowPasteEndState(pasteResult)) return;

            if (pasteResult == SmartPasteResult.Failed && lostTranscript) ReportUndeliveredTranscript();
            HideOverlayRequested?.Invoke(this, EventArgs.Empty);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // Escape, or another file job took over. The row is as it was.
            ClosePendingRetry();
            StatusText = CancelledStatusText(cancelledFileTranscription: false);
        }
        catch (Exception ex)
        {
            // The handler has failed the row with this reason. The bar offers Retry again.
            ShowErrorToastRequested?.Invoke(this, TranscriptionFailureToast(ex));
            StatusText = TranscriptionFailureStatusText(ex);
            if (_pendingRetry == null) HideOverlayRequested?.Invoke(this, EventArgs.Empty);
            else ShowRetryRequested?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            _activeTranscriptionCts = null;
            _hotkeyBlocked = false;
            EndJobStatus();
            IsTranscribing = false;
            _toggleShortcutHeld = false;
            _pushToTalkMonitor.Reset();
            _shortcutService.ResetKeyboardState();
            _pasteService?.EndRecordingSession();
        }
    }

    /// <summary>History's retry, with the app the user dictated into as its context.</summary>
    private TranscriptionRetryHandler NewPendingRetryHandler()
    {
        var context = _capturedApplicationContext;
        var transcribe = TranscriptionRetryHandler.TranscribeWith(_transcriptionOrchestrator);
        return new TranscriptionRetryHandler(
            (audioPath, mode, vocabulary, provider, _, token, recordingId) => TranscribeRecordingOverride != null
                ? TranscribeRecordingOverride(audioPath, mode)
                : transcribe(audioPath, mode, vocabulary, provider, context, token, recordingId),
            row => HistoryService.Instance.UpdateTranscript(row),
            HistoryService.Instance.SaveRecordingId);
    }
}
