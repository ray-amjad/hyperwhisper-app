using HyperWhisper.Data.Entities;
using HyperWhisper.FileTranscription;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.PortableApplication.Audio;
using HyperWhisper.PortableApplication.Persistence;
using HyperWhisper.SharedCore;
using HyperWhisper.SpeechOutput;

namespace HyperWhisper.PortableApplication.Transcription;

/// <summary>
/// Portable recording/transcription state machine. A processing history row is
/// created before transcription and finalized as completed or failed.
/// </summary>
public sealed class TranscriptionWorkflow : IDisposable
{
    private readonly object _sync = new();
    private readonly IAudioRecorder _recorder;
    private readonly IAudioInputDeviceService _devices;
    private readonly IRecordedAudioTranscriber _transcriber;
    private readonly ITranscriptionPostProcessor? _postProcessor;
    private readonly ITextInjectionService? _textInjection;
    private readonly ITranscriptionHistoryStore _history;
    private readonly CompletedAudioRetention? _audioRetention;
    private readonly IBatchAudioPreprocessor? _audioPreprocessor;
    private readonly DurableAudioImportService? _retryAudioImport;
    private readonly bool _ownsDependencies;
    private IReadOnlyList<AudioInputDevice> _audioDevices = [];
    private string? _selectedDeviceId;
    private CancellationTokenSource? _activeOperation;
    private bool _transcribingFile;
    public bool IsTranscribingFile { get { lock (_sync) return _transcribingFile; } }
    private bool _cancelRequested;
    private bool _disposed;
    private TranscriptionWorkflowState _state = TranscriptionWorkflowState.Idle;
    private string _message = "Ready";
    private string? _errorCode;
    private long _completedCount;
    private Guid _completedTranscriptId;
    // What the store refused to save when its job ended, saved again by SaveUnsavedRowsAsync.
    private readonly List<UnsavedRow> _unsavedRows = [];
    private readonly SemaphoreSlim _savingUnsavedRows = new(1, 1);

    /// <summary>The codes of failures the user can fix on a page of the app.</summary>
    public const string CredentialErrorCode = "workflow.credential_rejected";
    public const string CloudAccountErrorCode = "workflow.cloud_account_required";
    public const string ModelMissingErrorCode = "workflow.model_not_downloaded";

    /// <summary>The recording is kept as a failed History row: its file could not be read.</summary>
    public const string RecordingUnreadableErrorCode = "workflow.recording_unreadable";
    /// <summary>The recording to try again is gone.</summary>
    public const string RetryAudioMissingErrorCode = "workflow.retry_audio_unavailable";

    private static string FailureCodeOf(PortableTranscriptionFailure failure) => failure.Cause switch
    {
        PortableTranscriptionFailureCause.ApiKey => CredentialErrorCode,
        PortableTranscriptionFailureCause.CloudAccount => CloudAccountErrorCode,
        PortableTranscriptionFailureCause.ModelNotDownloaded => ModelMissingErrorCode,
        _ => $"workflow.{failure.Code.ToString().ToLowerInvariant()}",
    };

    /// <summary>The code of a refusal because another job runs. Nothing was started or deleted.</summary>
    public const string BusyErrorCode = "workflow.busy";

    private const string PersistenceErrorCode = "workflow.persistence_failed";
    private const string NotRecordingErrorCode = "workflow.not_recording";

    public TranscriptionWorkflow(
        IAudioRecorder recorder,
        IAudioInputDeviceService devices,
        IRecordedAudioTranscriber transcriber,
        ITranscriptionHistoryStore history,
        ITranscriptionPostProcessor? postProcessor = null,
        ITextInjectionService? textInjection = null,
        bool ownsDependencies = false,
        CompletedAudioRetention? audioRetention = null,
        IBatchAudioPreprocessor? audioPreprocessor = null,
        DurableAudioImportService? retryAudioImport = null)
        : this(recorder, devices, transcriber, history, postProcessor, textInjection, ownsDependencies,
            audioRetention, audioPreprocessor, retryAudioImport, followsDevices: true)
    {
    }

    private TranscriptionWorkflow(
        IAudioRecorder recorder,
        IAudioInputDeviceService devices,
        IRecordedAudioTranscriber transcriber,
        ITranscriptionHistoryStore history,
        ITranscriptionPostProcessor? postProcessor,
        ITextInjectionService? textInjection,
        bool ownsDependencies,
        CompletedAudioRetention? audioRetention,
        IBatchAudioPreprocessor? audioPreprocessor,
        DurableAudioImportService? retryAudioImport,
        bool followsDevices)
    {
        _recorder = recorder ?? throw new ArgumentNullException(nameof(recorder));
        _devices = devices ?? throw new ArgumentNullException(nameof(devices));
        _transcriber = transcriber ?? throw new ArgumentNullException(nameof(transcriber));
        _history = history ?? throw new ArgumentNullException(nameof(history));
        _audioRetention = audioRetention;
        _audioPreprocessor = audioPreprocessor;
        // Optional, and only the Linux head supplies it: the ffmpeg import
        // Transcribe File runs, reused so a retry of a non-WAV row in a local
        // Parakeet mode reaches the WAV-only daemon as a WAV (issue #1675).
        _retryAudioImport = retryAudioImport;
        _postProcessor = postProcessor;
        _textInjection = textInjection;
        _ownsDependencies = ownsDependencies;
        // A new microphone must not replace what the file lane says about its last job.
        if (followsDevices) _devices.DevicesChanged += OnDevicesChanged;
    }

    /// <summary>
    /// A second workflow for files and History retries, so that a dictation can run beside them (macOS
    /// FileJobGate). It shares every service and pastes nothing. A local engine that can do one job at
    /// a time makes the later one wait. This workflow answers for the rows both could not save.
    /// </summary>
    public TranscriptionWorkflow CreateFileLane() => _fileLane = new(
        _recorder, _devices, _transcriber, _history, _postProcessor, textInjection: null,
        ownsDependencies: false, _audioRetention, _audioPreprocessor, _retryAudioImport, followsDevices: false);

    private TranscriptionWorkflow? _fileLane;

    public event EventHandler? Changed;

    /// <summary>How much audio the current or last recording holds.</summary>
    public TimeSpan RecordedDuration => _recorder.Duration;

    /// <summary>
    /// Says whether a finished recording can be read. One that cannot be read is not sent: it is kept
    /// to be tried again. Null looks at nothing.
    /// </summary>
    public Func<string, CancellationToken, Task<bool>>? RecordingReadable { get; init; }

    /// <summary>A text was saved without its mode's clean-up. Raised on any thread.</summary>
    public event Action<PostProcessingFailure>? PostProcessingFailed;

    public TranscriptionWorkflowSnapshot Snapshot
    {
        get
        {
            lock (_sync)
            {
                return new TranscriptionWorkflowSnapshot(
                    _state,
                    _message,
                    _errorCode,
                    _audioDevices,
                    _selectedDeviceId,
                    _transcriber.Capability)
                {
                    CompletedCount = _completedCount,
                    CompletedTranscriptId = _completedTranscriptId,
                };
            }
        }
    }

    /// <summary>
    /// The busy refusal <see cref="TranscribeFileAsync"/> would give right now,
    /// or null. Starts nothing and changes no state.
    /// </summary>
    /// <remarks>
    /// Lets a caller that must do expensive work BEFORE handing a file over (the
    /// Local API's ffmpeg conversion, issue #1572) refuse first, with the very
    /// result the workflow's own check builds. It mirrors that check's order: an
    /// unavailable backend answers null here, because the workflow answers that
    /// case as unavailable, not busy. Advisory only — the state can change
    /// before the caller's <see cref="TranscribeFileAsync"/>, whose own check
    /// still decides.
    /// </remarks>
    public PortableTranscriptionResult? FileTranscriptionBusyRefusal()
    {
        lock (_sync)
        {
            return _transcriber.Capability.IsAvailable && IsActiveState(_state) ? BusyLocked() : null;
        }
    }

    public void RefreshDevices()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var result = _devices.GetAvailableDevices();
        lock (_sync)
        {
            if (result.IsFailure)
            {
                _audioDevices = [];
                _selectedDeviceId = null;
                SetStateLocked(_state, result.Error!.Message, result.Error.Code);
            }
            else
            {
                _audioDevices = result.Value ?? [];
                if (_selectedDeviceId is null || !_audioDevices.Any(item => item.Id == _selectedDeviceId))
                    // #2408: the automatic pick, not the raw OS default, which may be a virtual device.
                    _selectedDeviceId = MicrophoneSelection.AutomaticPick(_audioDevices)?.Id;
                if (_state == TranscriptionWorkflowState.Idle)
                    SetStateLocked(_state, BuildAvailabilityMessage(), null);
            }
        }
        RaiseChanged();
    }

    public void SelectDevice(string? deviceId)
    {
        lock (_sync)
        {
            _selectedDeviceId = _audioDevices.Any(item => item.Id == deviceId) ? deviceId : null;
        }
        RaiseChanged();
    }

    public Task<PortableTranscriptionResult> StartRecordingAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (cancellationToken.IsCancellationRequested)
        {
            lock (_sync) SetStateLocked(TranscriptionWorkflowState.Cancelled, "Recording start cancelled", "workflow.cancelled");
            RaiseChanged();
            return Task.FromResult(PortableTranscriptionResult.Failed(
                PortableTranscriptionErrorCode.Cancelled,
                "Recording start was cancelled."));
        }
        PortableTranscriptionResult result;
        lock (_sync)
        {
            var capability = _transcriber.Capability;
            if (!capability.IsAvailable)
                result = FailLocked("workflow.backend_unavailable", capability.UnavailableReason ?? "No transcription backend is available.", PortableTranscriptionErrorCode.BackendUnavailable);
            else if (_selectedDeviceId is null)
                result = FailLocked("workflow.no_audio_device", "No audio input device is available.", PortableTranscriptionErrorCode.BackendUnavailable);
            else if (IsActiveState(_state))
                result = BusyLocked();
            else
            {
                var started = _recorder.Start(new AudioRecordingOptions(_selectedDeviceId));
                if (started.IsFailure)
                    result = FailLocked(started.Error!.Code, started.Error.Message, PortableTranscriptionErrorCode.TranscriptionFailed);
                else
                {
                    _cancelRequested = false;
                    SetStateLocked(TranscriptionWorkflowState.Recording, "Recording…", null);
                    result = PortableTranscriptionResult.Success("Recording started", capability.DisplayName);
                }
            }
        }
        RaiseChanged();
        return Task.FromResult(result);
    }

    public async Task<PortableTranscriptionResult> StopAndTranscribeAsync(
        TranscriptionWorkflowRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(_disposed, this);
        CancellationTokenSource operation;
        PortableTranscriptionResult? immediateFailure = null;
        lock (_sync)
        {
            if (_state != TranscriptionWorkflowState.Recording)
            {
                // Like a busy refusal, it leaves the state of a job that runs alone.
                immediateFailure = FailedResult(NotRecordingErrorCode, "No recording is active.", PortableTranscriptionErrorCode.InvalidRequest);
                if (!IsActiveState(_state))
                    SetStateLocked(TranscriptionWorkflowState.Failed, "No recording is active.", NotRecordingErrorCode);
                operation = null!;
            }
            else
            {
                SetStateLocked(TranscriptionWorkflowState.Stopping, "Finishing recording…", null);
                operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                _activeOperation = operation;
            }
        }
        RaiseChanged();
        if (immediateFailure is not null) return immediateFailure;

        var duration = _recorder.Duration;
        var stopped = _recorder.Stop();
        if (stopped.IsFailure && !HasRecordedAudio())
            return await CompleteStopFailureAsync(stopped.Error!, duration, request, operation).ConfigureAwait(false);

        // A capture that broke off is transcribed as far as it got.
        var audioPath = stopped.Value ?? _recorder.RecordingPath!;
        var cancelledAfterStop = false;
        lock (_sync)
        {
            if (_cancelRequested || operation.IsCancellationRequested)
            {
                DeleteRecording(audioPath);
                FinishOperationLocked(operation);
                SetStateLocked(TranscriptionWorkflowState.Cancelled, "Transcription cancelled", "workflow.cancelled");
                cancelledAfterStop = true;
            }
            else SetStateLocked(TranscriptionWorkflowState.Transcribing, "Transcribing recording…", null);
        }
        RaiseChanged();
        if (cancelledAfterStop)
            return PortableTranscriptionResult.Failed(PortableTranscriptionErrorCode.Cancelled, "Transcription was cancelled.");

        try
        {
            if (RecordingReadable is { } readable && !await readable(audioPath, operation.Token).ConfigureAwait(false))
                return await CompleteUnreadableAsync(audioPath, duration, request, operation).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return CompleteCancelled(operation, audioPath, ownsAudio: true); }

        return await TranscribeAndPersistAsync(
            audioPath, duration, request, operation, ownsAudio: true,
            isImport: false, injectText: true, cancellationToken).ConfigureAwait(false);
    }

    public Task<PortableTranscriptionResult> TranscribeFileAsync(
        string audioPath,
        TranscriptionWorkflowRequest request,
        CancellationToken cancellationToken = default) =>
        TranscribeFileCoreAsync(audioPath, request, ownsAudio: false, cancellationToken);

    /// <summary>
    /// Transcribes a file the app itself made. Its History row keeps the file, also when that fails or
    /// is cancelled; the file is deleted only when there is no row to retry it from. A refusal with
    /// <see cref="BusyErrorCode"/> leaves the file to the caller, who can wait with
    /// <see cref="WaitUntilFreeAsync"/> and try again.
    /// </summary>
    internal Task<PortableTranscriptionResult> TranscribeOwnedFileAsync(
        string audioPath,
        TranscriptionWorkflowRequest request,
        CancellationToken cancellationToken = default) =>
        TranscribeOwnedFileAsync(audioPath, request, copiedFrom: null, rowAdded: null, cancellationToken);

    private Task<PortableTranscriptionResult> TranscribeOwnedFileAsync(
        string audioPath,
        TranscriptionWorkflowRequest request,
        Transcript? copiedFrom,
        Action<Guid>? rowAdded,
        CancellationToken cancellationToken)
    {
        // First, because any other refusal overwrites the running job's state.
        lock (_sync)
        {
            if (IsOccupiedLocked()) return Task.FromResult(BusyLocked());
        }
        return TranscribeFileCoreAsync(audioPath, request, ownsAudio: true, cancellationToken, copiedFrom, rowAdded);
    }

    /// <summary>
    /// Completes when no recording, transcription or retry runs. It sleeps between state changes, and
    /// reserves nothing: another job can still start before the caller's own.
    /// </summary>
    internal async Task WaitUntilFreeAsync(CancellationToken cancellationToken)
    {
        using var changed = new SemaphoreSlim(0);
        void OnChanged(object? sender, EventArgs e) => changed.Release();
        Changed += OnChanged;
        try
        {
            while (true)
            {
                lock (_sync)
                {
                    if (!IsOccupiedLocked()) return;
                }
                await changed.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally { Changed -= OnChanged; }
    }

    /// <summary>
    /// A cancelled job leaves the active states at once but unwinds later, and its end then marks
    /// whatever runs as cancelled. An app-owned file, which can wait, waits for that end too.
    /// </summary>
    private bool IsOccupiedLocked() => IsActiveState(_state) || _activeOperation is not null;

    /// <summary>
    /// "Retry With…": transcribes a copy of a recording into a new History row and leaves the first one as
    /// it is, as on macOS. <paramref name="rowAdded"/> gets the new row's id as soon as it is saved, on any
    /// thread.
    /// </summary>
    public async Task<PortableTranscriptionResult> TranscribeCopyAsync(
        Transcript source,
        TranscriptionWorkflowRequest request,
        Action<Guid>? rowAdded = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(_disposed, this);
        var frozenRequest = request.Snapshot();
        if (_retryAudioImport is null || frozenRequest.SelectedMode is null)
            return FailedResult("workflow.retry_unavailable", "Choose a mode to retry this transcription.", PortableTranscriptionErrorCode.InvalidRequest);
        if (!TryResolveRetryAudio(source.AudioFilePath, out var audioPath))
            return FailedResult("workflow.retry_audio_unavailable", "The retry audio is missing or unsafe to open.", PortableTranscriptionErrorCode.InvalidRequest);
        PlatformResult<string> copy;
        try
        {
            copy = await NeedsConversionAsync(frozenRequest.SelectedMode, audioPath, cancellationToken).ConfigureAwait(false)
                ? await _retryAudioImport.ImportAsync(audioPath, progress: null, cancellationToken).ConfigureAwait(false)
                : await _retryAudioImport.ImportOriginalAsync(audioPath, long.MaxValue, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return PortableTranscriptionResult.Failed(PortableTranscriptionErrorCode.Cancelled, "Transcription was cancelled.");
        }
        if (copy.IsFailure)
            return FailedResult(copy.Error!.Code, copy.Error.Message, PortableTranscriptionErrorCode.InvalidRequest);

        var result = await TranscribeOwnedFileAsync(copy.Value!, frozenRequest, source, rowAdded, cancellationToken).ConfigureAwait(false);
        if (IsBusyRefusal(result)) DeleteRecording(copy.Value!);
        return result;
    }

    private async Task<PortableTranscriptionResult> TranscribeFileCoreAsync(
        string audioPath,
        TranscriptionWorkflowRequest request,
        bool ownsAudio,
        CancellationToken cancellationToken,
        Transcript? copiedFrom = null,
        Action<Guid>? rowAdded = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(audioPath) || !File.Exists(audioPath))
            return FailAndNotify("workflow.file_missing", "Choose an existing audio file.", PortableTranscriptionErrorCode.InvalidRequest);
        var fullAudioPath = Path.GetFullPath(audioPath);

        CancellationTokenSource operation;
        PortableTranscriptionResult? immediateFailure = null;
        lock (_sync)
        {
            var capability = _transcriber.Capability;
            if (!capability.IsAvailable)
                immediateFailure = FailLocked("workflow.backend_unavailable", capability.UnavailableReason ?? "No transcription backend is available.", PortableTranscriptionErrorCode.BackendUnavailable);
            else if (IsActiveState(_state))
                immediateFailure = BusyLocked();
            if (immediateFailure is not null) operation = null!;
            else
            {
                operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                _activeOperation = operation;
                _cancelRequested = false;
                SetStateLocked(TranscriptionWorkflowState.Transcribing, "Transcribing file…", null);
                _transcribingFile = true;
            }
        }
        RaiseChanged();
        if (immediateFailure is not null)
        {
            // Busy is not an end: the caller still owns the file and can wait.
            if (ownsAudio && immediateFailure.WorkflowErrorCode != BusyErrorCode) DeleteRecording(fullAudioPath);
            return immediateFailure;
        }
        // The first row knows the length of an MP3, which its header does not give here.
        var duration = copiedFrom is not null
            ? TimeSpan.FromSeconds(copiedFrom.Duration)
            : await ReadFileDurationAsync(fullAudioPath, operation.Token).ConfigureAwait(false);
        return await TranscribeAndPersistAsync(
            fullAudioPath, duration, request, operation,
            ownsAudio, isImport: ownsAudio,
            injectText: false, cancellationToken,
            // Set only while no text of that recording is saved: then this is the same recording.
            recordingId: copiedFrom?.RecordingId, rowAdded: rowAdded).ConfigureAwait(false);
    }

    /// <summary>
    /// The length a file's History row records. A WAV's length comes from its RIFF
    /// header; any other container, or a file that cannot be read, records zero, as
    /// every file did before. It never throws.
    /// </summary>
    private static async Task<TimeSpan> ReadFileDurationAsync(string audioPath, CancellationToken cancellationToken)
    {
        try
        {
            var metadata = await new StreamingFileAudioMetadataSource()
                .ReadAsync(audioPath, cancellationToken).ConfigureAwait(false);
            return metadata?.Duration is { } duration && duration > TimeSpan.Zero
                ? duration
                : TimeSpan.Zero;
        }
        catch (Exception)
        {
            // Anything the probe throws (a FIFO's NotSupportedException included) must not
            // escape here: the state is already Transcribing, and nothing would reset it.
            return TimeSpan.Zero;
        }
    }

    /// <param name="injectText">The recording bar's Retry delivers its text like the dictation it repeats.
    /// History's leaves it in History.</param>
    public async Task<PortableTranscriptionResult> RetryTranscriptAsync(
        Guid transcriptId,
        TranscriptionWorkflowRequest request,
        CancellationToken cancellationToken = default,
        bool injectText = false)
    {
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(_disposed, this);
        var frozenRequest = request.Snapshot();
        var retryStore = _history as ITranscriptionRetryStore;

        CancellationTokenSource operation;
        PortableTranscriptionResult? immediateFailure = null;
        lock (_sync)
        {
            var capability = _transcriber.Capability;
            if (!capability.IsAvailable)
                immediateFailure = FailLocked("workflow.backend_unavailable", capability.UnavailableReason ?? "No transcription backend is available.", PortableTranscriptionErrorCode.BackendUnavailable);
            else if (IsActiveState(_state))
                immediateFailure = BusyLocked();
            else if (frozenRequest.SelectedMode is null)
                immediateFailure = FailLocked("workflow.retry_mode_required", "Choose a mode to retry this transcription.", PortableTranscriptionErrorCode.InvalidRequest);
            else if (retryStore is null)
                immediateFailure = FailLocked("workflow.retry_unavailable", "This history store does not support retry.", PortableTranscriptionErrorCode.InvalidRequest);

            if (immediateFailure is not null) operation = null!;
            else
            {
                operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                _activeOperation = operation;
                _cancelRequested = false;
                SetStateLocked(TranscriptionWorkflowState.Retrying, "Retrying transcription…", null);
            }
        }
        RaiseChanged();
        if (immediateFailure is not null) return immediateFailure;

        Transcript? claimedTranscript = null;
        // The WAV a non-WAV row was converted into for Parakeet (#1675). The row
        // keeps its own audio; this copy only feeds the daemon, so it is deleted
        // whatever the outcome.
        string? convertedRetryAudio = null;
        try
        {
            var candidate = await _history.GetAsync(transcriptId, operation.Token).ConfigureAwait(false);
            if (candidate is null)
                return CompleteFailure("workflow.retry_not_found", "The transcript no longer exists.", PortableTranscriptionErrorCode.InvalidRequest, operation);
            if (candidate.Status != TranscriptStatus.Failed)
                return CompleteFailure("workflow.retry_not_failed", "Only failed transcriptions can be retried.", PortableTranscriptionErrorCode.InvalidRequest, operation);
            if (!TryResolveRetryAudio(candidate.AudioFilePath, out var audioPath))
                return CompleteFailure(RetryAudioMissingErrorCode, "The retry audio is missing or unsafe to open.", PortableTranscriptionErrorCode.InvalidRequest, operation);

            var started = await retryStore!.TryBeginRetryAsync(
                transcriptId, DateTime.UtcNow, operation.Token).ConfigureAwait(false);
            if (!started.IsStarted)
            {
                var (code, message) = started.Status switch
                {
                    HistoryRetryStartStatus.NotFound => ("workflow.retry_not_found", "The transcript no longer exists."),
                    HistoryRetryStartStatus.NotFailed => ("workflow.retry_not_failed", "Only failed transcriptions can be retried."),
                    _ => ("workflow.retry_conflict", "The transcript changed before retry could start."),
                };
                return CompleteFailure(code, message, PortableTranscriptionErrorCode.InvalidRequest, operation);
            }
            claimedTranscript = started.Transcript;

            // Recheck after the database claim so a swapped/deleted path never
            // reaches a transcription backend as a valid retry input.
            if (!TryResolveRetryAudio(started.Transcript!.AudioFilePath, out var claimedAudioPath)
                || !string.Equals(audioPath, claimedAudioPath, StringComparison.Ordinal))
            {
                return await CompleteTerminalFailureAsync(
                    started.Transcript,
                    "workflow.retry_audio_unavailable",
                    "The retry audio became unavailable.",
                    PortableTranscriptionErrorCode.InvalidRequest,
                    operation).ConfigureAwait(false);
            }

            var retryAudioPath = claimedAudioPath;
            if (_retryAudioImport is not null && await NeedsConversionAsync(frozenRequest.SelectedMode, claimedAudioPath, operation.Token).ConfigureAwait(false))
            {
                var converted = await _retryAudioImport.ImportAsync(claimedAudioPath, progress: null, operation.Token).ConfigureAwait(false);
                if (converted.IsSuccess) convertedRetryAudio = converted.Value!;
                operation.Token.ThrowIfCancellationRequested();
                if (converted.IsFailure)
                    return await CompleteTerminalFailureAsync(
                        started.Transcript,
                        "workflow.retry_audio_conversion_failed",
                        "The selected mode reads WAV audio only, and this recording could not be converted to WAV.",
                        PortableTranscriptionErrorCode.InvalidRequest,
                        operation).ConfigureAwait(false);
                retryAudioPath = convertedRetryAudio!;
            }

            return await TranscribeAndPersistAsync(
                retryAudioPath, TimeSpan.FromSeconds(started.Transcript.Duration), frozenRequest, operation,
                ownsAudio: false, isImport: false,
                injectText, cancellationToken, started.Transcript,
                RetryCancellationSnapshot.Capture(started.Transcript)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested || cancellationToken.IsCancellationRequested)
        {
            return claimedTranscript is null
                ? CompleteCancelled(operation)
                : await CompleteRetryCancelledAsync(
                    claimedTranscript, RetryCancellationSnapshot.Capture(claimedTranscript), operation).ConfigureAwait(false);
        }
        catch (Exception)
        {
            if (claimedTranscript is not null)
                return await CompleteTerminalFailureAsync(
                    claimedTranscript,
                    "workflow.retry_failed",
                    "The transcription retry failed unexpectedly.",
                    PortableTranscriptionErrorCode.TranscriptionFailed,
                    operation).ConfigureAwait(false);
            return CompleteFailure(
                "workflow.retry_failed",
                "The transcription retry failed unexpectedly.",
                PortableTranscriptionErrorCode.TranscriptionFailed,
                operation);
        }
        finally
        {
            if (convertedRetryAudio is not null) DeleteRecording(convertedRetryAudio);
        }
    }

    /// <summary>
    /// Whether the mode cannot read this audio as it is. The local Parakeet daemon takes any WAV. Meta Muse and
    /// AssemblyAI Dictation take only the plain kind the app records, and an imported WAV can be another.
    /// </summary>
    private static async Task<bool> NeedsConversionAsync(Mode? mode, string path, CancellationToken cancellationToken)
    {
        if (mode is null) return false;
        if (!string.Equals(mode.ProviderType, "cloud", StringComparison.OrdinalIgnoreCase))
            return string.Equals(mode.LocalEngine, "parakeet", StringComparison.OrdinalIgnoreCase) && !IsWaveFile(path);
        if (!IsCloudWaveOnly(mode)) return false;
        if (!IsWaveFile(path)) return true;
        try
        {
            return await new StreamingFileAudioMetadataSource().ReadAsync(path, cancellationToken).ConfigureAwait(false)
                is { IsMuseCompatibleWave: false };
        }
        // It fails at the transcriber, as an unreadable file always did.
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return false; }
    }

    private static bool IsCloudWaveOnly(Mode mode)
    {
        var provider = SharedCoreBridge.EffectiveModeCloudProvider(mode.CloudProvider);
        return string.Equals(provider, "meta", StringComparison.OrdinalIgnoreCase)
            || string.Equals(mode.CloudTranscriptionModel?.Trim(), "dictation", StringComparison.Ordinal)
            || (string.Equals(provider, "hyperwhisper", StringComparison.OrdinalIgnoreCase)
                && string.Equals(mode.CloudAccuracyTier, "metaMuse", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Whether the file is a RIFF/WAVE by its content, not its name. An
    /// unreadable file answers true, so it goes to the transcriber unconverted
    /// and fails there as it always did.
    /// </summary>
    private static bool IsWaveFile(string path)
    {
        try
        {
            Span<byte> header = stackalloc byte[12];
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) < header.Length) return false;
            return header[..4].SequenceEqual("RIFF"u8) && header[8..12].SequenceEqual("WAVE"u8);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    public Task CancelAsync()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var shouldStopRecorder = false;
        lock (_sync)
        {
            if (!IsActiveState(_state))
                return Task.CompletedTask;
            shouldStopRecorder = _state == TranscriptionWorkflowState.Recording;
            _cancelRequested = true;
            _activeOperation?.Cancel();
            SetStateLocked(TranscriptionWorkflowState.Cancelled, "Cancelled", "workflow.cancelled");
        }
        string? cancelledPath = null;
        if (shouldStopRecorder)
        {
            if (_recorder.IsRecording && _recorder.Stop() is { IsSuccess: true } stopped) cancelledPath = stopped.Value;
            // A capture that failed, on a full disk for one, gives no path but has written a file.
            cancelledPath ??= _recorder.RecordingPath;
        }
        if (cancelledPath is not null) DeleteRecording(cancelledPath);
        RaiseChanged();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        var shouldStopRecorder = false;
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _activeOperation?.Cancel();
            shouldStopRecorder = _state == TranscriptionWorkflowState.Recording && _recorder.IsRecording;
        }
        _devices.DevicesChanged -= OnDevicesChanged;
        if (shouldStopRecorder)
        {
            var stopped = _recorder.Stop();
            if (stopped.IsSuccess) DeleteRecording(stopped.Value!);
        }
        if (_ownsDependencies)
        {
            _recorder.Dispose();
            _devices.Dispose();
            if (_transcriber is IDisposable disposable) disposable.Dispose();
            _textInjection?.Dispose();
        }
    }

    private async Task<PortableTranscriptionResult> TranscribeAndPersistAsync(
        string audioPath,
        TimeSpan duration,
        TranscriptionWorkflowRequest request,
        CancellationTokenSource operation,
        bool ownsAudio,
        bool isImport,
        bool injectText,
        CancellationToken callerToken,
        Transcript? existingTranscript = null,
        RetryCancellationSnapshot? retryCancellation = null,
        Guid? recordingId = null,
        Action<Guid>? rowAdded = null)
    {
        var transcript = existingTranscript ?? NewTranscript(audioPath, duration, request);
        // One id for every send of this recording; a retried row brings its own.
        recordingId = transcript.RecordingId ??= recordingId ?? Guid.NewGuid();
        request = request with { RecordingId = recordingId };
        try
        {
            if (existingTranscript is null)
            {
                await _history.AddAsync(transcript, operation.Token).ConfigureAwait(false);
                rowAdded?.Invoke(transcript.Id);
            }
        }
        // Whatever a store throws once the job is cancelled: a cancelled recording is never kept.
        catch (Exception) when (operation.IsCancellationRequested || callerToken.IsCancellationRequested)
        {
            return retryCancellation is not null
                ? await CompleteRetryCancelledAsync(transcript, retryCancellation, operation).ConfigureAwait(false)
                : CompleteCancelled(operation, audioPath, ownsAudio);
        }
        catch (Exception)
        {
            // An import's copy can go, as the user still has the file. A recording exists only here.
            var isRecording = ownsAudio && !isImport;
            if (isRecording) KeepUnsavedRecording(transcript);
            return CompleteFailure(
                PersistenceErrorCode,
                isRecording
                    ? "The recording could not be saved to History, so it was not transcribed. It was kept: free up disk space, then open History to retry it."
                    : ownsAudio
                        ? "The import could not be saved to History, so it was not transcribed. Your file was not changed: free up disk space, then import it again."
                        : "The processing transcription could not be saved.",
                PortableTranscriptionErrorCode.TranscriptionFailed,
                operation,
                audioPath,
                isImport);
        }

        var transcriptionPath = audioPath;
        if (_audioPreprocessor is not null && await DiscardReplacedTrimmedAudioAsync(transcript).ConfigureAwait(false))
        {
            string? trimmedPath = null;
            try
            {
                var preprocessed = await _audioPreprocessor.PreprocessAsync(audioPath, operation.Token).ConfigureAwait(false);
                if (Path.IsPathFullyQualified(preprocessed.TranscriptionPath)
                    && File.Exists(preprocessed.TranscriptionPath))
                {
                    transcriptionPath = preprocessed.TranscriptionPath;
                    transcript.TrimmedAudioFilePath = trimmedPath = preprocessed.TrimmedAudioPath;
                    _ = await _history.UpdateAsync(transcript, operation.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (operation.IsCancellationRequested || callerToken.IsCancellationRequested)
            {
                return retryCancellation is not null
                    ? await CompleteRetryCancelledAsync(transcript, retryCancellation, operation).ConfigureAwait(false)
                    : await CompleteCancelledAsync(transcript, operation, audioPath, ownsAudio, isImport).ConfigureAwait(false);
            }
            // A trimmed copy the row cannot name goes at once: if later saves fail too, nothing would ever delete it.
            catch
            {
                transcriptionPath = audioPath;
                if (trimmedPath is not null)
                {
                    DeleteRecording(trimmedPath);
                    transcript.TrimmedAudioFilePath = null;
                }
            }
        }

        // The model label, read as the request starts: a mode edited while it runs must not
        // relabel the row it completes.
        var modelLabel = ModelLabelFor(request.SelectedMode);
        PortableTranscriptionResult result;
        try
        {
            result = await _transcriber.TranscribeAsync(transcriptionPath, request, operation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested || callerToken.IsCancellationRequested)
        {
            return retryCancellation is not null
                ? await CompleteRetryCancelledAsync(transcript, retryCancellation, operation).ConfigureAwait(false)
                : await CompleteCancelledAsync(transcript, operation, audioPath, ownsAudio, isImport).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return await CompleteTerminalFailureAsync(
                transcript,
                "workflow.backend_failed",
                "The transcription backend failed unexpectedly.",
                PortableTranscriptionErrorCode.TranscriptionFailed,
                operation,
                audioPath: audioPath,
                isImport: isImport).ConfigureAwait(false);
        }

        // From here the shared dictation coordinator (hw_input::dictation, Rust-unification piece
        // 13) routes the result: what a cancelled, failed or empty transcript means, whether the
        // mode's post-processing runs, and whether the text is delivered to the focused app.
        var route = SharedCoreBridge.DictationStep(
            new DictationState(
                DictationPhase.Transcribing,
                PostProcess: ShouldPostProcess(request.SelectedMode) && _postProcessor is not null,
                InsertText: injectText && request.DeliverText && _textInjection is not null),
            PipelineConfig,
            TranscriptionOutcome(result, operation));
        if (route.Has(DictationAction.DiscardRecording))
            return retryCancellation is not null
                ? await CompleteRetryCancelledAsync(transcript, retryCancellation, operation).ConfigureAwait(false)
                : await CompleteCancelledAsync(transcript, operation, audioPath, ownsAudio, isImport).ConfigureAwait(false);
        if (route.Has(DictationAction.SaveFailed))
        {
            // An empty answer without a backend failure also means no speech (#1742).
            var failure = route.Error == DictationError.NoSpeech ? null : result.Failure;
            var message = failure?.Message ?? (result.CreditsCharged is > 0
                ? $"No speech was detected · {result.CreditsCharged} credits"
                : "No speech was detected.");
            var terminal = await CompleteTerminalFailureAsync(
                transcript,
                failure is null ? "workflow.no_speech" : FailureCodeOf(failure),
                message,
                failure?.Code ?? PortableTranscriptionErrorCode.TranscriptionFailed,
                operation,
                result.Provider,
                audioPath,
                isImport).ConfigureAwait(false);
            return terminal with { CreditsCharged = result.CreditsCharged };
        }

        try
        {
            operation.Token.ThrowIfCancellationRequested();
            var rawText = result.Text!.Trim();
            // The local engine's own vocabulary correction (the Parakeet
            // family's phonetic pass). It runs HERE, once, after rawText is
            // kept, so the History row's raw transcript is the engine's own
            // text, as it is for Whisper; it used to run inside the router,
            // together with an unanchored substring pass, so TranscribedText
            // already held the swaps and SpeechOutputProcessor's \b pass then
            // applied every replacement row a second time (issue #1622).
            var correctedText = ApplyLocalEngineVocabularyCorrection(rawText, request);
            string? postProcessedText = null;
            var (processingInput, postProcessingProvider) = (correctedText, (string?)null);
            PostProcessingFailure? postProcessingFailure = null;
            if (route.Has(DictationAction.PostProcess))
            {
                (var enhanced, var provider, postProcessingFailure) =
                    await ApplyPostProcessingAsync(correctedText, request, operation.Token).ConfigureAwait(false);
                // A failed, skipped or empty enhancement keeps the raw text (insert_raw).
                route = SharedCoreBridge.DictationStep(
                    route.State,
                    PipelineConfig,
                    provider is null ? DictationEvent.PostProcessFailed : DictationEvent.PostProcessSucceeded);
                if (provider is not null) (processingInput, postProcessingProvider) = (enhanced, provider);
            }

            var output = SpeechOutputProcessor.Process(new SpeechOutputProcessingRequest(
                processingInput,
                request.Language ?? request.SelectedMode?.Language ?? "auto",
                // A clean-up that did not run gets what a mode with clean-up off gets: spoken breaks
                // and filler words are handled here instead.
                postProcessingProvider is null
                    ? PortablePostProcessingMode.Off : ToPortablePostProcessingMode(request.SelectedMode),
                request.VocabularyReplacements ?? [],
                request.ModeVocabularyReplacements ?? [],
                request.OutputOptions ?? BuildDefaultOutputOptions(request.SelectedMode),
                await ResolveCursorContextAsync(request, route, operation.Token).ConfigureAwait(false),
                result.DetectedLanguage));
            var finalText = output.TranscriptText;
            if (postProcessingProvider is not null) postProcessedText = finalText;

            if (operation.IsCancellationRequested || callerToken.IsCancellationRequested)
                return retryCancellation is not null
                    ? await CompleteRetryCancelledAsync(transcript, retryCancellation, operation).ConfigureAwait(false)
                    : await CompleteCancelledAsync(transcript, operation, audioPath, ownsAudio, isImport).ConfigureAwait(false);

            TextInjectionOutcome? injectionOutcome = null;
            if (route.Has(DictationAction.InsertRaw) || route.Has(DictationAction.InsertPostProcessed))
            {
                try
                {
                    injectionOutcome = await TranscriptionTextDelivery.DeliverAsync(
                        _textInjection!,
                        output.InjectionText,
                        request.PasteResultText,
                        operation.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (operation.IsCancellationRequested)
                {
                    return retryCancellation is not null
                        ? await CompleteRetryCancelledAsync(transcript, retryCancellation, operation).ConfigureAwait(false)
                        : await CompleteCancelledAsync(
                            transcript, operation, audioPath, ownsAudio, isImport).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Paste/clipboard failure never invalidates a successful
                    // transcription; Linux injection already degrades to copy.
                    injectionOutcome = TextInjectionOutcome.Failed;
                }
            }

            PopulateCompletedTranscript(
                transcript, request, result, finalText, rawText, postProcessedText, postProcessingProvider, modelLabel);
            var replacement = ownsAudio && _audioRetention is { ShouldKeepAudio: true }
                && await _audioRetention.TransformAsync(audioPath, operation.Token).ConfigureAwait(false) is { IsSuccess: true } transformed
                && !string.Equals(transformed.Value, audioPath, StringComparison.Ordinal)
                    ? transformed.Value
                    : null;
            transcript.RecordingId = null; // retired by the save that stores the final text
            await SaveCompletedTranscriptAsync(transcript, replacement, operation.Token).ConfigureAwait(false);
            await SaveUnsavedRowsAsync().ConfigureAwait(false);
            lock (_sync)
            {
                FinishOperationLocked(operation);
                SetStateLocked(
                    TranscriptionWorkflowState.Completed,
                    BuildCompletionMessage(injectionOutcome),
                    null);
                _completedTranscriptId = transcript.Id;
                _completedCount++;
            }
            RaiseChanged();
            if (postProcessingFailure is not null)
                try { PostProcessingFailed?.Invoke(postProcessingFailure); } catch (Exception) { }
            return PortableTranscriptionResult.Success(finalText, result.Provider ?? _transcriber.Capability.DisplayName) with
            {
                RawText = rawText,
                PostProcessedText = postProcessedText,
                PostProcessingProvider = postProcessingProvider,
                PostProcessingFailure = postProcessingFailure,
                InjectionOutcome = injectionOutcome,
                Timestamps = request.StoreWordTimestamps ? result.Timestamps : null,
            };
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested || callerToken.IsCancellationRequested)
        {
            transcript.RecordingId = recordingId;
            return retryCancellation is not null
                ? await CompleteRetryCancelledAsync(transcript, retryCancellation, operation).ConfigureAwait(false)
                : await CompleteCancelledAsync(transcript, operation, audioPath, ownsAudio, isImport).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The final text is not saved, so the next retry is still this recording.
            transcript.RecordingId = recordingId;
            return await CompleteTerminalFailureAsync(
                transcript,
                PersistenceErrorCode,
                "The completed transcription could not be saved.",
                PortableTranscriptionErrorCode.TranscriptionFailed,
                operation,
                result.Provider,
                audioPath,
                isImport,
                advice: "The audio was kept: free up disk space, then open History to retry it.").ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Where the caret is as the text is about to be inserted. It may have moved since the recording
    /// started, so a caller that can look again gives <see cref="TranscriptionWorkflowRequest.ReadCursorContext"/>.
    /// </summary>
    private static async ValueTask<PortableCursorContext> ResolveCursorContextAsync(
        TranscriptionWorkflowRequest request, DictationStepResult route, CancellationToken cancellationToken)
    {
        if (request.ReadCursorContext is not { } read
            || request.OutputOptions is not { AutocapitalizeInsert: true }
            || !(route.Has(DictationAction.InsertRaw) || route.Has(DictationAction.InsertPostProcessed)))
            return request.CursorContext;
        try { return await read(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception) { return PortableCursorContext.Unknown; }
    }

    private static async ValueTask<ApplicationContextSnapshot?> ResolveApplicationContextAsync(
        TranscriptionWorkflowRequest request, CancellationToken cancellationToken)
    {
        if (request.ReadScreenText is not { } read) return request.ApplicationContext;
        string? text;
        try { text = await read(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception) { text = null; }
        return string.IsNullOrWhiteSpace(text) ? request.ApplicationContext
            : (request.ApplicationContext ?? new ApplicationContextSnapshot()) with { ScreenOcrText = text };
    }

    /// <summary>The coordinator settings the batch pipeline reads. Sounds belong to the head.</summary>
    private static readonly DictationConfig PipelineConfig = new(SoundEffects: false);

    /// <summary>
    /// The coordinator event for a transcriber's answer. A cancelled operation wins over any
    /// answer; a failure with no reason, or a success with only whitespace, heard no speech.
    /// </summary>
    private static DictationEvent TranscriptionOutcome(PortableTranscriptionResult result, CancellationTokenSource operation)
    {
        if (operation.IsCancellationRequested || result.Failure?.Code == PortableTranscriptionErrorCode.Cancelled)
            return DictationEvent.TranscriptionCancelled;
        if (!result.IsSuccess)
            return result.Failure is null ? DictationEvent.TranscriptionEmpty : DictationEvent.TranscriptionFailed;
        return string.IsNullOrWhiteSpace(result.Text) ? DictationEvent.TranscriptionEmpty : DictationEvent.TranscriptionSucceeded;
    }

    /// <summary>
    /// Runs the transcriber's local engine vocabulary correction over its raw
    /// text, when it has one (<see cref="ILocalEngineVocabularyCorrection"/>).
    /// Every other transcriber gets <paramref name="rawText"/> back. A failure
    /// degrades to the raw text: a vocabulary pass must never fail a
    /// transcription that already succeeded.
    /// </summary>
    private string ApplyLocalEngineVocabularyCorrection(string rawText, TranscriptionWorkflowRequest request)
    {
        if (_transcriber is not ILocalEngineVocabularyCorrection corrector) return rawText;
        try
        {
            var corrected = corrector.ApplyLocalVocabularyCorrection(rawText, request);
            return string.IsNullOrWhiteSpace(corrected) ? rawText : corrected.Trim();
        }
        catch (Exception)
        {
            return rawText;
        }
    }

    /// <summary>
    /// Runs the optional post-processor. Returns the text to feed into speech
    /// output and the provider to persist, or the raw text and no provider when
    /// post-processing is off, fails, is cancelled, or returns empty output. A clean-up that
    /// failed, for all of the text or for a part of it, also says why.
    /// </summary>
    private async Task<(string ProcessingInput, string? Provider, PostProcessingFailure? Failure)> ApplyPostProcessingAsync(
        string rawText,
        TranscriptionWorkflowRequest request,
        CancellationToken cancellationToken)
    {
        if (!ShouldPostProcess(request.SelectedMode) || _postProcessor is null)
            return (rawText, null, null);

        PortablePostProcessingResult postProcessing;
        try
        {
            request.CleanUpStarting?.Invoke();
            postProcessing = await BreakPreservingPostProcessing.ProcessAsync(
                _postProcessor,
                rawText,
                request.SelectedMode!,
                await ResolveApplicationContextAsync(request, cancellationToken).ConfigureAwait(false),
                request.RecordingId,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            postProcessing = PortablePostProcessingResult.Skipped(
                rawText, "postprocessing.cancelled", "Post-processing was cancelled.");
        }
        catch (Exception)
        {
            postProcessing = PortablePostProcessingResult.Skipped(
                rawText, "postprocessing.failed", "Post-processing failed.");
        }

        var failure = postProcessing.FailureCode is { } code and not "postprocessing.cancelled"
            ? new PostProcessingFailure(code, postProcessing.FailureMessage ?? "Post-processing failed.", request.SelectedMode!)
            : null;
        // Windows keeps the raw transcription whenever post-processing
        // fails, is cancelled, or returns empty output. Never persist a
        // provider or synthetic completion unless enhancement applied.
        if (postProcessing.WasApplied
            && !string.IsNullOrWhiteSpace(postProcessing.Text)
            && !string.IsNullOrWhiteSpace(postProcessing.Provider))
            // The provider id, not the display label, goes to the row and the
            // result (issue #1158; Ray 2026-10-19).
            return (postProcessing.Text.Trim(), postProcessing.StoredProvider, failure);

        return (rawText, null, failure);
    }

    private void PopulateCompletedTranscript(
        Transcript transcript,
        TranscriptionWorkflowRequest request,
        PortableTranscriptionResult result,
        string finalText,
        string rawText,
        string? postProcessedText,
        string? postProcessingProvider,
        TranscriptionLabel? modelLabel)
    {
        transcript.Text = finalText;
        transcript.TranscribedText = rawText;
        transcript.PostProcessedText = postProcessedText;
        transcript.WordTimestampsJson = request.StoreWordTimestamps
            ? result.Timestamps?.ToPersistedJson()
            : null;
        transcript.Status = TranscriptStatus.Completed;
        transcript.FailedReason = null;
        transcript.TranscriptionProvider = result.Provider ?? _transcriber.Capability.DisplayName;
        transcript.PostProcessingProvider = postProcessingProvider;
        transcript.Mode = request.SelectedMode?.Name ?? request.ModeName;
        transcript.ModeId = request.SelectedMode?.Id ?? request.ModeId;
        // The label names the mode's model. When a fallback answered, that is the model that
        // failed; the provider text above names both, so History shows that instead.
        if (result.ServedByFallback) TranscriptionLabels.Clear(transcript);
        else TranscriptionLabels.Stamp(transcript, TranscriptionLabels.ForAnswer(modelLabel, result.AnsweredBy));
    }

    /// <summary>
    /// The model a mode transcribes with, saved on its history row (route, vendor, model id and
    /// name) so History can draw the provider logo, the model and the route badge. Null — and so
    /// nothing saved — when there is no mode or the catalog cannot answer; History then keeps the
    /// provider text, as it does for every row saved before this column existed.
    /// </summary>
    private static TranscriptionLabel? ModelLabelFor(Mode? mode)
    {
        try
        {
            return TranscriptionLabels.ForMode(mode, id => HyperWhisper.ModelManagement.PortableModelCatalog.All
                .FirstOrDefault(model => string.Equals(model.Id, id, StringComparison.Ordinal))?.DisplayName);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Saves a completed row. With Keep audio off, the row is saved without its app-owned audio paths
    /// first and the files are deleted after; when the save fails, the paths and the files stay.
    /// </summary>
    /// <param name="replacement">A new file to keep in place of the row's audio, which is deleted only
    /// after the save; a failed save deletes the new file instead.</param>
    private async Task SaveCompletedTranscriptAsync(
        Transcript transcript, string? replacement, CancellationToken cancellationToken)
    {
        var (audio, trimmed) = (transcript.AudioFilePath, transcript.TrimmedAudioFilePath);
        string? releasedAudio = null, releasedTrimmed = null;
        if (_audioRetention is { ShouldKeepAudio: false })
        {
            releasedTrimmed = ReleaseTrimmedAudio(transcript);
            if (audio is not null && _audioRetention.CanRelease(audio))
            {
                releasedAudio = audio;
                transcript.AudioFilePath = null;
            }
        }

        if (replacement is not null) transcript.AudioFilePath = replacement;

        var saved = false;
        try { saved = await _history.UpdateAsync(transcript, cancellationToken).ConfigureAwait(false); }
        finally
        {
            if (!saved)
            {
                (transcript.AudioFilePath, transcript.TrimmedAudioFilePath) = (audio, trimmed);
                if (replacement is not null) DeleteRecording(replacement);
            }
        }
        if (!saved) throw new InvalidOperationException("The processing transcript disappeared before completion.");

        if (replacement is not null && audio is not null) DeleteRecording(audio);
        await DeleteReleasedAudioAsync(releasedAudio).ConfigureAwait(false);
        await DeleteReleasedAudioAsync(releasedTrimmed).ConfigureAwait(false);
    }

    /// <summary>
    /// Deletes the silence-trimmed copy an earlier attempt left on a retried row, before this attempt
    /// makes its own. False when the row could not be saved: it keeps that copy, and nothing is trimmed.
    /// </summary>
    private async Task<bool> DiscardReplacedTrimmedAudioAsync(Transcript transcript)
    {
        if (ReleaseTrimmedAudio(transcript) is not { } replaced) return true;
        try { _ = await _history.UpdateAsync(transcript, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception)
        {
            transcript.TrimmedAudioFilePath = replaced;
            return false;
        }
        await DeleteReleasedAudioAsync(replaced).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Takes the silence-trimmed copy off the row and returns its path, or null when there is none the
    /// app may delete. The caller deletes the file once the row no longer points at it.
    /// </summary>
    private string? ReleaseTrimmedAudio(Transcript transcript)
    {
        if (transcript.TrimmedAudioFilePath is not { } trimmed || _audioRetention?.CanRelease(trimmed) != true) return null;
        transcript.TrimmedAudioFilePath = null;
        return trimmed;
    }

    /// <summary>Never cancelled: once the row is saved, stopping here would only leave a file nothing points at.</summary>
    private async Task DeleteReleasedAudioAsync(string? path)
    {
        if (path is null || _audioRetention is null) return;
        try { _ = await _audioRetention.DeleteAsync(path, CancellationToken.None).ConfigureAwait(false); }
        // The recording-root inventory still reports the orphan.
        catch (Exception) { }
    }

    private static bool ShouldPostProcess(Mode? mode) =>
        mode is not null
        && (mode.PostProcessingMode == 1
            || (mode.PostProcessingMode == 2
                && string.Equals(mode.PostProcessingProvider, "local_llm", StringComparison.OrdinalIgnoreCase)));

    private static PortablePostProcessingMode ToPortablePostProcessingMode(Mode? mode) => mode?.PostProcessingMode switch
    {
        1 => PortablePostProcessingMode.Cloud,
        2 => PortablePostProcessingMode.Local,
        _ => PortablePostProcessingMode.Off,
    };

    private static SpeechOutputProcessingOptions BuildDefaultOutputOptions(Mode? mode) => new(
        RemoveFillerWords: true,
        RemoveTrailingPeriod: mode?.RemoveTrailingPeriod == true,
        AppendTrailingSpace: true,
        AutocapitalizeInsert: false,
        Punctuation: mode?.Punctuation ?? true,
        Capitalization: mode?.Capitalization ?? true,
        ProfanityFilter: mode?.ProfanityFilter ?? false);

    private async Task<PortableTranscriptionResult> CompleteTerminalFailureAsync(
        Transcript transcript,
        string code,
        string message,
        PortableTranscriptionErrorCode resultCode,
        CancellationTokenSource operation,
        string? provider = null,
        string? audioPath = null,
        bool isImport = false,
        string? advice = null)
    {
        string? trimmed = null;
        var savedPaths = (transcript.AudioFilePath, transcript.TrimmedAudioFilePath);
        transcript.Status = TranscriptStatus.Failed;
        transcript.FailedReason = message;
        transcript.Text = $"Transcription failed: {message}";
        if (!string.IsNullOrWhiteSpace(provider)) transcript.TranscriptionProvider = provider;
        try
        {
            // Files go only after the save: a row that could not be updated still points at them.
            var rowIsGone = !await _history.UpdateAsync(transcript, CancellationToken.None).ConfigureAwait(false);
            if (rowIsGone)
            {
                trimmed = ReleaseTrimmedAudio(transcript);
                advice = null;
            }
            // The row keeps an import's copy, so that History can retry it. Without a row nothing would.
            if (isImport && audioPath is not null && rowIsGone) DeleteRecording(audioPath);
            await DeleteReleasedAudioAsync(trimmed).ConfigureAwait(false);
            await SaveUnsavedRowsAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The files stay, so the row must keep naming them.
            (transcript.AudioFilePath, transcript.TrimmedAudioFilePath) = savedPaths;
            KeepUnsaved(new(transcript, UnsavedRowKind.Update));
        }

        PortableTranscriptionResult result;
        lock (_sync)
        {
            FinishOperationLocked(operation);
            // The advice is for now; the row keeps only the reason.
            result = FailLocked(code, advice is null ? message : $"{message} {advice}", resultCode);
        }
        RaiseChanged();
        return result;
    }

    private async Task<PortableTranscriptionResult> CompleteCancelledAsync(
        Transcript transcript,
        CancellationTokenSource operation,
        string audioPath,
        bool ownsAudio,
        bool isImport)
    {
        if (isImport) return await CompleteCancelledImportAsync(transcript, operation, audioPath).ConfigureAwait(false);
        var safeToDeleteOwnedAudio = false;
        try
        {
            safeToDeleteOwnedAudio = await _history.DeleteAsync(
                transcript.Id, CancellationToken.None).ConfigureAwait(false);
            if (!safeToDeleteOwnedAudio)
            {
                // A false result normally means the row is already gone. Check
                // explicitly so a custom/racing store can never leave a row
                // pointing at audio that cancellation then deletes.
                safeToDeleteOwnedAudio = await _history.GetAsync(
                    transcript.Id, CancellationToken.None).ConfigureAwait(false) is null;
            }
        }
        catch (Exception) { }

        if (!safeToDeleteOwnedAudio && !await MarkCancellationCleanupFailedAsync(transcript).ConfigureAwait(false))
        {
            // The store refuses every write. Cancelling still deletes the app's own audio, and the row
            // follows when the store works. Another caller's file keeps its row.
            KeepUnsaved(new(transcript, ownsAudio ? UnsavedRowKind.Delete : UnsavedRowKind.Update));
            safeToDeleteOwnedAudio = ownsAudio;
        }
        if (safeToDeleteOwnedAudio)
            await DeleteReleasedAudioAsync(ReleaseTrimmedAudio(transcript)).ConfigureAwait(false);

        return CompleteCancelled(
            operation,
            audioPath,
            ownsAudio && safeToDeleteOwnedAudio);
    }

    /// <summary>
    /// A cancelled file stays in History with the app's copy, so it can be retried, as on macOS. A
    /// cancelled dictation is dropped.
    /// </summary>
    private async Task<PortableTranscriptionResult> CompleteCancelledImportAsync(
        Transcript transcript, CancellationTokenSource operation, string audioPath)
    {
        transcript.Status = TranscriptStatus.Failed;
        transcript.FailedReason = "Transcription cancelled";
        transcript.Text = transcript.FailedReason;
        var rowIsGone = false;
        try
        {
            rowIsGone = !await _history.UpdateAsync(transcript, CancellationToken.None).ConfigureAwait(false);
            if (rowIsGone) await DeleteReleasedAudioAsync(ReleaseTrimmedAudio(transcript)).ConfigureAwait(false);
        }
        catch (Exception) { KeepUnsaved(new(transcript, UnsavedRowKind.Update)); }
        return CompleteCancelled(operation, audioPath, ownsAudio: rowIsGone);
    }

    private async Task<PortableTranscriptionResult> CompleteRetryCancelledAsync(
        Transcript transcript,
        RetryCancellationSnapshot snapshot,
        CancellationTokenSource operation)
    {
        snapshot.Restore(transcript);
        transcript.Status = TranscriptStatus.Failed;
        var trimmed = ReleaseTrimmedAudio(transcript);
        try
        {
            _ = await _history.UpdateAsync(transcript, CancellationToken.None).ConfigureAwait(false);
            await DeleteReleasedAudioAsync(trimmed).ConfigureAwait(false);
        }
        catch (Exception)
        {
            transcript.TrimmedAudioFilePath ??= trimmed;
            KeepUnsaved(new(transcript, UnsavedRowKind.Update));
        }
        return CompleteCancelled(operation);
    }

    /// <summary>False when the store refused this too.</summary>
    private async Task<bool> MarkCancellationCleanupFailedAsync(Transcript transcript)
    {
        transcript.Status = TranscriptStatus.Failed;
        transcript.FailedReason = "Cancellation cleanup did not finish";
        transcript.Text = transcript.FailedReason;
        try { await _history.UpdateAsync(transcript, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception) { return false; }
        return true;
    }

    private enum UnsavedRowKind
    {
        /// <summary>A recording that has no row yet.</summary>
        Add,
        /// <summary>The end of a job, whose row still says Processing.</summary>
        Update,
        /// <summary>A cancelled job, whose row still says Processing and whose audio is gone.</summary>
        Delete,
    }

    private sealed record UnsavedRow(Transcript Transcript, UnsavedRowKind Kind);

    /// <summary>
    /// Whether the end of an earlier job still has to be saved to History, because the disk was full or
    /// the database refused the write.
    /// </summary>
    public bool HasUnsavedRows
    {
        get { lock (_sync) return _unsavedRows.Count > 0 || _fileLane is { HasUnsavedRows: true }; }
    }

    /// <summary>
    /// Saves what the store refused earlier. The workflow calls it after each save that works, and
    /// History before it loads. It never throws, and what is refused again waits for the next call. A
    /// quit before that loses nothing: the next start recovers a recording without a row
    /// (<see cref="CrashAudioRecoveryService"/>) and fails a row left at Processing.
    /// </summary>
    public async Task SaveUnsavedRowsAsync()
    {
        if (_fileLane is { } fileLane) await fileLane.SaveUnsavedRowsAsync().ConfigureAwait(false);
        if (!HasUnsavedRows) return;
        await _savingUnsavedRows.WaitAsync().ConfigureAwait(false);
        try
        {
            while (true)
            {
                UnsavedRow next;
                lock (_sync)
                {
                    if (_unsavedRows.Count == 0) return;
                    next = _unsavedRows[0];
                }
                if (!await TrySaveUnsavedRowAsync(next).ConfigureAwait(false)) return;
                lock (_sync) _unsavedRows.Remove(next);
            }
        }
        // The store still refuses.
        catch (Exception) { }
        finally { _savingUnsavedRows.Release(); }
    }

    /// <summary>True when nothing is left to do for this row; false, or an exception, to try again later.</summary>
    private async Task<bool> TrySaveUnsavedRowAsync(UnsavedRow unsaved)
    {
        var (transcript, kind) = unsaved;
        if (await _history.GetAsync(transcript.Id, CancellationToken.None).ConfigureAwait(false) is { } saved)
        {
            // Any other status was written after this job, and only a failed row can be retried.
            if (saved.Status != TranscriptStatus.Processing) return true;
            _ = kind == UnsavedRowKind.Delete
                ? await _history.DeleteAsync(transcript.Id, CancellationToken.None).ConfigureAwait(false)
                : await _history.UpdateAsync(transcript, CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        if (kind != UnsavedRowKind.Add || !File.Exists(transcript.AudioFilePath)) return true;
        // A recording whose header could not be written plays and transcribes only once it is repaired.
        if (CanonicalPcmWave.InspectAndRepair(transcript.AudioFilePath, repair: true).Error?.Code == CanonicalPcmWave.ReadFailedCode)
            return false;
        await _history.AddAsync(transcript, CancellationToken.None).ConfigureAwait(false);
        return true;
    }

    private void KeepUnsaved(UnsavedRow row)
    {
        lock (_sync) _unsavedRows.Add(row);
    }

    private void KeepUnsavedRecording(Transcript transcript)
    {
        transcript.Status = TranscriptStatus.Failed;
        transcript.Text = "Recovered recording — retry transcription when ready";
        transcript.FailedReason ??= "History could not be saved when this recording ended.";
        KeepUnsaved(new(transcript, UnsavedRowKind.Add));
    }

    private Transcript NewTranscript(string audioPath, TimeSpan duration, TranscriptionWorkflowRequest request)
    {
        var transcript = new Transcript
        {
            Status = TranscriptStatus.Processing,
            Duration = duration.TotalSeconds,
            Date = DateTime.UtcNow,
            AudioFilePath = audioPath,
            TranscriptionProvider = _transcriber.Capability.DisplayName,
            Mode = request.SelectedMode?.Name ?? request.ModeName,
            ModeId = request.SelectedMode?.Id ?? request.ModeId,
        };
        TranscriptionLabels.Stamp(transcript, ModelLabelFor(request.SelectedMode));
        return transcript;
    }

    private bool HasRecordedAudio()
    {
        lock (_sync) if (_cancelRequested) return false;
        return _recorder.RecordingPath is { } path && File.Exists(path)
            && CanonicalPcmWave.InspectAndRepair(path, repair: true).IsSuccess;
    }

    /// <summary>
    /// A capture that broke off, as when the disk fills, still holds what was said before that. It goes
    /// to History as a failed row to retry, unless it was cancelled or holds no audio.
    /// </summary>
    private async Task<PortableTranscriptionResult> CompleteStopFailureAsync(
        PlatformError error, TimeSpan duration, TranscriptionWorkflowRequest request, CancellationTokenSource operation)
    {
        var path = _recorder.RecordingPath;
        bool cancelled;
        lock (_sync) cancelled = _cancelRequested || operation.IsCancellationRequested;
        if (cancelled) return CompleteCancelled(operation, path, ownsAudio: true);

        if (path is null || !File.Exists(path)
            || CanonicalPcmWave.InspectAndRepair(path, repair: true) is { IsFailure: true } inspected
                && inspected.Error!.Code != CanonicalPcmWave.ReadFailedCode)
            return CompleteFailure(error.Code, error.Message, PortableTranscriptionErrorCode.TranscriptionFailed, operation);

        var transcript = NewTranscript(path, duration, request);
        transcript.Status = TranscriptStatus.Failed;
        transcript.FailedReason = error.Message;
        transcript.Text = $"Transcription failed: {error.Message}";
        var kept = "What was recorded before that was kept: open History to retry it.";
        try { await _history.AddAsync(transcript, operation.Token).ConfigureAwait(false); }
        catch (Exception) when (operation.IsCancellationRequested)
        {
            return CompleteCancelled(operation, path, ownsAudio: true);
        }
        catch (Exception)
        {
            KeepUnsavedRecording(transcript);
            kept = "What was recorded before that was kept: free up disk space, then open History to retry it.";
        }
        return CompleteFailure(
            error.Code, $"{error.Message} {kept}", PortableTranscriptionErrorCode.TranscriptionFailed, operation);
    }

    private async Task<PortableTranscriptionResult> CompleteUnreadableAsync(
        string audioPath, TimeSpan duration, TranscriptionWorkflowRequest request, CancellationTokenSource operation)
    {
        const string message = "Audio file could not be read after recording.";
        var transcript = NewTranscript(audioPath, duration, request);
        transcript.Status = TranscriptStatus.Failed;
        transcript.FailedReason = message;
        transcript.Text = $"Transcription failed: {message}";
        var saved = true;
        try { await _history.AddAsync(transcript, operation.Token).ConfigureAwait(false); }
        catch (Exception) when (operation.IsCancellationRequested) { return CompleteCancelled(operation, audioPath, ownsAudio: true); }
        catch (Exception)
        {
            KeepUnsavedRecording(transcript);
            saved = false;
        }
        return CompleteFailure(RecordingUnreadableErrorCode, message, PortableTranscriptionErrorCode.TranscriptionFailed, operation)
            with { FailedTranscriptId = saved ? transcript.Id : null };
    }

    private static string BuildCompletionMessage(TextInjectionOutcome? outcome) => outcome switch
    {
        TextInjectionOutcome.Pasted => "Transcription pasted and saved to history",
        TextInjectionOutcome.CopiedToClipboard => "Transcription copied to clipboard and saved to history",
        TextInjectionOutcome.SecureFieldSkipped => "Transcription saved; secure field was not modified",
        TextInjectionOutcome.Failed => "Transcription saved, but text injection failed",
        _ => "Transcription saved to history",
    };

    private PortableTranscriptionResult CompleteFailure(
        string code,
        string message,
        PortableTranscriptionErrorCode resultCode,
        CancellationTokenSource operation,
        string? audioPath = null,
        bool ownsAudio = false)
    {
        if (ownsAudio && audioPath is not null) DeleteRecording(audioPath);
        PortableTranscriptionResult result;
        lock (_sync)
        {
            FinishOperationLocked(operation);
            result = FailLocked(code, message, resultCode);
        }
        RaiseChanged();
        return result;
    }

    private PortableTranscriptionResult CompleteCancelled(
        CancellationTokenSource operation,
        string? audioPath = null,
        bool ownsAudio = false)
    {
        if (ownsAudio && audioPath is not null) DeleteRecording(audioPath);
        lock (_sync)
        {
            FinishOperationLocked(operation);
            SetStateLocked(TranscriptionWorkflowState.Cancelled, "Transcription cancelled", "workflow.cancelled");
        }
        RaiseChanged();
        return PortableTranscriptionResult.Failed(PortableTranscriptionErrorCode.Cancelled, "Transcription was cancelled.");
    }

    private void FinishOperationLocked(CancellationTokenSource operation)
    {
        if (ReferenceEquals(_activeOperation, operation)) _activeOperation = null;
        operation.Dispose();
    }

    private PortableTranscriptionResult FailAndNotify(string code, string message, PortableTranscriptionErrorCode resultCode)
    {
        PortableTranscriptionResult result;
        lock (_sync) result = FailLocked(code, message, resultCode);
        RaiseChanged();
        return result;
    }

    private PortableTranscriptionResult FailLocked(string code, string message, PortableTranscriptionErrorCode resultCode)
    {
        SetStateLocked(TranscriptionWorkflowState.Failed, message, code);
        return FailedResult(code, message, resultCode);
    }

    private PortableTranscriptionResult BusyLocked() => FailedResult(
        BusyErrorCode, "A recording or transcription is already active.", PortableTranscriptionErrorCode.InvalidRequest);

    private PortableTranscriptionResult FailedResult(string code, string message, PortableTranscriptionErrorCode resultCode) =>
        PortableTranscriptionResult.Failed(resultCode, message, _transcriber.Capability.DisplayName) with
        {
            WorkflowErrorCode = code,
        };

    /// <summary>Another job kept this one out: nothing was started and no error is shown.</summary>
    internal static bool IsBusyRefusal(PortableTranscriptionResult? result) => result?.WorkflowErrorCode == BusyErrorCode;

    private void SetStateLocked(TranscriptionWorkflowState state, string message, string? errorCode)
    {
        if (state != TranscriptionWorkflowState.Transcribing) _transcribingFile = false;
        _state = state;
        _message = message;
        _errorCode = errorCode;
    }

    private static bool IsActiveState(TranscriptionWorkflowState state) => state is
        TranscriptionWorkflowState.Recording or TranscriptionWorkflowState.Stopping
        or TranscriptionWorkflowState.Transcribing or TranscriptionWorkflowState.Retrying;

    private static bool TryResolveRetryAudio(string? path, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            fullPath = Path.GetFullPath(path);
            var info = new FileInfo(fullPath);
            return info.Exists && !info.Attributes.HasFlag(FileAttributes.ReparsePoint);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException
            or IOException or UnauthorizedAccessException)
        {
            fullPath = string.Empty;
            return false;
        }
    }

    private sealed record RetryCancellationSnapshot(
        string Text,
        string? TranscribedText,
        string? PostProcessedText,
        string? WordTimestampsJson,
        string? FailedReason,
        string? TranscriptionProvider,
        string? PostProcessingProvider,
        string? Mode,
        Guid? ModeId)
    {
        public static RetryCancellationSnapshot Capture(Transcript transcript) => new(
            transcript.Text,
            transcript.TranscribedText,
            transcript.PostProcessedText,
            transcript.WordTimestampsJson,
            transcript.FailedReason,
            transcript.TranscriptionProvider,
            transcript.PostProcessingProvider,
            transcript.Mode,
            transcript.ModeId);

        public void Restore(Transcript transcript)
        {
            transcript.Text = Text;
            transcript.TranscribedText = TranscribedText;
            transcript.PostProcessedText = PostProcessedText;
            transcript.WordTimestampsJson = WordTimestampsJson;
            transcript.FailedReason = FailedReason;
            transcript.TranscriptionProvider = TranscriptionProvider;
            transcript.PostProcessingProvider = PostProcessingProvider;
            transcript.Mode = Mode;
            transcript.ModeId = ModeId;
        }
    }

    private string BuildAvailabilityMessage()
    {
        var capability = _transcriber.Capability;
        if (!capability.IsAvailable) return capability.UnavailableReason ?? "Transcription backend unavailable";
        return _audioDevices.Count == 0 ? "No audio input device found" : $"{capability.DisplayName} ready";
    }

    private void OnDevicesChanged(object? sender, EventArgs e) => RefreshDevices();

    private void RaiseChanged()
    {
        var handlers = Changed;
        if (handlers is null) return;
        foreach (EventHandler handler in handlers.GetInvocationList())
        {
            try { handler(this, EventArgs.Empty); }
            catch (Exception) { }
        }
    }

    private static void DeleteRecording(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
