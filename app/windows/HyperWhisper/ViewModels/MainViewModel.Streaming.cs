using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HyperWhisper.Data.Entities;
using HyperWhisper.FileTranscription;
using HyperWhisper.Models;
using HyperWhisper.Localization;
using HyperWhisper.Services;
using HyperWhisper.Services.Streaming;
using HyperWhisper.Services.Transcription;
using HyperWhisper.Utilities;
using HyperWhisper.ViewModels.Base;
using System.Collections.ObjectModel;
using System.Windows.Media;

namespace HyperWhisper.ViewModels;

public partial class MainViewModel : ViewModelBase
{
    // The mode the streaming session started on (#2533). The History row is
    // labelled with it, so a mode switch mid-stream does not relabel the row,
    // as _activeRecordingMode does for batch dictation (#2241).
    private Mode? _streamingMode;

    // The streaming model the session started with, read from the same Streaming settings
    // the session factory built its config from. The History row is stamped with it, not
    // with the mode (live streaming does not run the mode's model).
    private PortableApplication.TranscriptionLabel? _streamingModelLabel;

    private bool IsStreamingActive() => _isStreamingSession || _isStreamingStarting || _isStoppingStreaming;

    private bool IsActiveStreamingGeneration(int generation) =>
        _isStreamingSession && generation == _streamingSessionGeneration;

    private string GetStreamingStartupFailureMessage() =>
        !string.IsNullOrWhiteSpace(_streamingFailureMessage)
            ? _streamingFailureMessage
            : "Streaming transcription connection could not be started.";

    /// <summary>
    /// Test seam (#2242): builds the streaming client for a session. Null in the app,
    /// which uses <see cref="StreamingTranscriptionSessionFactory.Create"/>.
    /// </summary>
    internal Func<IReadOnlyCollection<string>, Result<IStreamingTranscriptionClient>>? StreamingClientFactoryOverride { get; set; }

    /// <summary>
    /// Test seam (#2242): builds the microphone capture for a session. Null in the
    /// app, which opens a <see cref="StreamingAudioCapture"/>.
    /// </summary>
    internal Func<IStreamingAudioSource>? StreamingAudioSourceFactoryOverride { get; set; }

    private async Task StartStreamingRecordingAsync()
    {
        // The second capture entry point; see StartRecordingAsync for why the
        // guard is here rather than on the shortcut handler.
        if (OnboardingSession.IsActive)
        {
            LoggingService.Info("StartStreamingRecordingAsync: Ignored while the onboarding window is open");
            return;
        }

        if (_isStreamingStarting || _isStreamingSession)
            return;

        if (SelectedAudioDevice == null)
        {
            LoggingService.Warn($"StartStreamingRecordingAsync: No audio device - DeviceCount={AudioDevices.Count}");
            ShowErrorToastRequested?.Invoke(this, new ErrorToastEventArgs(
                Loc.S("errors.noMicrophone"),
                showSettingsButton: false));
            return;
        }

        // No local trial gate — local transcription is unlimited (open source).

        var vocabulary = _vocabularyService.GetVocabularyWords(100);
        var clientResult = StreamingClientFactoryOverride?.Invoke(vocabulary)
            ?? StreamingTranscriptionSessionFactory.Create(vocabulary).Map<IStreamingTranscriptionClient>(client => client);
        if (clientResult.IsFailure)
        {
            LoggingService.Warn($"StartStreamingRecordingAsync: {clientResult.Error}");
            ShowErrorToastRequested?.Invoke(this, new ErrorToastEventArgs(
                clientResult.Error ?? Loc.S("errors.recordingStartFailed"),
                showSettingsButton: true,
                openApiKeysManager: true));
            return;
        }

        _pasteService?.CaptureForegroundWindow();
        // Guarded: see TryCaptureApplicationContext in MainViewModel.cs
        // (HYPERWHISPER-Y5). Streaming names the same optional assembly.
        TryCaptureApplicationContext("start_streaming");
        _streamingFailureMessage = null;
        _streamingPastedFinalSegment = false;
        _streamingTargetLost = false;
        _streamingDurationLimitReached = false;
        _streamingLastPasteResult = SmartPasteResult.Failed;
        _streamingPendingFinalFallbackText = string.Empty;
        _streamingMode = SelectedMode;
        _streamingModelLabel = WindowsTranscriptionLabels.CaptureForStreaming(SettingsService.Instance);

        _streamingClient = clientResult.Value!;
        _streamingClient.ErrorReceived += OnStreamingErrorReceived;
        _streamingClient.FinalTranscriptSegmentReceived += OnStreamingFinalTranscriptSegmentReceived;
        _streamingClient.WarningReceived += OnStreamingWarningReceived;
        _streamingClient.SessionCompleted += OnStreamingSessionCompleted;
        _streamingClient.StateChanged += OnStreamingConnectionStateChanged;
        _isStreamingStarting = true;
        _streamingStartCancelledByUser = false;
        _streamingStartCts = new CancellationTokenSource(StreamingConnectionTimeout);
        _streamingSessionGeneration++;

        var providerName = GetStreamingProviderDisplayName();
        SentryService.AddBreadcrumb(
            "streaming_start_requested",
            "audio.streaming",
            data: new Dictionary<string, string> { ["provider"] = providerName });

        _streamingAudioCapture = StreamingAudioSourceFactoryOverride?.Invoke() ?? new StreamingAudioCapture();
        _streamingAudioCapture.AudioChunkAvailable += OnStreamingAudioChunkAvailable;
        _streamingAudioCapture.AudioLevelChanged += _audioLevelHandler;
        _streamingAudioCapture.BlockPeakDbfs += OnCaptureBlockPeak;

        AudioEnvironmentService.AudioEnvironmentRestoreClaim? audioRestoreClaim = null;

        try
        {
            ShowStreamingOverlayRequested?.Invoke(this, providerName);
            _pasteService?.StartRecordingSession();
            RaiseMicrophoneCaptureStarting();
            SuspendMicrophoneKeepWarm();

            if (SettingsService.Instance.AutoIncreaseMicVolume)
                _recorderService.BoostMicVolume(SelectedAudioDevice.DeviceNumber);

            audioRestoreClaim = AudioEnvironmentService.Instance.ClaimRestoreOwnershipForRecording();
            _audioEnvironmentState = audioRestoreClaim.InheritedRestoreState;
            var started = await _streamingClient.StartAsync(_streamingStartCts.Token);
            // StartAsync's own internal race-closing check (see StreamingTranscriptionClient) can
            // still lose to a terminal close/error landing on the receive-loop thread in the
            // instant right after it decided to return true - re-check State here too so a
            // dead-on-arrival connection never gets marked as an actively recording session.
            if (!started || _streamingClient.State == StreamingConnectionState.Error)
                throw new InvalidOperationException(GetStreamingStartupFailureMessage());

            _streamingAudioCapture.Start(SelectedAudioDevice.DeviceNumber, _streamingClient.AudioSampleRate);
        }
        catch (OperationCanceledException)
        {
            var failureMessage = _streamingFailureMessage;
            LoggingService.Warn(_streamingStartCancelledByUser
                ? "StartStreamingRecordingAsync: Streaming start cancelled by user"
                : "StartStreamingRecordingAsync: Streaming connection timed out");
            SentryService.AddBreadcrumb(
                _streamingStartCancelledByUser ? "streaming_start_cancelled" : "streaming_start_timeout",
                "audio.streaming",
                data: new Dictionary<string, string> { ["provider"] = providerName });
            HideOverlayRequested?.Invoke(this, EventArgs.Empty);
            await CleanupStreamingSessionAsync();
            CleanupFailedRecordingStart();

            if (!_streamingStartCancelledByUser)
            {
                var message = !string.IsNullOrWhiteSpace(failureMessage)
                    ? failureMessage
                    : "Streaming connection timed out. Check your internet connection and try again.";
                ShowErrorToastRequested?.Invoke(this, new ErrorToastEventArgs(
                    message,
                    showSettingsButton: false));
                StatusText = Loc.S("status.failed", message);
            }
            return;
        }
        catch (Exception ex)
        {
            var failureMessage = _streamingFailureMessage;
            LoggingService.Error($"StartStreamingRecordingAsync: Recording start failed - {ex.Message}", ex);
            SentryService.AddBreadcrumb(
                "streaming_start_failed",
                "audio.streaming",
                data: new Dictionary<string, string> { ["provider"] = providerName, ["errorType"] = ex.GetType().Name });
            HideOverlayRequested?.Invoke(this, EventArgs.Empty);
            await CleanupStreamingSessionAsync();
            CleanupFailedRecordingStart();

            var message = !string.IsNullOrWhiteSpace(failureMessage)
                ? failureMessage
                : !string.IsNullOrWhiteSpace(ex.Message)
                    ? ex.Message
                    : Loc.S("errors.recordingStartFailed");
            ShowErrorToastRequested?.Invoke(this, new ErrorToastEventArgs(
                message,
                showSettingsButton: false));
            StatusText = Loc.S("status.failed", message);
            return;
        }
        finally
        {
            _isStreamingStarting = false;
            _streamingStartCancelledByUser = false;
            _streamingStartCts?.Dispose();
            _streamingStartCts = null;
        }

        _isStreamingSession = true;
        IsRecording = true;
        ShowJobStatus("recording.state.recording");
        SoundEffectsService.Instance.PlayStartSound();
        _audioEnvironmentState = AudioEnvironmentService.Instance.PrepareForRecording(audioRestoreClaim!);
        SentryService.AddBreadcrumb(
            "streaming_started",
            "audio.streaming",
            data: new Dictionary<string, string> { ["provider"] = providerName });
        RecordingDuration = TimeSpan.Zero;
        _durationTimer?.Dispose();
        _durationTimer = new System.Timers.Timer(100);
        _durationTimer.Elapsed += (s, e) =>
        {
            RecordingDuration = _streamingAudioCapture?.Duration ?? TimeSpan.Zero;
            CheckStreamingTargetAvailability();
            CheckStreamingDurationLimit();
        };
        _durationTimer.Start();
    }

    private async Task StopStreamingRecordingAsync()
    {
        if (_isStoppingStreaming)
        {
            LoggingService.Debug("StopStreamingRecordingAsync: stop already in progress; ignoring duplicate request");
            return;
        }

        _isStoppingStreaming = true;
        _streamingStopDefersHeldSegments = true;
        LoggingService.LogPerformanceMarker("StreamingTranscriptionFlow", "StopStreamingRecordingAsync invoked");
        SentryService.AddBreadcrumb(
            "streaming_stop_requested",
            "audio.streaming",
            data: new Dictionary<string, string> { ["provider"] = GetStreamingProviderDisplayName() });
        _durationTimer?.Stop();
        _hotkeyBlocked = true;
        IsTranscribing = true;
        AdvanceJobStatus("recording.state.transcribing");
        ShowTranscribingRequested?.Invoke(this, EventArgs.Empty);

        Transcript? transcript = null;
        var streamingModelLabel = _streamingModelLabel;
        // Set once the success/copied hide is scheduled; the finally then leaves
        // the overlay up for it instead of hiding at once (#983).
        var overlayHideDeferred = false;

        try
        {
            var durationSeconds = RecordingDuration.TotalSeconds;

            _streamingAudioCapture?.Stop();
            _recorderService.RestoreMicVolume();
            RestoreAudioEnvironment();
            ResumeMicrophoneKeepWarm();
            IsRecording = false;

            var finalText = _streamingClient != null
                ? await _streamingClient.StopAsync()
                : string.Empty;

            finalText = TranscriptionTextProcessing.FinalizeStreamingText(finalText);
            if (string.IsNullOrWhiteSpace(finalText))
            {
                if (!string.IsNullOrWhiteSpace(_streamingFailureMessage))
                {
                    throw new InvalidOperationException(_streamingFailureMessage);
                }

                throw new TranscriptionException(
                    TranscriptionErrorCode.NoSpeechDetected,
                    Loc.S("errors.noSpeechDetected"),
                    GetStreamingProviderDisplayName());
            }

            // Off the UI thread (#1589): a locked database makes the insert wait 30 s.
            transcript = await CreateProcessingTranscriptOffUiThreadAsync(
                durationSeconds,
                _streamingMode?.Name,
                audioFilePath: null);

            transcript.Text = finalText;
            transcript.TranscribedText = finalText;
            transcript.Status = TranscriptStatus.Completed;
            transcript.TranscriptionProvider = GetStreamingProviderDisplayName();

            if (!string.IsNullOrWhiteSpace(_streamingFailureMessage) && !_streamingDurationLimitReached)
            {
                transcript.Status = TranscriptStatus.Failed;
                transcript.FailedReason = _streamingFailureMessage;
                HistoryService.Instance.UpdateTranscript(transcript);

                ShowErrorToastRequested?.Invoke(this, new ErrorToastEventArgs(
                    _streamingFailureMessage,
                    showSettingsButton: false));
                StatusText = Loc.S("status.failed", _streamingFailureMessage);
                return;
            }

            // No local usage recording — local transcription is unlimited (open source).

            // The streaming model, captured as the session started (a failed row above keeps
            // its provider label, as a failed batch row does).
            WindowsTranscriptionLabels.Stamp(transcript, streamingModelLabel);

            // #1495: the streaming chord that stopped this session can still be
            // down. Wait for its Shift/Alt/Win keys to come up (awaited, bounded)
            // before any paste below, or the Ctrl+V reaches the target as
            // Ctrl+Alt+V. Segments that arrive during the stop while a key is
            // still down, and every segment after one of them, are queued as
            // pending in order (see the segment handler), and the pending branch
            // below pastes them.
            if (SettingsService.Instance.AutoPasteEnabled && _pasteService != null)
            {
                await _pasteService.WaitForPasteModifiersReleasedAsync();
            }

            var textToProcess = finalText;

            var pasteResult = _streamingLastPasteResult;
            // From here a late segment pastes directly again, as before #1495:
            // the pending text is read on the next line and nothing re-reads it.
            _streamingStopDefersHeldSegments = false;
            var pendingFallbackText = TranscriptionTextProcessing.FinalizeStreamingText(_streamingPendingFinalFallbackText);
            if (!SettingsService.Instance.AutoPasteEnabled)
            {
                var spacedText = TranscriptionTextProcessing.AppendTrailingSpace(textToProcess, _settingsService.StreamingLanguage);
                var copied = _pasteService?.CopyToClipboard(spacedText) ?? false;
                pasteResult = copied ? SmartPasteResult.CopiedToClipboard : SmartPasteResult.Failed;
                LoggingService.Debug(copied
                    ? "MainViewModel: Auto-paste disabled, streaming text copied to clipboard only"
                    : "MainViewModel: Auto-paste disabled and the clipboard copy was refused; streaming text was not delivered");

                if (!copied)
                    ReportUndeliveredTranscript();
            }
            else if (!string.IsNullOrWhiteSpace(pendingFallbackText))
            {
                var targetAvailable = !_streamingTargetLost && _pasteService?.IsCapturedTargetAvailable() != false;
                pasteResult = targetAvailable
                    ? PasteStreamingFinalSegment(pendingFallbackText)
                    : SmartPasteResult.Failed;

                if (pasteResult == SmartPasteResult.Pasted)
                {
                    _streamingPendingFinalFallbackText = string.Empty;
                }
                else
                {
                    var spacedText = TranscriptionTextProcessing.AppendTrailingSpace(textToProcess, _settingsService.StreamingLanguage);
                    var copied = _pasteService?.CopyToClipboard(spacedText) ?? false;
                    if (pasteResult != SmartPasteResult.SecureFieldSkipped)
                    {
                        pasteResult = copied ? SmartPasteResult.CopiedToClipboard : SmartPasteResult.Failed;
                        LoggingService.Warn(copied
                            ? "MainViewModel: Streaming pending final segment paste failed; copied full transcript to clipboard"
                            : "MainViewModel: Streaming pending final segment paste failed and the clipboard copy was refused; text was not delivered");

                        if (!copied)
                            ReportUndeliveredTranscript();
                    }
                    else
                    {
                        LoggingService.Info("MainViewModel: Streaming pending final segment hit secure field; full transcript left on clipboard for manual paste");
                    }
                }
            }
            else if (!_streamingPastedFinalSegment && !_streamingTargetLost)
            {
                pasteResult = PasteStreamingFinalSegment(textToProcess);
            }

            // SecureFieldSkipped intentionally left the transcription on the clipboard
            // for manual paste — restoring the old clipboard would wipe it. Skip restore.
            if (pasteResult != SmartPasteResult.SecureFieldSkipped)
            {
                _pasteService?.ScheduleClipboardRestore();
            }
            HistoryService.Instance.UpdateTranscript(transcript);
            SentryService.AddBreadcrumb(
                "streaming_saved",
                "audio.streaming",
                data: new Dictionary<string, string>
                {
                    ["provider"] = GetStreamingProviderDisplayName(),
                    ["durationSeconds"] = ((int)durationSeconds).ToString()
                });

            // The success/copied state holds on a deferred hide, not on an await
            // here, so the finally below unblocks the hotkey at once (#983).
            overlayHideDeferred = ShowPasteEndState(pasteResult);
        }
        catch (Exception ex)
        {
            var failureWritten = transcript == null || MarkTranscriptAsGenericFailure(transcript, ex);

            // If the guard no-op'd because the transcript was already persisted as
            // Completed (some other path already wrote a result), don't show a
            // misleading "transcription failed" toast/status on top of it.
            if (failureWritten)
            {
                ShowErrorToastRequested?.Invoke(this, TranscriptionFailureToast(ex));

                StatusText = TranscriptionFailureStatusText(ex);
            }
        }
        finally
        {
            // SAFETY NET: Ensure the transcript is never left stuck in Processing.
            // If any code path above returned or threw without writing a terminal
            // status, flip it to Failed here so the History row doesn't spin forever.
            // See tasks/windows/phils-feedback/05-processing-audio-stuck-state.md
            EnsureTranscriptTerminalStatus(transcript);

            if (!overlayHideDeferred)
                HideOverlayRequested?.Invoke(this, EventArgs.Empty);
            try
            {
                await CleanupStreamingSessionAsync();
            }
            finally
            {
                _hotkeyBlocked = false;
                EndJobStatus();
                IsTranscribing = false;
                _toggleShortcutHeld = false;
                _pushToTalkMonitor.Reset();
                _shortcutService.ResetKeyboardState();
                _pasteService?.EndRecordingSession();
                _isStoppingStreaming = false;
                _streamingStopDefersHeldSegments = false;
            }
        }
    }

    private void OnStreamingFinalTranscriptSegmentReceived(string segment)
    {
        var generation = _streamingSessionGeneration;
        OnStreamingFinalTranscriptSegmentReceived(segment, generation);
    }

    private void OnStreamingFinalTranscriptSegmentReceived(string segment, int generation)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(() => OnStreamingFinalTranscriptSegmentReceived(segment, generation));
            return;
        }

        if (!IsActiveStreamingGeneration(generation))
            return;

        if (!SettingsService.Instance.AutoPasteEnabled)
            return;

        if (!CheckStreamingTargetAvailability())
            return;

        // #1495: a segment flushed while the user still holds the stop chord
        // would be pasted as Ctrl+Alt+V (or Ctrl+Shift+V). This handler cannot
        // wait - an await here would let the stop path read the session state
        // before this segment is delivered - so it hands the segment to the stop
        // path, which waits for the keys and pastes its pending text. Once text
        // is pending, later segments in the stop window queue behind it even if
        // the keys are up, or they would be typed before it.
        if (ShouldDeferStreamingSegmentToStopPath(
                _streamingStopDefersHeldSegments,
                _pasteService?.AnyPasteModifierHeld == true,
                _streamingPendingFinalFallbackText))
        {
            LoggingService.Info("MainViewModel: Streaming final segment arrived during the stop while a key is held or text is already queued; queued for the stop path's paste");
            AppendStreamingPendingFallback(segment);
            return;
        }

        // Mid-session, nothing waits: SmartPaste itself releases any Shift, Alt
        // or Win key still down right before its Ctrl+V.
        _streamingLastPasteResult = PasteStreamingFinalSegment(segment);
        if (_streamingLastPasteResult == SmartPasteResult.Pasted)
        {
            _streamingPastedFinalSegment = true;
        }
        else if (_streamingLastPasteResult == SmartPasteResult.Failed)
        {
            AppendStreamingPendingFallback(segment);
        }
    }

    /// <summary>
    /// #1495: whether a final segment that arrives now goes to the stop path's
    /// pending text instead of being pasted at once. Only inside the stop window
    /// (from the start of the stop until the stop path reads the pending text).
    /// There it is deferred when a Shift/Alt/Win key is held, and also whenever
    /// text is already pending: the stop path pastes the pending text last, so a
    /// direct paste now would land before the earlier, queued segment.
    /// </summary>
    internal static bool ShouldDeferStreamingSegmentToStopPath(
        bool inStopWindow, bool pasteModifierHeld, string? pendingText)
    {
        if (!inStopWindow)
            return false;

        return pasteModifierHeld || !string.IsNullOrWhiteSpace(pendingText);
    }

    private void AppendStreamingPendingFallback(string segment)
    {
        _streamingPendingFinalFallbackText = AppendStreamingPendingText(_streamingPendingFinalFallbackText, segment);
    }

    /// <summary>
    /// Appends a final segment to the pending text, after what is already there,
    /// with one space between them.
    /// </summary>
    internal static string AppendStreamingPendingText(string? pending, string segment)
    {
        var cleaned = TranscriptionTextProcessing.FinalizeStreamingText(segment);
        if (string.IsNullOrWhiteSpace(cleaned))
            return pending ?? string.Empty;

        return string.IsNullOrWhiteSpace(pending)
            ? cleaned
            : TranscriptionTextProcessing.FinalizeStreamingText($"{pending} {cleaned}");
    }

    private bool CheckStreamingTargetAvailability()
    {
        if (!_isStreamingSession ||
            _streamingTargetLost ||
            !SettingsService.Instance.AutoPasteEnabled ||
            _pasteService?.IsCapturedTargetAvailable() != false)
        {
            return true;
        }

        _streamingTargetLost = true;
        LoggingService.Warn("Streaming target window lost; stopping streaming session");
        SentryService.AddBreadcrumb("streaming_target_lost", "audio.streaming");

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(async () => await StopStreamingRecordingAsync());
        }
        else
        {
            _ = StopStreamingRecordingAsync();
        }

        return false;
    }

    /// <summary>
    /// Run <paramref name="action"/> on the UI dispatcher: posted via BeginInvoke
    /// from background threads, invoked inline when already on the UI thread (or
    /// when no dispatcher exists).
    /// </summary>
    private static void DispatchToUi(Action action)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(action);
        }
        else
        {
            action();
        }
    }

    private void CheckRecordingDurationLimit()
    {
        if (!IsRecording ||
            _isStreamingSession ||
            _recordingDurationLimitReached ||
            RecordingDuration < EffectiveMaxRecordingDuration)
        {
            return;
        }

        _recordingDurationLimitReached = true;
        LoggingService.Warn("Recording duration limit reached; auto-stopping session");
        SentryService.AddBreadcrumb("recording_duration_limit_reached", "audio.recording");

        // The async helper re-checks recording state once on the UI thread —
        // the session may have stopped between this tick and the dispatch.
        DispatchToUi(() => _ = AutoStopRecordingAfterDurationLimitAsync());
    }

    private async Task AutoStopRecordingAfterDurationLimitAsync()
    {
        if (!IsRecording || _isStreamingSession || IsTranscribing)
        {
            return;
        }

        ShowErrorToastRequested?.Invoke(this, new ErrorToastEventArgs(
            Loc.S("errors.recordingDurationLimit"),
            showSettingsButton: false));
        await StopRecordingAndTranscribeAsync();
    }

    private void CheckStreamingDurationLimit()
    {
        if (!_isStreamingSession ||
            _streamingDurationLimitReached ||
            RecordingDuration < EffectiveMaxRecordingDuration)
        {
            return;
        }

        _streamingDurationLimitReached = true;
        // Set BEFORE the dispatch: the stop path reads this field to explain the
        // session end, and the dispatched toast must observe it too.
        _streamingFailureMessage = Loc.S("errors.streamingDurationLimit");
        LoggingService.Warn("Streaming duration limit reached; stopping session");
        SentryService.AddBreadcrumb("streaming_duration_limit_reached", "audio.streaming");

        DispatchToUi(() =>
        {
            // Toast first, then stop — the stop path clears session state the
            // toast message derives from.
            ShowErrorToastRequested?.Invoke(this, new ErrorToastEventArgs(
                _streamingFailureMessage,
                showSettingsButton: false));
            _ = StopStreamingRecordingAsync();
        });
    }

    private SmartPasteResult PasteStreamingFinalSegment(string segment)
    {
        var spacedText = TranscriptionTextProcessing.AppendTrailingSpace(segment, _settingsService.StreamingLanguage);
        return _pasteService?.SmartPaste(spacedText) ?? SmartPasteResult.Failed;
    }

    private async void OnStreamingAudioChunkAvailable(byte[] chunk)
    {
        try
        {
            if (_streamingClient != null)
            {
                await _streamingClient.SendAudioAsync(chunk);
            }
        }
        catch (Exception ex)
        {
            LoggingService.Warn($"Streaming audio send failed: {ex.Message}");
        }
    }

    private void OnStreamingErrorReceived(string message)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(() => OnStreamingErrorReceived(message));
            return;
        }

        _streamingFailureMessage = message;
        StatusText = Loc.S("status.failed", message);
        LoggingService.Error($"Streaming provider error: {message}");
        SentryService.AddBreadcrumb("streaming_provider_error", "audio.streaming");

        if (_isStreamingSession && IsRecording)
        {
            _ = StopStreamingRecordingAsync();
        }
    }

    private void OnStreamingWarningReceived(string message)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(() => OnStreamingWarningReceived(message));
            return;
        }

        LoggingService.Warn($"Streaming warning: {message}");
        SentryService.AddBreadcrumb("streaming_provider_warning", "audio.streaming");
        ShowErrorToastRequested?.Invoke(this, new ErrorToastEventArgs(
            message,
            showSettingsButton: false));
    }

    private void OnStreamingConnectionStateChanged(StreamingConnectionState state)
    {
        StreamingConnectionStateChanged?.Invoke(this, state);
    }

    private void CancelStreamingStart()
    {
        if (!_isStreamingStarting)
            return;

        _streamingStartCancelledByUser = true;
        LoggingService.Info("Cancelling streaming connection attempt");
        SentryService.AddBreadcrumb("streaming_start_cancel_requested", "audio.streaming");
        _streamingStartCts?.Cancel();
    }

    private void OnStreamingSessionCompleted(double durationSeconds, double creditsUsed)
    {
        LoggingService.Info($"Streaming session complete: {durationSeconds:F2}s, {creditsUsed:F2} credits");
        SentryService.AddBreadcrumb(
            "streaming_session_complete",
            "audio.streaming",
            data: new Dictionary<string, string>
            {
                ["provider"] = GetStreamingProviderDisplayName(),
                ["durationSeconds"] = durationSeconds.ToString("F2"),
                ["creditsUsed"] = creditsUsed.ToString("F2")
            });

        var provider = StreamingTranscriptionProviderExtensions.FromStorageValue(_settingsService.StreamingProvider);
        if (provider != StreamingTranscriptionProvider.HyperWhisperCloud)
            return;

        var cloudManager = HyperWhisperCloudManager.Instance;
        cloudManager.InvalidateCache();
        _ = RefreshHyperWhisperCloudCreditsAfterStreamingAsync();
    }

    private static async Task RefreshHyperWhisperCloudCreditsAfterStreamingAsync()
    {
        try
        {
            await HyperWhisperCloudManager.Instance.RefreshCreditsAsync();
        }
        catch (Exception ex)
        {
            LoggingService.Warn($"Streaming credit refresh failed: {ex.Message}");
        }
    }

    private async Task CleanupStreamingSessionAsync()
    {
        _isStreamingSession = false;
        _streamingSessionGeneration++;
        _streamingFailureMessage = null;
        _streamingTargetLost = false;
        _streamingMode = null;
        _streamingModelLabel = null;

        if (_streamingAudioCapture != null)
        {
            _streamingAudioCapture.AudioChunkAvailable -= OnStreamingAudioChunkAvailable;
            _streamingAudioCapture.AudioLevelChanged -= _audioLevelHandler;
            _streamingAudioCapture.BlockPeakDbfs -= OnCaptureBlockPeak;
            _streamingAudioCapture.Dispose();
            _streamingAudioCapture = null;
        }

        if (_streamingClient != null)
        {
            _streamingClient.ErrorReceived -= OnStreamingErrorReceived;
            _streamingClient.FinalTranscriptSegmentReceived -= OnStreamingFinalTranscriptSegmentReceived;
            _streamingClient.WarningReceived -= OnStreamingWarningReceived;
            _streamingClient.SessionCompleted -= OnStreamingSessionCompleted;
            _streamingClient.StateChanged -= OnStreamingConnectionStateChanged;
            await _streamingClient.DisposeAsync();
            _streamingClient = null;
        }
    }

    private string GetStreamingProviderDisplayName()
    {
        var provider = StreamingTranscriptionProviderExtensions.FromStorageValue(_settingsService.StreamingProvider);
        return $"{provider.DisplayName()} (Streaming)";
    }
}
