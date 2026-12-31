using HyperWhisper.Data.Entities;
using HyperWhisper.Linux.Platform.Audio;
using HyperWhisper.Linux.Platform.Desktop;
using HyperWhisper.Linux.Platform.Injection;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.Platform.Abstractions.Audio;
using HyperWhisper.PortableApplication.Audio;
using HyperWhisper.PortableApplication.Persistence;
using HyperWhisper.PortableApplication.Transcription;
using HyperWhisper.PortableApplication.ViewModels;
using HyperWhisper.SharedCore;
using HyperWhisper.Linux.Overlay;
using HyperWhisper.Diagnostics;

namespace HyperWhisper.Linux;

internal sealed class LinuxInteractionRecordingSession : IInteractionRecordingSession
{
    private readonly ApplicationShellViewModel _viewModel;
    private readonly TranscriptionWorkflow _workflow;
    private readonly LinuxDesktopServices _services;
    private readonly LinuxContextCaptureCoordinator _contextCapture;
    private readonly ILinuxRecordingOverlayFeedback _overlay;
    private readonly LinuxLifecycleDiagnostics? _diagnostics;
    // The live "No sound from {mic}" rule (#2411), fed by the recorder's block peaks.
    private readonly MicSilenceWatcher _micSilence;
    private ApplicationContextSnapshot? _context;
    private Mode? _mode;
    private LinuxScreenTextRead? _screenText;
    private IAudioEnvironmentSession? _audioEnvironment;
    private int _audioPrepared;
    private bool _showingCancelConfirmation;
    private TextInjectionOutcome? _lastInjectionOutcome;
    private bool _trial;

    /// <summary>True while first setup shows its trial step. A recording that starts then is a trial for
    /// its whole life: its text goes to <see cref="TrialCompleted"/>, not to an app or the clipboard.</summary>
    internal Func<bool>? IsTrial { get; set; }
    /// <summary>The answer of a trial. Raised on any thread; a UI subscriber marshals.</summary>
    internal Action<PortableTranscriptionResult>? TrialCompleted { get; set; }

    /// <summary>A dictation went in without its mode's clean-up. Raised on any thread.</summary>
    internal Action<PostProcessingFailure>? PostProcessingFailed { get; set; }

    // The in-progress status line this session writes. It is true only while a recording runs, so
    // ReleaseRecordingStatus puts "Ready" back when it is left after the end (#958).
    internal const string RecordingStatus = "Recording…";
    internal const string BatchInjectionFailedStatus = "Transcription saved, but text injection failed";

    public LinuxInteractionRecordingSession(
        ApplicationShellViewModel viewModel,
        TranscriptionWorkflow workflow,
        LinuxDesktopServices services,
        LinuxContextCaptureCoordinator contextCapture,
        ILinuxRecordingOverlayFeedback overlay,
        LinuxLifecycleDiagnostics? diagnostics = null,
        MicSilenceWatcher? micSilence = null)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _workflow = workflow ?? throw new ArgumentNullException(nameof(workflow));
        _services = services ?? throw new ArgumentNullException(nameof(services));
        _contextCapture = contextCapture ?? throw new ArgumentNullException(nameof(contextCapture));
        _overlay = overlay ?? throw new ArgumentNullException(nameof(overlay));
        Bar = new(viewModel, workflow, overlay, services.TextInjection);
        _diagnostics = diagnostics;
        _services.AudioRecorder.AudioLevelChanged += OnAudioLevelChanged;
        _micSilence = micSilence ?? new MicSilenceWatcher();
        _micSilence.WarningChanged += OnMicSilenceChanged;
        if (_services.AudioRecorder is IAudioBlockPeakSource recorderPeaks)
            recorderPeaks.BlockPeakDbfs += OnBlockPeakDbfs;
    }

    /// <summary>The name of the device the current recording opened, for its "No sound from {mic}"
    /// warning; read with the device id before the start's awaits, so a picker change mid-start or
    /// mid-recording cannot rename it.</summary>
    public string? ActiveMicrophoneName { get; private set; }

    public bool IsActive => _workflow.Snapshot.State is TranscriptionWorkflowState.Recording
        or TranscriptionWorkflowState.Stopping or TranscriptionWorkflowState.Transcribing
        or TranscriptionWorkflowState.Retrying;
    /// <summary>A recording has stopped and its transcription, or a history retry, is still running.</summary>
    public bool IsProcessing => _workflow.Snapshot.State is TranscriptionWorkflowState.Stopping
        or TranscriptionWorkflowState.Transcribing or TranscriptionWorkflowState.Retrying;
    /// <summary>A session is held that only Stop or Cancel may end.</summary>
    public bool HasOpenSession => IsActive;
    /// <summary>A recording is live, or its StopAsync is still finishing it. The stop flag is only set
    /// once StopAsync passed its IsActive check, and its finally always clears it, so a failed start, a
    /// cancel or an error never leaves this true (#1190).</summary>
    public bool IsRecordingOrFinishing => IsActive || Volatile.Read(ref _finishing);
    private bool _finishing;

    /// <summary>Something <see cref="IsRecordingOrFinishing"/> reads changed: a stop finished. Raised on
    /// any thread; a UI subscriber marshals (#2599).</summary>
    public event EventHandler? ActivityChanged;

    private void RaiseActivityChanged()
    {
        try { ActivityChanged?.Invoke(this, EventArgs.Empty); } catch { }
    }

    /// <summary>PrepareAudio ran and no restore has taken it yet, true even before IsActive (#1038); or a restore that was
    /// taken is still waiting out its delay, which the quit must not outlive.</summary>
    public bool HasAudioToRestore => HasPreparedAudio
        || _services.AudioEnvironment is LinuxAudioEnvironmentService { HasPendingRestore: true };

    /// <summary>Copy and Retry on the bar while it stays after a dictation.</summary>
    internal LinuxRecordingBarOffers Bar { get; }

    /// <summary>A recording in this mode begins. Must not block: the microphone is not open yet.</summary>
    internal Action<Mode>? RecordingStarting { get; set; }

    internal bool HasPreparedAudio => Volatile.Read(ref _audioPrepared) != 0;

    public async ValueTask<PlatformResult> StartAsync(
        InteractionRecordingKind kind,
        CancellationToken cancellationToken = default)
    {
        try { return await StartCoreAsync(kind, cancellationToken); }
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
    }

    private async ValueTask<PlatformResult> StartCoreAsync(
        InteractionRecordingKind kind,
        CancellationToken cancellationToken)
    {
        await ReportAsync(DiagnosticComponent.Audio, DiagnosticOutcome.Started);
        if (IsActive) return PlatformResult.Failure("interaction.already_recording", "A transcription is already active.");
        _trial = IsTrial?.Invoke() == true;
        _mode = _viewModel.Modes.Selected ?? _viewModel.Modes.Items.FirstOrDefault(item => item.IsDefault)
            ?? _viewModel.Modes.Items.FirstOrDefault();
        if (_mode is null)
        {
            _overlay.Failed(LinuxRecordingOverlayError.RecordingFailed);
            return PlatformResult.Failure("interaction.mode_missing", "Create a transcription mode before recording.");
        }
        RecordingStarting?.Invoke(_mode);
        // #627: refuse to record when nothing is selected. See LinuxRecordingInputDeviceGate.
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

        var captured = await _contextCapture.CaptureAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        _context = captured.Snapshot;
        // Reading the screen takes seconds, so the recording does not wait for it.
        if (_mode.EnableScreenOCR && LinuxContextCaptureCoordinator.MayReadScreen(captured))
            _screenText = LinuxScreenTextRead.Start(_contextCapture, _mode.Language, _viewModel.Settings.Language);

        Bar.Clear();
        _overlay.RecordingStarted(LinuxOverlayModeLabel.Create(_mode.Name));
        // The gate above proved this is a real, enumerated, user-selectable source, so no `"default"`
        // sentinel reaches PrepareAudio, parec, or `@DEFAULT_SOURCE@` from here.
        var deviceId = selectedDeviceId!;
        // #2411: capture can deliver blocks inside the start below, before it returns (the workflow
        // awaits more work after the device opens). Listen from here so speech in
        // that window counts; the clock itself still starts only once the start succeeded. A failed start
        // goes through ClearSession, which stops the watcher, so nothing stale survives it.
        ActiveMicrophoneName = selectedDeviceName;
        _micSilence.Listen();
        PrepareAudio(deviceId);
        var result = await _workflow.StartRecordingAsync(cancellationToken);
        var started = result.IsSuccess
            ? PlatformResult.Success()
            : PlatformResult.Failure("workflow.start_failed", result.Failure?.Message ?? "Recording could not start.");

        if (started.IsFailure)
        {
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
        _viewModel.Status.Success(RecordingStatus);
        return PlatformResult.Success();
    }

    public ValueTask<InteractionStopOutcome> StopAsync(CancellationToken cancellationToken = default) =>
        StopAsync(cancellationToken, null);

    public ValueTask<InteractionStopOutcome> StopDictationAsync(LinuxInteractionCoordinator coordinator,
        CancellationToken cancellationToken) => StopAsync(cancellationToken, null, coordinator);

    // Keep the workflow's exact failure for the API, including account and cancellation errors.
    internal Task<PortableTranscriptionResult>? TryStopFromApiAsync(
        LinuxInteractionCoordinator coordinator, CancellationToken cancellationToken)
    {
        PortableTranscriptionResult? result = null;
        var stop = coordinator.TryStopDictationAsync(
            token => StopAsync(token, value => result = value, coordinator), cancellationToken);
        return stop is null ? null : FinishAsync(stop);

        async Task<PortableTranscriptionResult> FinishAsync(Task operation)
        {
            await operation.ConfigureAwait(false);
            return result ?? PortableTranscriptionResult.Failed(PortableTranscriptionErrorCode.InvalidRequest, "No recording is active.");
        }
    }

    private async ValueTask<InteractionStopOutcome> StopAsync(CancellationToken cancellationToken,
        Action<PortableTranscriptionResult>? reportResult, LinuxInteractionCoordinator? coordinator = null)
    {
        // The "No sound from {mic}" clock stops with the capture, open session or not (#2411).
        _micSilence.Stop();
        if (!IsActive && coordinator?.ApiCancelRequested != true)
            return new(PlatformResult.Failure("interaction.not_recording", "No transcription is active."), false);
        // The stop is under way from here, and the finally below clears it whatever throws (#2599).
        Volatile.Write(ref _finishing, true);
        Thread.MemoryBarrier();
        try
        {
            await ReportAsync(DiagnosticComponent.Transcription, DiagnosticOutcome.Started);
            // Cancel already stopped capture. Don't stop a new recording or replace Cancelled with an error.
            PortableTranscriptionResult result;
            TranscriptionWorkflowRequest? request = null;
            if (coordinator?.ApiCancelRequested == true)
                result = PortableTranscriptionResult.Failed(PortableTranscriptionErrorCode.Cancelled, "Transcription was cancelled.");
            else
            {
                _overlay.Transcribing();
                if (_viewModel.Settings.EnableSoundEffects) _ = _services.SoundEffects.Play(SoundEffect.RecordingStopped);
                request = BuildRequest();
                result = await _workflow.StopAndTranscribeAsync(request, cancellationToken);
            }
            reportResult?.Invoke(result);
            if (_trial) TrialCompleted?.Invoke(result);
            if (result.Failure is { } failure) NoteFailure(failure, result.WorkflowErrorCode);
            if (result.PostProcessingFailure is { } cleanup) PostProcessingFailed?.Invoke(cleanup);
            if (coordinator?.ApiCancelRequested == true && result.Failure?.Code == PortableTranscriptionErrorCode.Cancelled)
            {
                await ReportAsync(DiagnosticComponent.Transcription, DiagnosticOutcome.Cancelled);
                _overlay.Cancelled();
                return new(PlatformResult.Success(), false);
            }
            var status = result.IsSuccess ? PlatformResult.Success()
                : PlatformResult.Failure(FailureCodeFor(result.WorkflowErrorCode), result.Failure?.Message ?? "Transcription failed.");
            var outcome = InteractionStopOutcome.FromInjection(
                status, result.InjectionOutcome, _viewModel.Settings.RestoreClipboardAfterPaste && !_trial);
            _lastInjectionOutcome = result.InjectionOutcome;
            if (result.IsSuccess && result.InjectionOutcome is { } injectionOutcome)
            {
                // #1402: a failed paste is named in the status bar.
                if (injectionOutcome == TextInjectionOutcome.Failed)
                    _viewModel.Status.Success(BatchInjectionFailedStatus);
                await ReportInjectionAsync(injectionOutcome);
            }
            if (outcome.Result.IsSuccess)
            {
                await ReportAsync(DiagnosticComponent.Transcription, DiagnosticOutcome.Succeeded);
                Bar.Delivered(result, _trial
                    ? LinuxRecordingOverlayCompletion.ShownInApp : MapCompletion(_lastInjectionOutcome));
            }
            else
            {
                await ReportAsync(DiagnosticComponent.Transcription, DiagnosticOutcome.Failed);
                if (request is null || !Bar.OfferRetry(result, request))
                    _overlay.Failed(LinuxRecordingOverlayErrorMapper.FromCode(
                        outcome.Result.Error?.Code, transcription: true), result.CreditsCharged);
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
                // IsRecordingOrFinishing went false, so the status bar's record hint may come back (#2599).
                ReleaseRecordingStatus();
                RaiseActivityChanged();
            }
        }
    }

    public async ValueTask CancelAsync(CancellationToken cancellationToken = default)
    {
        var fileTranscription = _workflow.IsTranscribingFile;
        _micSilence.Stop();
        await ReportAsync(DiagnosticComponent.Audio, DiagnosticOutcome.Cancelled);
        _overlay.Cancelled(fileTranscription);
        try
        {
            await _workflow.CancelAsync();
            _viewModel.ShowCancellationStatus(fileTranscription);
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
    /// line is replaced: "Recording cancelled" stays, and a failure is written by the
    /// coordinator AFTER this returns or throws, so it still wins.</summary>
    private void ReleaseRecordingStatus()
    {
        var status = _viewModel.Status;
        if (status.HasError) return;
        if (status.Message is RecordingStatus)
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
        if (_workflow.Snapshot.State == TranscriptionWorkflowState.Recording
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

    // A failed write must not read as "Copied!" while the diagnostics log says Clipboard Failed (#1703).
    internal static LinuxRecordingOverlayCompletion MapCompletion(TextInjectionOutcome? outcome) => outcome switch
    {
        TextInjectionOutcome.Pasted => LinuxRecordingOverlayCompletion.Pasted,
        TextInjectionOutcome.SecureFieldSkipped => LinuxRecordingOverlayCompletion.SecureField,
        TextInjectionOutcome.Failed => LinuxRecordingOverlayCompletion.CopyFailed,
        _ => LinuxRecordingOverlayCompletion.Copied,
    };

    // A silent recording reads "No speech detected", not "Transcription failed" (#1742).
    // A failure the user can fix keeps its code, which gives the error message its button. Every other
    // workflow failure keeps the one transcription-failed code.
    internal static string FailureCodeFor(string? workflowErrorCode) => workflowErrorCode is "workflow.no_speech"
        or TranscriptionWorkflow.CredentialErrorCode or TranscriptionWorkflow.CloudAccountErrorCode
        or TranscriptionWorkflow.ModelMissingErrorCode or TranscriptionWorkflow.RecordingUnreadableErrorCode ? workflowErrorCode : "workflow.transcription_failed";

    // The provider's or the engine's own words. The status bar gets one general line for most of these.
    private void NoteFailure(PortableTranscriptionFailure failure, string? workflowErrorCode)
    {
        if (failure.Code == PortableTranscriptionErrorCode.Cancelled) return;
        var mode = _viewModel.Modes.Selected;
        var engine = mode is null ? "no mode"
            : string.Equals(mode.ProviderType, "cloud", StringComparison.OrdinalIgnoreCase)
                ? $"cloud {mode.CloudProvider} {mode.CloudTranscriptionModel}"
                : $"on-device {mode.LocalEngine} {(string.IsNullOrWhiteSpace(mode.LocalParakeetModel) ? mode.Model : mode.LocalParakeetModel)}";
        _diagnostics?.Note(DiagnosticSeverity.Error, "Transcription",
            $"{failure.Code} {workflowErrorCode} ({engine.TrimEnd()}): {failure.Message}");
    }

    private Task ReportAsync(DiagnosticComponent component, DiagnosticOutcome outcome) =>
        _diagnostics?.ReportAsync(component, outcome) ?? Task.CompletedTask;

    private Task ReportInjectionAsync(TextInjectionOutcome outcome) => ReportAsync(
        DiagnosticComponent.Clipboard,
        MapInjectionDiagnostic(outcome,
            _services.TextInjection is LinuxTextInjectionService { PastedWithoutFocusCheck: true }));

    /// <summary>
    /// A Wayland paste made with no AT-SPI focus check (the user's opt-in) logs Clipboard/Unverified,
    /// not Clipboard/Succeeded, so support can tell it from a paste into a verified target.
    /// </summary>
    internal static DiagnosticOutcome MapInjectionDiagnostic(TextInjectionOutcome outcome, bool pastedWithoutFocusCheck) =>
        outcome switch
        {
            TextInjectionOutcome.Pasted when pastedWithoutFocusCheck => DiagnosticOutcome.Unverified,
            TextInjectionOutcome.Pasted => DiagnosticOutcome.Succeeded,
            TextInjectionOutcome.CopiedToClipboard => DiagnosticOutcome.Degraded,
            TextInjectionOutcome.SecureFieldSkipped => DiagnosticOutcome.Unavailable,
            _ => DiagnosticOutcome.Failed,
        };

    // Nothing about it is shown: like the Mac app, a dictation without screen text is just that.
    private async ValueTask<string?> ReadScreenTextAsync(LinuxScreenTextRead read, CancellationToken cancellationToken)
    {
        var outcome = await read.FinishAsync(cancellationToken);
        await ReportAsync(DiagnosticComponent.Portal,
            outcome is { Failure: null } ? DiagnosticOutcome.Succeeded : DiagnosticOutcome.Degraded);
        return outcome?.Text;
    }

    private TranscriptionWorkflowRequest BuildRequest() =>
        _viewModel.CreateTranscriptionRequest(_mode, _context) with
        {
            DeliverText = !_trial,
            CleanUpStarting = _overlay.CleaningUp,
            // Read when the text goes in, not at the start: the caret can move while the user speaks.
            ReadCursorContext = async token =>
                MapCursorContext(await _services.InsertionContext.GetCursorContextAsync(token)),
            ReadScreenText = _screenText is { } read ? token => ReadScreenTextAsync(read, token) : null,
        };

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

    private void ClearSession()
    {
        _micSilence.Stop();
        Interlocked.Exchange(ref _screenText, null)?.Cancel();
        _context = null;
        _mode = null;
        _showingCancelConfirmation = false;
        _lastInjectionOutcome = null;
        _trial = false;
    }
}
