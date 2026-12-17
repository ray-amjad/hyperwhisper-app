using HyperWhisper.Data.Entities;
using HyperWhisper.Linux.Platform.Audio;
using HyperWhisper.Linux.Platform.Desktop;
using HyperWhisper.Linux.Platform.Files;
using HyperWhisper.LiveStreaming;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.Platform.Abstractions.Audio;
using HyperWhisper.PortableApplication.Audio;
using HyperWhisper.PortableApplication.Persistence;
using HyperWhisper.PortableApplication.Transcription;
using HyperWhisper.PortableApplication.ViewModels;
using HyperWhisper.SharedCore;
using HyperWhisper.Linux.Overlay;
using HyperWhisper.Diagnostics;
using System.Text;

namespace HyperWhisper.Linux;

internal sealed class LinuxInteractionRecordingSession : IInteractionRecordingSession
{
    private readonly ApplicationShellViewModel _viewModel;
    private readonly TranscriptionWorkflow _workflow;
    private readonly LinuxDesktopServices _services;
    private readonly LinuxContextCaptureCoordinator _contextCapture;
    private readonly LiveStreamingModeRouter _liveRouter;
    private readonly ITranscriptionPostProcessor _postProcessor;
    private readonly HistoryRepository _history;
    private readonly ILinuxRecordingOverlayFeedback _overlay;
    private readonly LinuxLifecycleDiagnostics? _diagnostics;
    // The live "No sound from {mic}" rule (#2411), fed by both capture paths' block peaks.
    private readonly MicSilenceWatcher _micSilence;
    private ApplicationContextSnapshot? _context;
    private Mode? _mode;
    private Transcript? _liveTranscript;
    // The streaming model the live session started with (LinuxLiveTranscriptionFinalizer.ModelLabelFor).
    private HyperWhisper.PortableApplication.TranscriptionLabel? _liveModelLabel;
    private IAudioEnvironmentSession? _audioEnvironment;
    private int _audioPrepared;
    private bool _streaming;
    /// <summary>This batch recording saves its transcript to a Quick Capture text file instead of
    /// pasting it (macOS QuickCaptureContext). Set by a Quick Capture start or by the Quick Capture
    /// shortcut during an ordinary recording; every start decides it afresh and ClearSession drops it.</summary>
    private bool _quickCapture;
    private readonly Func<string, string> _text;
    private readonly Func<DateTime> _localNow;
    private readonly ITextInjectionService _quickCaptureClipboard;
    private bool _showingCancelConfirmation;
    private TextInjectionOutcome? _lastInjectionOutcome;
    private readonly object _liveDeliveryGate = new();
    private Task _liveDeliveryTail = Task.CompletedTask;
    private CancellationTokenSource? _liveDeliveryCancellation;
    private readonly StringBuilder _liveFinalText = new();

    /// <summary>
    /// The streaming language in force for this delivery, snapshotted when it
    /// begins so a mid-stream settings change cannot make the injected text and
    /// the saved history text disagree (issue #286). The separator itself is
    /// resolved per segment by <see cref="SharedCoreBridge.SegmentSeparator"/>,
    /// because the default value of this setting is <c>"auto"</c> — see there.
    /// </summary>
    private string? _liveStreamingLanguage;
    private PortableCursorContext _cursorContext = PortableCursorContext.Unknown;

    // The in-progress status lines this session writes. Each one is true only while a recording or
    // a stream runs, so ReleaseRecordingStatus puts "Ready" back when one is left after the end (#958).
    private const string RecordingStatus = "Recording…";
    private const string LiveRecordingStatus = "Live transcription recording…";
    private const string LiveReceivingStatus = "Live transcription receiving speech…";
    internal const string BatchInjectionFailedStatus = "Transcription saved, but text injection failed";

    public LinuxInteractionRecordingSession(
        ApplicationShellViewModel viewModel,
        TranscriptionWorkflow workflow,
        LinuxDesktopServices services,
        LinuxContextCaptureCoordinator contextCapture,
        ITranscriptionPostProcessor postProcessor,
        HistoryRepository history,
        ILinuxRecordingOverlayFeedback overlay,
        LinuxLifecycleDiagnostics? diagnostics = null,
        MicSilenceWatcher? micSilence = null,
        Func<string, string>? text = null,
        Func<DateTime>? localNow = null,
        ITextInjectionService? quickCaptureClipboard = null)
    {
        _text = text ?? FallbackText;
        _localNow = localNow ?? (() => DateTime.Now);
        _quickCaptureClipboard = quickCaptureClipboard ?? services?.TextInjection
            ?? throw new ArgumentNullException(nameof(services));
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _workflow = workflow ?? throw new ArgumentNullException(nameof(workflow));
        _services = services ?? throw new ArgumentNullException(nameof(services));
        _contextCapture = contextCapture ?? throw new ArgumentNullException(nameof(contextCapture));
        _postProcessor = postProcessor ?? throw new ArgumentNullException(nameof(postProcessor));
        _history = history ?? throw new ArgumentNullException(nameof(history));
        _overlay = overlay ?? throw new ArgumentNullException(nameof(overlay));
        _diagnostics = diagnostics;
        _liveRouter = new LiveStreamingModeRouter(new LinuxLiveStreamingCredentialSource(services.CredentialStore));
        _services.AudioRecorder.AudioLevelChanged += OnAudioLevelChanged;
        _services.LiveStreaming.AudioLevelChanged += OnAudioLevelChanged;
        _services.LiveStreaming.ConnectionStateChanged += OnStreamingConnectionStateChanged;
        _services.LiveTranscripts.TranscriptReceived += OnLiveTranscriptReceived;
        _micSilence = micSilence ?? new MicSilenceWatcher();
        _micSilence.WarningChanged += OnMicSilenceChanged;
        if (_services.AudioRecorder is IAudioBlockPeakSource recorderPeaks)
            recorderPeaks.BlockPeakDbfs += OnBlockPeakDbfs;
        _services.LiveStreaming.BlockPeakDbfs += OnBlockPeakDbfs;
    }

    /// <summary>The name of the device the current recording opened, for its "No sound from {mic}"
    /// warning; read with the device id before the start's awaits, so a picker change mid-start or
    /// mid-recording cannot rename it.</summary>
    public string? ActiveMicrophoneName { get; private set; }

    public bool IsActive => _streaming
        ? _services.LiveStreaming.IsRunning
        : _workflow.Snapshot.State is TranscriptionWorkflowState.Recording
            or TranscriptionWorkflowState.Stopping or TranscriptionWorkflowState.Transcribing
            or TranscriptionWorkflowState.Retrying;
    public bool IsStreaming => _streaming;
    /// <summary>A live stream that lost its connection is no longer active but is still held
    /// until Stop or Cancel clears it, so Stop must reach it (#1246).</summary>
    public bool HasOpenSession => IsActive || IsLiveCaptureActive;
    /// <summary>A recording or stream is live, or its StopAsync is still finishing it: the live-stream
    /// finalization (post-processing, injection, history save) runs after IsActive has gone false.
    /// The stop flag is only set once StopAsync passed its IsActive check, and its finally always clears
    /// it, so a failed start, a cancel or an error never leaves this true (#1190).</summary>
    public bool IsRecordingOrFinishing => IsActive || Volatile.Read(ref _finishing);
    private bool _finishing;
    /// <summary>A live start has shown the streaming overlay and is still connecting: in flight, though
    /// neither IsActive nor IsLiveCaptureActive is true yet. Flips raise ActivityChanged (#2038, #2599).</summary>
    public bool IsLiveStarting => Volatile.Read(ref _liveStarting);
    /// <summary>A live stream started and no stop or cancel has begun; Home's record row follows it (#1187).
    /// Narrower than IsStreaming, which stays true through finalization and after a failed start.</summary>
    public bool IsLiveCaptureActive => Volatile.Read(ref _liveCaptureActive);
    public event EventHandler? LiveCaptureChanged;
    private bool _liveCaptureActive;
    /// <summary>The live worker ended while capture was still live: no Stop or Cancel had begun (#2250).</summary>
    public event EventHandler? LiveSessionEnded;

    private void SetLiveCapture(bool value)
    {
        if (Volatile.Read(ref _liveCaptureActive) == value) return;
        Volatile.Write(ref _liveCaptureActive, value);
        LiveCaptureChanged?.Invoke(this, EventArgs.Empty);
        RaiseActivityChanged();
    }

    /// <summary>Something <see cref="HomeRecordingState"/> or <see cref="IsRecordingOrFinishing"/> reads
    /// changed: a live start began or ended, live capture began or ended, the stream's connection failed,
    /// its worker ended while the stream is still held, or a stop finished. Raised on any thread; a UI
    /// subscriber marshals (#2038, #2599).</summary>
    public event EventHandler? ActivityChanged;
    private bool _liveConnectionFailed;
    /// <summary>A live start has shown the streaming overlay and has not returned yet: the connect phase
    /// before live capture is on. StartAsync's finally always clears it, so a refused, failed or thrown
    /// start never leaves Home on Recording (#2038).</summary>
    private bool _liveStarting;

    /// <summary>A Stop (often the coordinator's auto-stop, #2278) began on a live stream that had already
    /// failed: its connection was in the error state or its worker was gone. Home keeps Failed through
    /// that stop's finalization, while the overlay is still red, instead of dropping to the workflow's Idle
    /// the moment the stop clears live capture. StopAsync's finally always clears it (#2038).</summary>
    private bool _stoppingFailedLive;

    private void SetStoppingFailedLive(bool value)
    {
        if (Volatile.Read(ref _stoppingFailedLive) == value) return;
        Volatile.Write(ref _stoppingFailedLive, value);
        RaiseActivityChanged();
    }

    private void SetLiveStarting(bool value)
    {
        if (Volatile.Read(ref _liveStarting) == value) return;
        Volatile.Write(ref _liveStarting, value);
        RaiseActivityChanged();
    }

    private void RaiseActivityChanged()
    {
        try { ActivityChanged?.Invoke(this, EventArgs.Empty); } catch { }
    }

    /// <summary>The state name Home's "State: {0}" caption shows (#2038). A live stream never drives the
    /// batch workflow, so its caption read Idle for the whole stream and through a held failure. While
    /// live capture is on, the caption reads Recording, or Failed once the connection is in its error
    /// state or the worker is gone (the stream held until Stop, #1246); otherwise the workflow's own state.
    /// The start's connect phase counts as live from the moment the overlay appears: Recording, or Failed
    /// once the overlay turns red; the worker is not running yet, which is not a failure there.</summary>
    public string? HomeRecordingState(string? workflowState)
    {
        // Read with _finishing, so a late error that lands after the stop's finally can never stick.
        if (Volatile.Read(ref _stoppingFailedLive) && Volatile.Read(ref _finishing))
            return nameof(TranscriptionWorkflowState.Failed);
        var starting = Volatile.Read(ref _liveStarting);
        return MapHomeRecordingState(workflowState, IsLiveCaptureActive || starting, IsActive || starting,
            Volatile.Read(ref _liveConnectionFailed));
    }

    /// <summary>The raw workflow state names are reused on purpose: the caption already shows them untranslated.</summary>
    internal static string? MapHomeRecordingState(string? workflowState, bool liveCaptureActive, bool liveRunning, bool liveConnectionFailed)
    {
        if (!liveCaptureActive) return workflowState;
        return liveConnectionFailed || !liveRunning
            ? nameof(TranscriptionWorkflowState.Failed)
            : nameof(TranscriptionWorkflowState.Recording);
    }
    /// <summary>PrepareAudio ran and no restore has taken it yet, true even before IsActive (#1038); or a restore that was
    /// taken is still waiting out its delay, which the quit must not outlive.</summary>
    public bool HasAudioToRestore => Volatile.Read(ref _audioPrepared) != 0
        || _services.AudioEnvironment is LinuxAudioEnvironmentService { HasPendingRestore: true };

    public ValueTask<PlatformResult> StartAsync(
        InteractionRecordingKind kind,
        CancellationToken cancellationToken = default) => StartAsync(kind, quickCapture: false, cancellationToken);

    public ValueTask<PlatformResult> StartQuickCaptureAsync(CancellationToken cancellationToken = default) =>
        StartAsync(InteractionRecordingKind.Batch, quickCapture: true, cancellationToken);

    /// <summary>The Quick Capture shortcut pressed during an ordinary batch recording: it stops into a
    /// file, as on macOS. A live stream is never re-routed.</summary>
    public void RouteToQuickCapture()
    {
        if (!_streaming && HasOpenSession) _quickCapture = true;
    }

    /// <summary>The recording in progress saves to a Quick Capture file.</summary>
    public bool IsQuickCapture => _quickCapture;

    private async ValueTask<PlatformResult> StartAsync(
        InteractionRecordingKind kind,
        bool quickCapture,
        CancellationToken cancellationToken)
    {
        try { return await StartCoreAsync(kind, quickCapture, cancellationToken); }
        catch (OperationCanceledException)
        {
            await ReportAsync(DiagnosticComponent.Audio, DiagnosticOutcome.Cancelled);
            await RestoreAudioAsync();
            ClearSession();
            _overlay.Cancelled();
            throw;
        }
        catch
        {
            _micSilence.Stop();
            await ReportAsync(DiagnosticComponent.Audio, DiagnosticOutcome.Failed);
            _overlay.Failed(LinuxRecordingOverlayError.RecordingFailed);
            throw;
        }
        // The start returned: live capture is on, or the start failed and Home goes back to the
        // workflow's state (#2038).
        finally { SetLiveStarting(false); }
    }

    private async ValueTask<PlatformResult> StartCoreAsync(
        InteractionRecordingKind kind,
        bool quickCapture,
        CancellationToken cancellationToken)
    {
        await ReportAsync(DiagnosticComponent.Audio, DiagnosticOutcome.Started);
        if (kind == InteractionRecordingKind.Streaming && !_viewModel.Settings.StreamingEnabled)
            return PlatformResult.Failure("interaction.streaming_disabled", "Enable live transcription before starting a streaming session.");
        if (IsActive) return PlatformResult.Failure("interaction.already_recording", "A transcription is already active.");
        // Quick Capture records with its pinned mode when that mode still exists, else the selected
        // one ("Selected mode"), as macOS and Windows do.
        _mode = (quickCapture ? PinnedQuickCaptureMode() : null)
            ?? _viewModel.Modes.Selected ?? _viewModel.Modes.Items.FirstOrDefault(item => item.IsDefault)
            ?? _viewModel.Modes.Items.FirstOrDefault();
        if (_mode is null)
        {
            _overlay.Failed(LinuxRecordingOverlayError.RecordingFailed);
            return PlatformResult.Failure("interaction.mode_missing", "Create a transcription mode before recording.");
        }
        // #627: refuse both recording kinds when nothing is selected, not just the batch one. See
        // LinuxRecordingInputDeviceGate for why the streaming fallback recorded a sink monitor.
        // Read the picker once: the id this recording opens and the name its "No sound from {mic}" warning
        // shows (#2411) come from the same device, even if the picker changes during the awaits below.
        var selectedDevice = _viewModel.Recording?.SelectedAudioDevice;
        var selectedDeviceId = selectedDevice?.Id;
        var selectedDeviceName = selectedDevice?.Name;
        var deviceGate = LinuxRecordingInputDeviceGate.Check(selectedDeviceId);
        if (deviceGate.IsFailure)
        {
            await ReportAsync(DiagnosticComponent.Audio, DiagnosticOutcome.Failed);
            _overlay.Failed(LinuxRecordingOverlayErrorMapper.FromCode(deviceGate.Error!.Code, transcription: false));
            return deviceGate;
        }

        _cursorContext = MapCursorContext(
            await _services.InsertionContext.GetCursorContextAsync(cancellationToken));

        var captured = await _contextCapture.CaptureAsync(_mode.EnableScreenOCR, cancellationToken: cancellationToken);
        _context = captured.Snapshot;
        if (captured.OcrFailure is not null)
        {
            await ReportAsync(DiagnosticComponent.Portal, DiagnosticOutcome.Degraded);
            _viewModel.Status.Failure(captured.OcrFailure.Code, captured.OcrFailure.Message);
        }
        else if (_mode.EnableScreenOCR)
            await ReportAsync(DiagnosticComponent.Portal, DiagnosticOutcome.Succeeded);

        _streaming = kind == InteractionRecordingKind.Streaming;
        _quickCapture = quickCapture && !_streaming;
        if (_streaming)
        {
            BeginLiveDelivery();
            _services.LivePreview.Begin();
        }
        if (_streaming)
        {
            // The overlay shows the stream from here, connecting; Home reads Recording with it (#2038).
            SetLiveStarting(true);
            _overlay.StreamingStarted(LinuxOverlayModeLabel.Create(_mode.Name));
        }
        else _overlay.RecordingStarted(LinuxOverlayModeLabel.Create(_mode.Name));
        // The gate above proved this is a real, enumerated, user-selectable source, so no `"default"`
        // sentinel reaches PrepareAudio, parec, or `@DEFAULT_SOURCE@` from here.
        var deviceId = selectedDeviceId!;
        // #2411: capture can deliver blocks inside the start below, before it returns (the batch workflow
        // and the live controller await more work after the device opens). Listen from here so speech in
        // that window counts; the clock itself still starts only once the start succeeded. A failed start
        // goes through ClearSession, which stops the watcher, so nothing stale survives it.
        ActiveMicrophoneName = selectedDeviceName;
        _micSilence.Listen();
        PrepareAudio(deviceId);
        PlatformResult started;
        if (_streaming)
            started = await StartStreamingAsync(deviceId, cancellationToken);
        else
        {
            var result = await _workflow.StartRecordingAsync(cancellationToken);
            started = result.IsSuccess
                ? PlatformResult.Success()
                : PlatformResult.Failure("workflow.start_failed", result.Failure?.Message ?? "Recording could not start.");
        }

        if (started.IsFailure)
        {
            if (_streaming)
            {
                // The overlay turns red: Home reads Failed with it until the start returns (#2038).
                Volatile.Write(ref _liveConnectionFailed, true);
                RaiseActivityChanged();
                _overlay.StreamingConnectionChanged(LinuxStreamingOverlayConnectionState.Error);
            }
            await ReportAsync(DiagnosticComponent.Audio, DiagnosticOutcome.Failed);
            await RestoreAudioAsync();
            ClearSession();
            _overlay.Failed(LinuxRecordingOverlayErrorMapper.FromCode(started.Error?.Code, transcription: false));
            return started;
        }
        // Capture is running now: the 2 s "No sound from {mic}" clock starts here, not at the hotkey, unless
        // a block was already heard while the start was still finishing (#2411).
        _micSilence.Start();
        await ReportAsync(DiagnosticComponent.Audio, DiagnosticOutcome.Succeeded);
        if (_viewModel.Settings.EnableSoundEffects) _ = _services.SoundEffects.Play(SoundEffect.RecordingStarted);
        _viewModel.Status.Success(_streaming ? LiveRecordingStatus : RecordingStatus);
        if (_streaming)
        {
            SetLiveCapture(true);
            WatchLiveSessionEnd();
        }
        return PlatformResult.Success();
    }

    /// <summary>The controller already stops the microphone when its worker ends, but the session
    /// stays held until Stop (#1246), so the overlay kept counting and the error waited for the
    /// user's Stop (#2250). Tell the coordinator, which ends the session through Stop at once.</summary>
    private void WatchLiveSessionEnd()
    {
        var completion = _services.LiveStreaming.Completion;
        if (completion is null) return;
        _ = completion.ContinueWith(
            static (ended, state) =>
            {
                var session = (LinuxInteractionRecordingSession)state!;
                // Stop and Cancel clear live capture before they touch the controller, so this
                // is the worker ending on its own, and only for the session that is still current.
                if (!session.IsLiveCaptureActive
                    || !ReferenceEquals(session._services.LiveStreaming.Completion, ended)) return;
                // The stream is held now (IsActive went false): Home reads Failed until Stop (#2038).
                session.RaiseActivityChanged();
                try { session.LiveSessionEnded?.Invoke(session, EventArgs.Empty); } catch { }
            },
            this, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private async Task<PlatformResult> StartStreamingAsync(string deviceId, CancellationToken cancellationToken)
    {
        var identity = _services.DeviceIdentity.GetDeviceIdentity();
        _ = LiveStreamingModeRouter.TryProvider(
            _viewModel.Settings.StreamingProvider, out _, out _, out var usesLicense);
        if (usesLicense && identity.IsFailure)
            return PlatformResult.Failure(identity.Error!.Code, identity.Error.Message);
        var resolved = await _liveRouter.ResolveAsync(new LiveStreamingModeSettings(
            _mode!.Id.ToString("D"),
            Enabled: true,
            _viewModel.Settings.StreamingProvider,
            deviceId,
            _viewModel.Settings.StreamingLanguage,
            _mode.CustomVocabulary,
            LinuxLiveStreamingSettingsMapper.ModelForProvider(
                _viewModel.Settings.StreamingProvider, _viewModel.Settings.StreamingModel),
            _viewModel.Settings.StreamingFastFormatting,
            identity.Value?.Id,
            _viewModel.Settings.StreamingCloudTier),
            _viewModel.Vocabulary.Items.Select(item => item.Word).ToArray(), cancellationToken);
        if (resolved.IsFailure) return PlatformResult.Failure(resolved.Error!.Code, resolved.Error.Message);
        var started = _services.LiveStreaming.Start(new LiveStreamingSessionRequest(
            resolved.Value!.Config, resolved.Value.AudioDeviceId), cancellationToken);
        if (started.IsFailure) return started;
        _liveModelLabel = LinuxLiveTranscriptionFinalizer.ModelLabelFor(resolved.Value.Config);

        _liveTranscript = new Transcript
        {
            Status = TranscriptStatus.Processing,
            Text = "Live transcription in progress",
            Date = DateTime.UtcNow,
            Mode = _mode.Name,
            ModeId = _mode.Id,
            TranscriptionProvider = resolved.Value.Config.Provider.ToString(),
        };
        try { await _history.AddAsync(_liveTranscript, cancellationToken); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _ = await _services.LiveStreaming.CancelAsync(CancellationToken.None);
            _liveTranscript = null;
            throw;
        }
        catch
        {
            _ = await _services.LiveStreaming.CancelAsync(CancellationToken.None);
            _liveTranscript = null;
            return PlatformResult.Failure("streaming.persistence_failed", "The live transcription history row could not be created.");
        }
        return PlatformResult.Success();
    }

    public async ValueTask<InteractionStopOutcome> StopAsync(CancellationToken cancellationToken = default)
    {
        // The "No sound from {mic}" clock stops with the capture, open session or not (#2411).
        _micSilence.Stop();
        // HasOpenSession includes live capture, so a closed session has no capture to clear.
        if (!HasOpenSession) return new(PlatformResult.Failure("interaction.not_recording", "No transcription is active."), false);
        // The stop is under way before live capture clears, and the finally below clears it whatever throws.
        // For a held stream (IsActive already false) the ActivityChanged that SetLiveCapture raises must not
        // see an idle session and put the record hint back for the whole finalization (#2599).
        Volatile.Write(ref _finishing, true);
        Thread.MemoryBarrier();
        try
        {
            // A stream that already failed (its connection in the error state, or its worker gone) keeps Home
            // on Failed through this stop: set before capture clears, so Home never reads Idle between the two.
            // An error that lands after this check sees _finishing and sets it from its handler (#2038).
            if (IsLiveCaptureActive && (Volatile.Read(ref _liveConnectionFailed) || !IsActive)) SetStoppingFailedLive(true);
            SetLiveCapture(false);
            await ReportAsync(DiagnosticComponent.Transcription, DiagnosticOutcome.Started);
            _overlay.Transcribing();
            if (_viewModel.Settings.EnableSoundEffects) _ = _services.SoundEffects.Play(SoundEffect.RecordingStopped);
            InteractionStopOutcome outcome;
            LinuxRecordingOverlayCompletion? quickCaptureCompletion = null;
            if (_streaming) outcome = await StopStreamingAsync(cancellationToken);
            else if (_quickCapture)
                (outcome, quickCaptureCompletion) = await StopIntoQuickCaptureFileAsync(cancellationToken);
            else
            {
                var result = await _workflow.StopAndTranscribeAsync(BuildRequest(), cancellationToken);
                var status = result.IsSuccess ? PlatformResult.Success()
                    : PlatformResult.Failure(FailureCodeFor(_workflow.Snapshot.ErrorCode), result.Failure?.Message ?? "Transcription failed.");
                outcome = InteractionStopOutcome.FromInjection(
                    status, result.InjectionOutcome, _viewModel.Settings.RestoreClipboardAfterPaste);
                _lastInjectionOutcome = result.InjectionOutcome;
                if (result.IsSuccess && result.InjectionOutcome is { } injectionOutcome)
                {
                    // #1402: the live path names a failed paste in the status bar; the batch path said nothing.
                    if (injectionOutcome == TextInjectionOutcome.Failed)
                        _viewModel.Status.Success(BatchInjectionFailedStatus);
                    await ReportInjectionAsync(injectionOutcome);
                }
            }
            if (quickCaptureCompletion is { } savedOrCopied)
            {
                // The transcription itself succeeded; a failed save is the delivery's failure, reported
                // by the toast the coordinator raises from the outcome, and the overlay says where the
                // text went: "Saved to file!", "Copied!" (the clipboard fallback), or the copy failure.
                await ReportAsync(DiagnosticComponent.Transcription, DiagnosticOutcome.Succeeded);
                _overlay.Completed(savedOrCopied);
            }
            else if (outcome.Result.IsSuccess)
            {
                await ReportAsync(DiagnosticComponent.Transcription, DiagnosticOutcome.Succeeded);
                _overlay.Completed(MapCompletion(_lastInjectionOutcome));
            }
            else
            {
                await ReportAsync(DiagnosticComponent.Transcription, DiagnosticOutcome.Failed);
                _overlay.Failed(LinuxRecordingOverlayErrorMapper.FromCode(
                    outcome.Result.Error?.Code, transcription: true));
            }
            return outcome;
        }
        catch (OperationCanceledException)
        {
            await ReportAsync(DiagnosticComponent.Transcription, DiagnosticOutcome.Cancelled);
            _overlay.Cancelled();
            throw;
        }
        catch
        {
            await ReportAsync(DiagnosticComponent.Transcription, DiagnosticOutcome.Failed);
            _overlay.Failed(LinuxRecordingOverlayError.TranscriptionFailed);
            throw;
        }
        finally
        {
            try
            {
                await RestoreAudioAsync();
                ClearSession();
            }
            finally
            {
                Volatile.Write(ref _finishing, false);
                // Cleared without its own event: the one ActivityChanged below covers both the latch (#2038)
                // and IsRecordingOrFinishing going false, so the status bar's record hint may come back (#2599).
                Volatile.Write(ref _stoppingFailedLive, false);
                ReleaseRecordingStatus();
                RaiseActivityChanged();
            }
        }
    }

    internal const string QuickCaptureSavedStatus = "Transcription saved to a Quick Capture file";
    internal const string QuickCaptureSaveFailedCode = "quick_capture.save_failed";
    private const string NoSpeechCode = "workflow.no_speech";

    /// <summary>
    /// QUICK CAPTURE: the workflow transcribes and saves History as usual, but pastes and copies nothing
    /// (DeliverText=false); the transcript goes to a NEW text file instead. On a failed save the text is
    /// copied to the clipboard so nothing is lost, and the clipboard restore is skipped so that copy is
    /// kept (macOS keeps its dialog open with the text for the same reason). The restore is skipped on a
    /// successful save too: nothing was written to the clipboard, so there is nothing to put back.
    /// </summary>
    private async ValueTask<(InteractionStopOutcome Outcome, LinuxRecordingOverlayCompletion? Completion)>
        StopIntoQuickCaptureFileAsync(CancellationToken cancellationToken)
    {
        var request = BuildRequest() with { DeliverText = false };
        var result = await _workflow.StopAndTranscribeAsync(request, cancellationToken);
        if (!result.IsSuccess)
            return (new(PlatformResult.Failure(FailureCodeFor(_workflow.Snapshot.ErrorCode),
                result.Failure?.Message ?? "Transcription failed."), false), null);

        var text = QuickCaptureText(result.Text ?? string.Empty, request);
        // Processing can leave nothing ("Um." with filler removal, "." with Remove trailing period).
        // That is no speech, as macOS's throwIfNoSpeech treats it, not a failed save with an empty copy.
        if (string.IsNullOrWhiteSpace(text))
            return (new(PlatformResult.Failure(NoSpeechCode, "No speech was detected."), false), null);
        // Off the UI thread: the folder may be a slow or network mount, and the flush waits on the disk.
        var folder = LinuxQuickCaptureFileWriter.ResolveFolder(_viewModel.Settings.QuickCaptureFolder);
        var now = _localNow();
        var written = await Task.Run(() => LinuxQuickCaptureFileWriter.Write(folder, text, now), CancellationToken.None);
        if (written.IsSuccess)
        {
            _viewModel.Status.Success(QuickCaptureSavedStatus);
            return (new(PlatformResult.Success(), false), LinuxRecordingOverlayCompletion.SavedToFile);
        }

        PlatformResult copied;
        try { copied = await _quickCaptureClipboard.CopyToClipboardAsync(text, CancellationToken.None); }
        catch { copied = PlatformResult.Failure("clipboard.write_failed", "The clipboard could not be written."); }
        await ReportInjectionAsync(copied.IsSuccess ? TextInjectionOutcome.CopiedToClipboard : TextInjectionOutcome.Failed);
        var message = _text(copied.IsSuccess ? "errors.quickCaptureSaveFailed" : "errors.textNotDelivered");
        return (new(PlatformResult.Failure(QuickCaptureSaveFailedCode, message), false),
            copied.IsSuccess ? LinuxRecordingOverlayCompletion.Copied : LinuxRecordingOverlayCompletion.CopyFailed);
    }

    /// <summary>
    /// The text a Quick Capture file holds: the snapshot macOS hands Notes
    /// (RecordingTranscriptionFlow+Delivery.swift notesText). The mode's Remove trailing period is
    /// applied; autocapitalize-insert and the trailing paste space are not, because both are about the
    /// focused app's caret and a fresh file has none.
    /// </summary>
    internal static string QuickCaptureText(string transcript, TranscriptionWorkflowRequest request)
    {
        var removeTrailingPeriod = request.OutputOptions?.RemoveTrailingPeriod
            ?? request.SelectedMode?.RemoveTrailingPeriod == true;
        var text = transcript.Trim();
        return removeTrailingPeriod ? SharedCoreBridge.RemoveTrailingPeriod(text) : text;
    }

    private Mode? PinnedQuickCaptureMode()
    {
        var pinned = _viewModel.Settings.QuickCaptureModeId;
        if (string.IsNullOrEmpty(pinned) || !Guid.TryParse(pinned, out var id)) return null;
        return _viewModel.Modes.Items.FirstOrDefault(item => item.Id == id);
    }

    /// <summary>English for a session built without a catalog (tests); the window passes its own.</summary>
    private static string FallbackText(string key) => key switch
    {
        "errors.quickCaptureSaveFailed" => "Couldn't save the Quick Capture file. The text was copied to the clipboard.",
        "errors.textNotDelivered" => "HyperWhisper could not deliver the transcript: it was neither pasted nor copied to the clipboard. It is saved in History.",
        _ => key,
    };

    private async ValueTask<InteractionStopOutcome> StopStreamingAsync(CancellationToken cancellationToken)
    {
        var outcome = await _services.LiveStreaming.StopAsync(cancellationToken);
        await WaitForLiveDeliveryAsync(cancellationToken);
        var transcript = _liveTranscript;
        var deliveredTranscript = ReadDeliveredTranscript();
        var rawTranscript = string.IsNullOrWhiteSpace(deliveredTranscript)
            ? outcome.Transcription.Transcript
            : deliveredTranscript;
        if (!outcome.IsSuccess || string.IsNullOrWhiteSpace(rawTranscript))
        {
            if (transcript is not null)
            {
                RecordLiveFailure(transcript, rawTranscript,
                    outcome.CaptureFailure?.Message ?? outcome.Transcription.Failure?.Message ?? "Live transcription failed",
                    outcome.CaptureDuration.TotalSeconds);
                _ = await _history.UpdateAsync(transcript, cancellationToken);
            }
            await RefreshHistoryAsync(cancellationToken);
            return new(PlatformResult.Failure("streaming.transcription_failed",
                outcome.CaptureFailure?.Message ?? outcome.Transcription.Failure?.Message ?? "Live transcription failed."), false);
        }

        if (transcript is null || _mode is null)
            return new(PlatformResult.Failure("streaming.persistence_failed", "The live transcription history row is unavailable."), false);
        transcript.Duration = outcome.CaptureDuration.TotalSeconds;
        var finalization = await LinuxLiveTranscriptionFinalizer.FinalizeAndPersistAsync(
            rawTranscript, transcript, _mode, _context, _postProcessor,
            _services.TextInjection, _history, BuildRequest(), cancellationToken,
            _lastInjectionOutcome is TextInjectionOutcome.Pasted or TextInjectionOutcome.SecureFieldSkipped
                ? _lastInjectionOutcome : null,
            _liveModelLabel);
        if (finalization.Result.IsFailure) return new(finalization.Result, false);
        _lastInjectionOutcome = finalization.InjectionOutcome;
        await RefreshHistoryAsync(cancellationToken);
        _viewModel.Status.Success(finalization.InjectionOutcome switch
        {
            TextInjectionOutcome.Pasted => "Live transcription pasted and saved",
            TextInjectionOutcome.CopiedToClipboard => "Live transcription copied and saved",
            TextInjectionOutcome.SecureFieldSkipped => "Live transcription saved; secure field was not modified",
            _ => "Live transcription saved, but text injection failed",
        });
        await ReportInjectionAsync(finalization.InjectionOutcome);
        return InteractionStopOutcome.FromInjection(
            PlatformResult.Success(), finalization.InjectionOutcome, _viewModel.Settings.RestoreClipboardAfterPaste);
    }

    public async ValueTask CancelAsync(CancellationToken cancellationToken = default)
    {
        SetLiveCapture(false);
        _micSilence.Stop();
        await ReportAsync(DiagnosticComponent.Audio, DiagnosticOutcome.Cancelled);
        _overlay.Cancelled();
        try
        {
            if (_streaming)
            {
                if (_services.LiveStreaming.IsRunning)
                    _ = await _services.LiveStreaming.CancelAsync(cancellationToken);
                if (_liveTranscript is not null) _ = await _history.DeleteAsync(_liveTranscript.Id, cancellationToken);
                await RefreshHistoryAsync(cancellationToken);
            }
            else await _workflow.CancelAsync();
            _viewModel.Status.Success("Recording cancelled");
        }
        finally
        {
            await RestoreAudioAsync();
            ClearSession();
            ReleaseRecordingStatus();
        }
    }

    /// <summary>Every exit of a stop or a cancel ends here (#958). The batch success path wrote no status
    /// of its own, so "Recording…" stayed in the status bar until a page change. Only an in-progress
    /// line is replaced: a live result or "Recording cancelled" stays, and a failure is written by the
    /// coordinator AFTER this returns or throws, so it still wins.</summary>
    private void ReleaseRecordingStatus()
    {
        var status = _viewModel.Status;
        if (status.HasError) return;
        if (status.Message is RecordingStatus or LiveRecordingStatus or LiveReceivingStatus)
            _viewModel.ShowReadyStatus();
    }

    public ValueTask<bool> RequestCancelAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_showingCancelConfirmation)
        {
            _showingCancelConfirmation = false;
            _overlay.CancelConfirmationDismissed();
            return ValueTask.FromResult(false);
        }
        if (!_streaming && _workflow.Snapshot.State == TranscriptionWorkflowState.Recording
            && _services.AudioRecorder.Duration >= TimeSpan.FromSeconds(15))
        {
            _showingCancelConfirmation = true;
            _overlay.CancelConfirmationRequested();
            return ValueTask.FromResult(false);
        }
        return CancelImmediatelyAsync(cancellationToken);
    }

    private async ValueTask<bool> CancelImmediatelyAsync(CancellationToken cancellationToken)
    {
        await CancelAsync(cancellationToken);
        return true;
    }

    public void DismissCancelConfirmation()
    {
        if (!_showingCancelConfirmation) return;
        _showingCancelConfirmation = false;
        _overlay.CancelConfirmationDismissed();
    }

    private void OnAudioLevelChanged(object? sender, float level) => _overlay.AudioLevelChanged(level);

    private void OnBlockPeakDbfs(object? sender, double peakDbfs) => _micSilence.ObserveBlockPeak(peakDbfs);

    // Raised on a capture or timer thread; the overlay feedback only posts to the UI thread.
    private void OnMicSilenceChanged(bool warning) => _overlay.MicSilenceChanged(
        warning ? LinuxOverlayMicrophoneLabel.Create(ActiveMicrophoneName) : null);

    private void OnStreamingConnectionStateChanged(object? sender, LiveStreamingConnectionState state)
    {
        var overlayState = state switch
        {
            LiveStreamingConnectionState.Connecting => LinuxStreamingOverlayConnectionState.Connecting,
            LiveStreamingConnectionState.Connected => LinuxStreamingOverlayConnectionState.Connected,
            LiveStreamingConnectionState.Reconnecting => LinuxStreamingOverlayConnectionState.Reconnecting,
            _ => LinuxStreamingOverlayConnectionState.Error,
        };
        _overlay.StreamingConnectionChanged(overlayState);
        // The overlay turned red: Home follows it (#2038). Only a new stream clears it (BeginLiveDelivery).
        if (overlayState == LinuxStreamingOverlayConnectionState.Error && !Volatile.Read(ref _liveConnectionFailed))
        {
            Volatile.Write(ref _liveConnectionFailed, true);
            Thread.MemoryBarrier();
            // A stop already under way has cleared live capture: Home keeps Failed through it.
            if (_streaming && Volatile.Read(ref _finishing)) SetStoppingFailedLive(true);
            RaiseActivityChanged();
        }
    }

    private void OnLiveTranscriptReceived(object? sender, LiveTranscriptUpdate update)
    {
        if (!_streaming) return;
        _overlay.StreamingConnectionChanged(LinuxStreamingOverlayConnectionState.Connected);
        if (!update.IsFinal)
        {
            _viewModel.Status.Success(LiveReceivingStatus);
            return;
        }
        // An empty or whitespace-only final carries no words — several streaming
        // providers emit them — and delivering one would type a bare separator
        // into the app and append the same to history. Both sinks skip it
        // together, so the one-value invariant still holds.
        if (string.IsNullOrWhiteSpace(update.Text)) return;
        CancellationToken token;
        string injectionText;
        lock (_liveDeliveryGate)
        {
            if (!_streaming || _liveDeliveryCancellation is null) return;
            // ONE separator value per segment, used by both sinks. These used to
            // disagree twice over: history joined with a hardcoded space in every
            // language, and it tested `_liveFinalText.Length > 0` while the
            // injection tested a segment counter — so an empty first final
            // segment left history empty but advanced the counter, and the second
            // segment was typed with a separator that was never saved.
            // Both sides of the boundary decide it: the text delivered so far is
            // the primary signal (an empty, punctuation-only or digit-heavy final
            // carries no script evidence of its own), the incoming segment the
            // secondary one — see SegmentSeparator.
            var separator = _liveFinalText.Length == 0
                ? string.Empty
                : SharedCoreBridge.SegmentSeparator(
                    _liveStreamingLanguage, _liveFinalText.ToString(), update.Text);
            injectionText = separator + update.Text;
            _liveFinalText.Append(injectionText);
            token = _liveDeliveryCancellation.Token;
            if (!_viewModel.Settings.PasteResultText) return;
            _liveDeliveryTail = DeliverLiveFinalAsync(_liveDeliveryTail, injectionText, token);
        }
    }

    private async Task DeliverLiveFinalAsync(Task previous, string text, CancellationToken cancellationToken)
    {
        try
        {
            await previous.ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var outcome = await _services.TextInjection.InjectTranscriptAsync(text, cancellationToken);
            _lastInjectionOutcome = outcome;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch { _lastInjectionOutcome = TextInjectionOutcome.Failed; }
    }

    private void BeginLiveDelivery()
    {
        lock (_liveDeliveryGate)
        {
            _liveDeliveryCancellation?.Dispose();
            _liveDeliveryCancellation = new CancellationTokenSource();
            _liveDeliveryTail = Task.CompletedTask;
            _liveFinalText.Clear();
            _liveStreamingLanguage = _viewModel.Settings.StreamingLanguage;
            Volatile.Write(ref _liveConnectionFailed, false);
        }
    }

    private async Task WaitForLiveDeliveryAsync(CancellationToken cancellationToken)
    {
        Task pending;
        lock (_liveDeliveryGate) pending = _liveDeliveryTail;
        await pending.WaitAsync(cancellationToken);
    }

    private string ReadDeliveredTranscript()
    {
        lock (_liveDeliveryGate) return _liveFinalText.ToString();
    }

    /// <summary>A stream that failed after final segments arrived (already pasted or copied) keeps that
    /// text in History, with the error in FailedReason only, as Windows does (#2282). Before, both
    /// fields held the error and the user's text existed only on the clipboard.</summary>
    internal static void RecordLiveFailure(Transcript transcript, string? receivedText, string failure, double durationSeconds)
    {
        transcript.Status = TranscriptStatus.Failed;
        transcript.FailedReason = failure;
        if (string.IsNullOrWhiteSpace(receivedText)) transcript.Text = failure;
        else
        {
            transcript.Text = receivedText;
            transcript.TranscribedText = receivedText;
        }
        transcript.Duration = durationSeconds;
    }

    // A failed write must not read as "Copied!" while the diagnostics log says Clipboard Failed (#1703).
    internal static LinuxRecordingOverlayCompletion MapCompletion(TextInjectionOutcome? outcome) => outcome switch
    {
        TextInjectionOutcome.Pasted => LinuxRecordingOverlayCompletion.Pasted,
        TextInjectionOutcome.SecureFieldSkipped => LinuxRecordingOverlayCompletion.SecureField,
        TextInjectionOutcome.Failed => LinuxRecordingOverlayCompletion.CopyFailed,
        _ => LinuxRecordingOverlayCompletion.Copied,
    };

    // A silent recording reads "No speech detected", not "Transcription failed" (#1742).
    // Every other workflow failure keeps the one transcription-failed code.
    internal static string FailureCodeFor(string? workflowErrorCode) =>
        workflowErrorCode == NoSpeechCode ? workflowErrorCode : "workflow.transcription_failed";

    private Task ReportAsync(DiagnosticComponent component, DiagnosticOutcome outcome) =>
        _diagnostics?.ReportAsync(component, outcome) ?? Task.CompletedTask;

    private Task ReportInjectionAsync(TextInjectionOutcome outcome) => ReportAsync(
        DiagnosticComponent.Clipboard,
        outcome switch
        {
            TextInjectionOutcome.Pasted => DiagnosticOutcome.Succeeded,
            TextInjectionOutcome.CopiedToClipboard => DiagnosticOutcome.Degraded,
            TextInjectionOutcome.SecureFieldSkipped => DiagnosticOutcome.Unavailable,
            _ => DiagnosticOutcome.Failed,
        });

    private TranscriptionWorkflowRequest BuildRequest() =>
        _viewModel.CreateTranscriptionRequest(_mode, _context, _cursorContext);

    internal static PortableCursorContext MapCursorContext(InsertionCursorContext context) => context switch
    {
        InsertionCursorContext.StartOfSentence => PortableCursorContext.StartOfSentence,
        InsertionCursorContext.MidSentence => PortableCursorContext.MidSentence,
        _ => PortableCursorContext.Unknown,
    };

    private void PrepareAudio(string deviceId)
    {
        // Spec: a recording starting stops the Settings → Sound microphone test, before capture opens.
        _viewModel.Microphone?.LevelTest.Stop();
        _services.MicrophoneKeepWarm.SuspendForRecording();
        Volatile.Write(ref _audioPrepared, 1);
        if (_viewModel.Settings.AutoIncreaseMicVolume) _ = _services.MicrophoneVolume.BoostIfNeeded(deviceId);
        var policy = _viewModel.Settings.AudioEnvironmentPolicy switch
        {
            "duck" => AudioEnvironmentPolicy.DuckOtherAudio,
            "mute" => AudioEnvironmentPolicy.MuteOtherAudio,
            "muffle" => AudioEnvironmentPolicy.MuffleOtherAudio,
            _ => AudioEnvironmentPolicy.Unchanged,
        };
        var environment = _services.AudioEnvironment.PrepareForRecording(policy, TimeSpan.FromMilliseconds(500));
        _audioEnvironment = environment.IsSuccess ? environment.Value : null;
    }

    /// <summary>The quit puts the sink and the mic volume back before anything else (#1038). It never
    /// resumes keep-warm: a recording may still be capturing, and Dispose stops keep-warm anyway. The
    /// session is taken once and the mic has no prior volume left, so a later restore is a no-op. A restore a stop already
    /// took (it waits 500 ms, then glides) is finished here at once too: otherwise the null sink outlives the app.</summary>
    public async ValueTask RestoreAudioEnvironmentForShutdownAsync()
    {
        Volatile.Write(ref _audioPrepared, 0);
        var environment = Interlocked.Exchange(ref _audioEnvironment, null);
        _ = _services.MicrophoneVolume.Restore();
        if (_services.AudioEnvironment is LinuxAudioEnvironmentService linux)
            try { await linux.FlushRestoresAsync(); } catch { }
        if (environment is null) return;
        try { await environment.RestoreAsync(CancellationToken.None); } catch { }
        try { await environment.DisposeAsync(); } catch { }
    }

    private async ValueTask RestoreAudioAsync()
    {
        Volatile.Write(ref _audioPrepared, 0);
        var environment = Interlocked.Exchange(ref _audioEnvironment, null);
        await LinuxRecordingAudioRestorer.RestoreAsync(
            _services.MicrophoneVolume, environment, _services.MicrophoneKeepWarm,
            _viewModel.Recording?.SelectedAudioDevice?.Id);
    }

    private async Task RefreshHistoryAsync(CancellationToken cancellationToken)
    {
        await Task.WhenAll(_viewModel.History.RefreshAsync(cancellationToken), _viewModel.Home.RefreshAsync(cancellationToken));
    }

    private void ClearSession()
    {
        CancellationTokenSource? liveDelivery;
        lock (_liveDeliveryGate)
        {
            liveDelivery = _liveDeliveryCancellation;
            _liveDeliveryCancellation = null;
        }
        try { liveDelivery?.Cancel(); } catch (ObjectDisposedException) { }
        liveDelivery?.Dispose();
        _micSilence.Stop();
        _streaming = false;
        _quickCapture = false;
        SetLiveCapture(false);
        _liveTranscript = null;
        _liveModelLabel = null;
        _context = null;
        _mode = null;
        _cursorContext = PortableCursorContext.Unknown;
        _showingCancelConfirmation = false;
        _lastInjectionOutcome = null;
        _services.LivePreview.Cancel();
    }
}
