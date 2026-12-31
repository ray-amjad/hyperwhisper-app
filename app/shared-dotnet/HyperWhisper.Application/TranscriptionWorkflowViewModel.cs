using System.Collections.ObjectModel;
using HyperWhisper.FileTranscription;
using System.Windows.Input;
using HyperWhisper.PortableApplication.Persistence;
using HyperWhisper.PortableApplication.Transcription;
using HyperWhisper.Data.Entities;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.AudioNormalization;
using HyperWhisper.SharedCore;

namespace HyperWhisper.PortableApplication.ViewModels;

public sealed class TranscriptionSavedEventArgs(Guid transcriptId) : EventArgs
{
    public Guid TranscriptId { get; } = transcriptId;
}

/// <summary>
/// A file that could not be imported, for the host to word. <paramref name="Path"/> is the user's own
/// file, not the app's copy. <paramref name="Converted"/> means the app's converted copy was rejected:
/// the code and the default message are then about that copy, and no fact describes the user's file.
/// </summary>
public sealed record FileInputFailure(
    string Code, string Path, Mode? Mode, FileTranscriptionFailureFacts? Facts, bool Converted = false);

/// <summary>What the user reads for a <see cref="FileInputFailure"/>. A null message keeps the default one.</summary>
public sealed record FileInputFailureText(string Title, string? Message);

public sealed class TranscriptionWorkflowViewModel : ViewModelBase, IDisposable
{
    private readonly TranscriptionWorkflow _workflow;
    // Where files are transcribed. The same workflow, or a lane of its own beside the dictation.
    private readonly TranscriptionWorkflow _files;
    // Asks before a second file replaces the first. Without it a second file is refused.
    private readonly FileJobGate? _fileJobs;
    private bool HasFileLane => !ReferenceEquals(_files, _workflow);
    private readonly Func<TranscriptionWorkflowRequest> _requestFactory;
    private readonly DurableAudioImportService? _audioImport;
    private readonly PortableFileTranscriptionPreflight? _filePreflight;
    private readonly Func<FileInputFailure, FileInputFailureText?>? _describeFileFailure;
    private readonly SynchronizationContext? _synchronizationContext = SynchronizationContext.Current;
    private AudioInputDevice? _selectedAudioDevice;
    private string _filePath = string.Empty;
    private string _state = "Idle";
    private string _message = "Preparing audio…";
    private string? _errorCode;
    private bool _canStartRecording;
    private bool _canStop;
    private bool _canCancel;
    private bool _canTranscribeFile;
    private bool _isImporting;
    private bool _applyingSnapshot;
    private bool _isImportWaiting;
    private double _importProgress;
    private CancellationTokenSource? _importCancellation;
    // The converted copy while this view model, not the workflow, must delete it.
    private string? _importedCopy;
    private long _completedCount;
    private long _completedFileCount;
    private bool _isImportTranscribing;
    private string _importMessage = string.Empty;
    // With a file lane: what each lane said last, and whether the file lane said something later.
    private (string, string, string?) _dictationSaid;
    private (string, string, string?) _fileSaid;
    private bool _fileSpokeLast;
    // A file failed during a dictation, which owns the screen. It is shown when the dictation ends.
    private (string Code, string Message, string? Title)? _heldFileFailure;
    private bool _disposed;

    public TranscriptionWorkflowViewModel(
        TranscriptionWorkflow workflow,
        Func<TranscriptionWorkflowRequest> requestFactory,
        DurableAudioImportService? audioImport = null,
        PortableFileTranscriptionPreflight? filePreflight = null,
        Func<FileInputFailure, FileInputFailureText?>? describeFileFailure = null,
        TranscriptionWorkflow? fileLane = null,
        FileJobGate? fileJobs = null)
    {
        _workflow = workflow ?? throw new ArgumentNullException(nameof(workflow));
        _files = fileLane ?? workflow;
        _fileJobs = fileJobs;
        _requestFactory = requestFactory ?? throw new ArgumentNullException(nameof(requestFactory));
        _audioImport = audioImport;
        _filePreflight = filePreflight;
        _describeFileFailure = describeFileFailure;
        StartCommand = new AsyncCommand(_ => StartAsync(), _ => CanStartRecording);
        StopCommand = new AsyncCommand(_ => StopAsync(), _ => CanStop);
        CancelCommand = new AsyncCommand(_ => CancelAsync(), _ => CanCancel);
        CancelFileCommand = new AsyncCommand(_ => CancelFileAsync(), _ => IsFileJobRunning);
        // A command is off until its task ends, and the gate wants the second press.
        TranscribeFileCommand = new AsyncCommand(_ =>
        {
            var transcription = TranscribeFileAsync();
            return _fileJobs is null ? transcription : Task.CompletedTask;
        }, _ => CanTranscribeFile);
        RefreshDevicesCommand = new AsyncCommand(_ => { RefreshDevices(); return Task.CompletedTask; });
        _workflow.Changed += OnWorkflowChanged;
        if (HasFileLane) _files.Changed += OnWorkflowChanged;
        ApplySnapshot(_workflow.Snapshot);
    }

    public ObservableCollection<AudioInputDevice> AudioDevices { get; } = new();

    /// <summary>
    /// Whether the input service offers at least one microphone.
    /// </summary>
    /// <remarks>
    /// Warning: never bind a view to <see cref="AudioDevices"/> through a value converter.
    ///
    /// <see cref="AudioDevices"/> is a get-only property over one collection instance that is
    /// refilled in place, so it never raises <c>PropertyChanged</c>. A converter binding reads it
    /// exactly once, at bind time, when the list is still empty — and never again. A list binding
    /// is fine, because that subscribes to <c>CollectionChanged</c>.
    ///
    /// The Linux head hid its whole "Audio input" row behind such a converter binding. Every
    /// microphone was enumerated and the row stayed hidden for the life of the process, so the app
    /// offered no microphone at all and "Refresh devices" could not recover it (issue #626). This
    /// property is the binding target instead, and <see cref="ApplySnapshot"/> notifies it.
    /// </remarks>
    public bool HasAudioDevices => AudioDevices.Count > 0;

    /// <summary>
    /// Raised once after <see cref="AudioDevices"/> has been refilled, on the UI context.
    /// </summary>
    /// <remarks>
    /// A view that copies the device list — the Linux onboarding step does, because it owns its own
    /// picker — needs one signal per refill. <c>CollectionChanged</c> is not that signal: the refill
    /// clears the collection first, so a copy driven by it sees an empty list and then one partial
    /// list per device.
    /// </remarks>
    public event EventHandler? DevicesChanged;

    /// <summary>
    /// The microphone the next recording will use.
    /// </summary>
    /// <remarks>
    /// Warning: a null written here is discarded while <see cref="AudioDevices"/> is not empty.
    ///
    /// A picker bound two-way to this property writes null when the view that holds it is torn
    /// down — on the Linux head, every time the user leaves the Home page. The user chose nothing,
    /// but the null reached the workflow, so the next recording refused with "No audio input device
    /// is available." until the microphone was picked again by hand. The picker cannot offer "no
    /// microphone" while it has entries, so a null from it is never a choice.
    ///
    /// The picker writes null a second way, and the guard above cannot see it: a refill clears the
    /// collection first, so the list IS empty at that instant. <see cref="ApplySnapshot"/> raises
    /// <c>_applyingSnapshot</c> for exactly that window.
    ///
    /// A genuinely empty device list still clears the selection: <see cref="ApplySnapshot"/>
    /// assigns the backing field, not this property.
    /// </remarks>
    public AudioInputDevice? SelectedAudioDevice
    {
        get => _selectedAudioDevice;
        set
        {
            if (_applyingSnapshot) return;
            if (value is null && AudioDevices.Count > 0) return;
            if (!Set(ref _selectedAudioDevice, value)) return;
            _workflow.SelectDevice(value?.Id);
        }
    }
    public string FilePath { get => _filePath; set => Set(ref _filePath, value); }
    public string State { get => _state; private set => Set(ref _state, value); }
    public string Message { get => _message; private set { if (Set(ref _message, value)) Notify(nameof(ShowErrorCode)); } }

    /// <summary>A heading for <see cref="Message"/>, only on a file failure the host worded. It is set
    /// before the code and the message, so a listener on either reads the matching one.</summary>
    public string? ErrorTitle { get; private set; }

    public string? ErrorCode
    {
        get => _errorCode;
        private set { if (Set(ref _errorCode, value)) { Notify(nameof(HasError)); Notify(nameof(ShowErrorCode)); } }
    }
    public bool HasError => ErrorCode != null;

    /// <summary>
    /// An error CODE is an internal identifier: `workflow.no_audio_device` beside "No audio input
    /// device is available." adds nothing for the user and reads as a crash. Show it only when
    /// there is no human message to show instead, so a failure is never silent. It is always in
    /// the diagnostic log either way.
    /// </summary>
    public bool ShowErrorCode => HasError && string.IsNullOrWhiteSpace(Message);
    public bool CanStartRecording { get => _canStartRecording; private set => Set(ref _canStartRecording, value); }
    public bool CanStop { get => _canStop; private set => Set(ref _canStop, value); }
    public bool CanCancel { get => _canCancel; private set => Set(ref _canCancel, value); }
    public bool CanTranscribeFile { get => _canTranscribeFile; private set => Set(ref _canTranscribeFile, value); }
    /// <summary>
    /// A file is prepared or, with a file lane, transcribed: true until its transcription has ended.
    /// </summary>
    public bool IsImporting { get => _isImporting; private set { if (Set(ref _isImporting, value)) Notify(nameof(IsFileJobRunning)); } }
    /// <summary>With a file lane: the file is ready and its transcription runs. It reports no progress.</summary>
    public bool IsImportTranscribing { get => _isImportTranscribing; private set => Set(ref _isImportTranscribing, value); }
    /// <summary>The name of the file <see cref="IsImporting"/> is about.</summary>
    public string ImportFileName { get; private set; } = string.Empty;
    /// <summary>A file or a History retry runs, also beside a dictation.</summary>
    public bool IsFileJobRunning => IsImporting || (HasFileLane && _files.Snapshot.CanCancel);
    /// <summary>
    /// The import has its audio ready and waits for a running recording, transcription or retry to
    /// end. <see cref="IsImporting"/> stays true, and <see cref="Message"/> says so.
    /// </summary>
    public bool IsImportWaiting { get => _isImportWaiting; private set => Set(ref _isImportWaiting, value); }
    public double ImportProgress { get => _importProgress; private set => Set(ref _importProgress, value); }
    public ICommand StartCommand { get; }
    public ICommand StopCommand { get; }
    public ICommand CancelCommand { get; }
    /// <summary>Cancels the file and leaves a dictation beside it alone.</summary>
    public ICommand CancelFileCommand { get; }
    public ICommand TranscribeFileCommand { get; }
    public ICommand RefreshDevicesCommand { get; }
    /// <summary>Raised once for each transcription the workflow completes, during an import too.</summary>
    public event EventHandler<TranscriptionSavedEventArgs>? TranscriptionSaved;

    public void RefreshDevices() => _workflow.RefreshDevices();
    public Task StartAsync(CancellationToken cancellationToken = default) => _workflow.StartRecordingAsync(cancellationToken);
    public Task StopAsync(CancellationToken cancellationToken = default) => _workflow.StopAndTranscribeAsync(_requestFactory(), cancellationToken);
    public Task CancelAsync() =>
        HasFileLane && _workflow.Snapshot.CanCancel ? _workflow.CancelAsync() : CancelFileAsync();

    public Task CancelFileAsync()
    {
        if (_importCancellation is { } import)
        {
            import.Cancel();
            return Task.CompletedTask;
        }
        return _files.CancelAsync();
    }
    /// <summary>A file the user picked here is transcribed and in History. Not raised for an opened file.</summary>
    public event EventHandler? FileTranscribed;
    /// <summary>
    /// The last file is transcribed and in History. <see cref="State"/> can tell of a dictation instead.
    /// </summary>
    public bool LastFileTranscribed { get; private set; }
    private enum OpenedFileStage { None, Importing, Transcribing }
    private volatile OpenedFileStage _openedFile;

    /// <summary>
    /// The file <see cref="TranscribeOpenedFileAsync"/> runs still needs work, so ending the app now
    /// loses it. False as soon as it is transcribed, has failed or was cancelled, although the call may
    /// take longer to return. Read it on the UI thread.
    /// </summary>
    public bool IsOpenedFileUnfinished => _openedFile switch
    {
        // The import is over, without an error to show: another job kept the file out.
        OpenedFileStage.Importing when _importCancellation is null => !HasError,
        OpenedFileStage.Importing => !_importCancellation.IsCancellationRequested,
        // The state changes before the stage does.
        OpenedFileStage.Transcribing => _files.Snapshot.State == TranscriptionWorkflowState.Transcribing,
        _ => false,
    };

    /// <summary>
    /// <see cref="TranscribeFileAsync"/> for a file the app was asked to open: the path the user has
    /// in the file box stays. False: another job got in first and the file was not taken.
    /// </summary>
    public async Task<bool> TranscribeOpenedFileAsync(string path, CancellationToken cancellationToken = default)
    {
        void OnChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            // The conversion is over and the workflow gets the file now.
            if (e.PropertyName is not (nameof(IsImporting) or nameof(IsImportTranscribing))) return;
            OnJobChanged(sender, e);
        }
        // Raised on any thread, by a cancel too, before the job has unwound. A dictation can run beside
        // the import, so only what follows the import is this file's.
        void OnJobChanged(object? sender, EventArgs e)
        {
            if (IsImporting && !IsImportTranscribing) return;
            var transcribing = _files.Snapshot.State == TranscriptionWorkflowState.Transcribing;
            if (_openedFile == OpenedFileStage.Importing && transcribing) _openedFile = OpenedFileStage.Transcribing;
            else if (_openedFile == OpenedFileStage.Transcribing && !transcribing) _openedFile = OpenedFileStage.None;
        }
        // It waits its turn rather than ask: the user did not start it here.
        var ticket = _fileJobs?.TryBegin();
        if (_fileJobs is not null && ticket is null) return false;
        PropertyChanged += OnChanged;
        _files.Changed += OnJobChanged;
        _openedFile = OpenedFileStage.Importing;
        var taken = true;
        try
        {
            // An import waits for a job that got in first. Without one, that job makes the workflow refuse
            // the file, and that is reported nowhere else.
            taken = !TranscriptionWorkflow.IsBusyRefusal(await RunFileJobAsync(ticket, path, cancellationToken));
        }
        finally
        {
            PropertyChanged -= OnChanged;
            _files.Changed -= OnJobChanged;
            if (taken) _openedFile = OpenedFileStage.None;
        }
        return taken;
    }
    /// <param name="request">The mode to use, when it is not the one in use.</param>
    public async Task TranscribeFileAsync(CancellationToken cancellationToken = default, TranscriptionWorkflowRequest? request = null)
    {
        // The box can name another file while the user is asked.
        var path = FilePath;
        var ticket = _fileJobs is null ? null : await _fileJobs.BeginAsync();
        if (_fileJobs is not null && ticket is null) return;
        var result = await RunFileJobAsync(ticket, path, cancellationToken, request);
        // Busy is the one refusal the workflow's state does not carry.
        if (TranscriptionWorkflow.IsBusyRefusal(result))
            ReportInputFailure(TranscriptionWorkflow.BusyErrorCode, result!.Failure!.Message);
        if (LastFileTranscribed) FileTranscribed?.Invoke(this, EventArgs.Empty);
    }

    private async Task<PortableTranscriptionResult?> RunFileJobAsync(
        FileJobTicket? ticket, string path, CancellationToken cancellationToken, TranscriptionWorkflowRequest? request = null)
    {
        LastFileTranscribed = false;
        PortableTranscriptionResult? result;
        if (ticket is null) result = await ImportAndTranscribeAsync(path, request, cancellationToken);
        else
        {
            using var job = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, ticket.Token);
            try { result = await ImportAndTranscribeAsync(path, request, job.Token); }
            finally { _fileJobs!.End(ticket); }
        }
        // A row that could not be saved is not in History, and the state says so.
        LastFileTranscribed = result is { IsSuccess: true } && _files.Snapshot.ErrorCode is null;
        return result;
    }

    /// <returns>Null when the import ended before the workflow got the file.</returns>
    private async Task<PortableTranscriptionResult?> ImportAndTranscribeAsync(
        string path, TranscriptionWorkflowRequest? chosen, CancellationToken cancellationToken)
    {
        if (_importCancellation is not null)
        {
            ReportInputFailure("audio_import.in_progress", "Another audio import is already running.");
            return null;
        }
        var request = (chosen ?? _requestFactory()).Snapshot();
        if (_audioImport is not null)
        {
            using var import = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _importCancellation = import;
            BeginImport(path);
            PlatformResult<string>? imported = null;
            Task<PortableTranscriptionResult>? transcription = null;
            FileTranscriptionFailureFacts? facts = null;
            var convertedRejected = false;
            var cancelled = false;
            try
            {
                var progress = new Progress<AudioNormalizationProgress>(value =>
                {
                    if (!IsImporting || IsImportWaiting) return;
                    ImportProgress = value.Fraction;
                    ShowImportMessage(value.Phase == "staging"
                        ? $"Preparing audio… {value.Fraction:P0}"
                        : $"Converting audio… {value.Fraction:P0}");
                });
                FileTranscriptionPreflightResult? preflight = null;
                if (_filePreflight is not null)
                {
                    var target = CreateFileTarget(request.SelectedMode);
                    if (target is null)
                    {
                        imported = PlatformResult<string>.Failure(
                            "file_preflight.request_invalid", "Choose a valid transcription mode.");
                    }
                    else
                    {
                        preflight = await _filePreflight.ValidateAsync(path, target, import.Token);
                        if (!preflight.IsSuccess)
                        {
                            imported = PlatformResult<string>.Failure(
                                preflight.Failure!.Code, preflight.Failure.Message);
                            facts = preflight.Failure.Facts;
                        }
                    }
                }
                if (imported is null)
                {
                    var cloud = string.Equals(
                        request.SelectedMode?.ProviderType, "cloud", StringComparison.OrdinalIgnoreCase);
                    var compresses = cloud && (preflight?.RequiresUploadConversion
                        ?? SupportedAudioFiles.IsConvertedForUpload(path));
                    var copiesOriginal = cloud && !compresses && preflight?.RequiresNormalization != true;
                    facts = new(MaximumBytes: copiesOriginal
                        ? preflight?.Constraints?.MaximumBytes : _audioImport.MaximumBytes);
                    imported = compresses
                        ? await _audioImport.ImportForUploadAsync(path, progress, import.Token)
                        : copiesOriginal
                        ? await _audioImport.ImportOriginalAsync(
                            path, preflight?.Constraints?.MaximumBytes ?? long.MaxValue, progress, import.Token)
                        : await _audioImport.ImportAsync(path, progress, import.Token);
                    _importedCopy = imported.Value;
                }
                if (imported?.IsSuccess == true && (preflight?.RequiresNormalization == true
                        || preflight?.RequiresUploadConversion == true)
                    && _filePreflight is not null)
                {
                    var target = CreateFileTarget(request.SelectedMode);
                    var normalizedPath = imported.Value!;
                    var normalized = target is null ? null
                        : await _filePreflight.ValidateAsync(normalizedPath, target, import.Token);
                    if (normalized?.IsSuccess != true || normalized.RequiresNormalization)
                    {
                        DeleteImportedCopy();
                        imported = PlatformResult<string>.Failure(
                            normalized?.Failure?.Code ?? "audio_normalization.invalid_output",
                            ConvertedCopyMessage(normalized?.Failure));
                        // Its size is the converted copy's: a 4 MB MP3 can become a 33 MB WAV. Conversion keeps
                        // the length, so a duration over the limit is still true of the user's own file.
                        convertedRejected = normalized?.Failure?.Error != FileTranscriptionPreflightError.DurationTooLong;
                        facts = convertedRejected ? null : normalized!.Failure!.Facts;
                    }
                }
                // FilePath keeps the user's own file. The imported copy is the workflow's to delete
                // on failure, so writing its path here made a retry fail with "no longer exists"
                // (issue #2911).
                if (imported is { IsSuccess: true })
                    transcription = await StartWhenWorkflowIsFreeAsync(
                        imported.Value!, request, import.Token, HasFileLane ? import.Token : cancellationToken);
                if (transcription is not null && HasFileLane)
                {
                    // Cancel and the progress window stay with the file until its text is there.
                    IsImportTranscribing = true;
                    ApplySnapshot(_workflow.Snapshot);
                    return await transcription;
                }
            }
            catch (OperationCanceledException) when (import.IsCancellationRequested)
            {
                cancelled = true;
            }
            finally
            {
                if (ReferenceEquals(_importCancellation, import)) _importCancellation = null;
                EndImport();
            }
            if (cancelled)
            {
                DeleteImportedCopy();
                ReportInputFailure("audio_import.cancelled", "Audio import cancelled.");
                return null;
            }
            if (imported is { IsFailure: true })
            {
                ReportFileFailure(imported.Error!, new(
                    imported.Error!.Code, path, request.SelectedMode, facts, convertedRejected));
                return null;
            }
            // Every end from here on is the workflow's own state, which this view model shows.
            return transcription is null ? null : await transcription;
        }
        return await _files.TranscribeFileAsync(path, request, cancellationToken);
    }

    /// <summary>
    /// Hands the converted copy to the workflow and returns the running transcription. While another
    /// job runs it waits, however often one gets in first: giving up here would lose the import.
    /// </summary>
    private async Task<Task<PortableTranscriptionResult>> StartWhenWorkflowIsFreeAsync(
        string importedPath,
        TranscriptionWorkflowRequest request,
        CancellationToken importToken,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            importToken.ThrowIfCancellationRequested();
            var transcription = _files.TranscribeOwnedFileAsync(importedPath, request, cancellationToken);
            // The workflow refuses before its first await, so a refusal is already complete here.
            if (!transcription.IsCompletedSuccessfully
                || transcription.Result.WorkflowErrorCode != TranscriptionWorkflow.BusyErrorCode)
            {
                _importedCopy = null;
                return transcription;
            }
            ShowImportMessage("Waiting for the current transcription…");
            IsImportWaiting = true;
            try { await _files.WaitUntilFreeAsync(importToken); }
            finally { IsImportWaiting = false; }
        }
    }

    private void DeleteImportedCopy()
    {
        if (_importedCopy is not { } path) return;
        _importedCopy = null;
        try { File.Delete(path); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// The preflight's sentences are about "the selected audio file". When it rejects the converted copy,
    /// the size and the state it saw are that copy's, so those say so. The others hold for both.
    /// </summary>
    private static string ConvertedCopyMessage(FileTranscriptionPreflightFailure? failure) => failure?.Error switch
    {
        FileTranscriptionPreflightError.FileTooLarge =>
            "The converted audio exceeds the selected provider's upload limit.",
        null or FileTranscriptionPreflightError.FileNotFound or FileTranscriptionPreflightError.FileUnreadable
            or FileTranscriptionPreflightError.FileEmpty or FileTranscriptionPreflightError.FormatUnsupported
            or FileTranscriptionPreflightError.DurationInvalid => "The normalized audio file was invalid.",
        _ => failure.Message,
    };

    private static FileTranscriptionTarget? CreateFileTarget(Mode? mode)
    {
        if (mode is null) return null;
        if (!string.Equals(mode.ProviderType, "cloud", StringComparison.OrdinalIgnoreCase))
        {
            var parakeet = string.Equals(mode.LocalEngine, "parakeet", StringComparison.OrdinalIgnoreCase);
            return new(
                FileTranscriptionRoute.Local,
                parakeet ? mode.LocalParakeetModel ?? mode.Model ?? string.Empty : mode.ModelType ?? mode.Model ?? string.Empty,
                parakeet ? LocalTranscriptionEngine.Parakeet : LocalTranscriptionEngine.Whisper);
        }
        if (!TryMapCloudProvider(SharedCoreBridge.EffectiveModeCloudProvider(mode.CloudProvider), out var provider)) return null;
        return new(
            FileTranscriptionRoute.Cloud,
            mode.CloudTranscriptionModel ?? string.Empty,
            CloudProvider: provider,
            CloudCatalogTier: provider == CloudTranscriptionProvider.HyperWhisperCloud
                ? mode.CloudAccuracyTier : null);
    }

    private static bool TryMapCloudProvider(string? value, out CloudTranscriptionProvider provider)
    {
        provider = value?.Trim().ToLowerInvariant() switch
        {
            "openai" => CloudTranscriptionProvider.OpenAi,
            "groq" => CloudTranscriptionProvider.Groq,
            "elevenlabs" => CloudTranscriptionProvider.ElevenLabs,
            "mistral" => CloudTranscriptionProvider.Mistral,
            "grok" => CloudTranscriptionProvider.Grok,
            "deepgram" => CloudTranscriptionProvider.Deepgram,
            "assemblyai" => CloudTranscriptionProvider.AssemblyAi,
            "soniox" => CloudTranscriptionProvider.Soniox,
            "gemini" => CloudTranscriptionProvider.Gemini,
            "geminitranscribe" or "gemini-transcribe" => CloudTranscriptionProvider.GeminiTranscribe,
            "microsoftazurespeech" or "azure-mai" => CloudTranscriptionProvider.AzureMai,
            "googlespeech" or "google-chirp" => CloudTranscriptionProvider.GoogleChirp,
            "hyperwhisper" => CloudTranscriptionProvider.HyperWhisperCloud,
            "meta" => CloudTranscriptionProvider.Meta,
            _ => default,
        };
        return value?.Trim().ToLowerInvariant() is
            "openai" or "groq" or "elevenlabs" or "mistral" or "grok" or "deepgram"
            or "assemblyai" or "soniox" or "gemini" or "geminitranscribe"
            or "gemini-transcribe" or "microsoftazurespeech" or "azure-mai"
            or "googlespeech" or "google-chirp" or "hyperwhisper" or "meta";
    }

    private void ReportFileFailure(PlatformError error, FileInputFailure failure)
    {
        var text = _describeFileFailure?.Invoke(failure);
        ReportInputFailure(error.Code, text?.Message ?? error.Message, text?.Title);
    }

    public void ReportInputFailure(string code, string message) => ReportInputFailure(code, message, null);

    private void ReportInputFailure(string code, string message, string? title)
    {
        if (HasFileLane && _workflow.Snapshot.CanCancel)
        {
            _heldFileFailure = (code, message, title);
            return;
        }
        ErrorTitle = title;
        ErrorCode = code;
        Message = message;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _workflow.Changed -= OnWorkflowChanged;
        _files.Changed -= OnWorkflowChanged;
        _importCancellation?.Cancel();
        // Not left to the cancelled import: a closing app may never run its continuation.
        DeleteImportedCopy();
        if (HasFileLane) _files.Dispose();
        _workflow.Dispose();
    }

    private void OnWorkflowChanged(object? sender, EventArgs e)
    {
        if (_disposed) return;
        var snapshot = _workflow.Snapshot;
        if (_synchronizationContext is not null && SynchronizationContext.Current != _synchronizationContext)
        {
            _synchronizationContext.Post(_ =>
            {
                if (!_disposed) ApplySnapshot(snapshot);
            }, null);
            return;
        }
        ApplySnapshot(snapshot);
    }

    /// <summary>
    /// Brings <see cref="AudioDevices"/> in line with <paramref name="incoming"/> in place, and
    /// reports whether anything moved.
    /// </summary>
    /// <remarks>
    /// Warning: do not replace this with Clear-then-refill.
    ///
    /// Clearing makes every bound picker drop its selection, on every snapshot — and a snapshot
    /// arrives for each step of a recording or a file transcription. The device list is the same
    /// list almost every time, so the common case must not touch the collection at all.
    /// <c>AudioInputDevice</c> is a record, which is what makes the comparison below cheap.
    /// </remarks>
    private bool SyncAudioDevices(IReadOnlyList<AudioInputDevice> incoming)
    {
        var changed = false;
        for (var index = 0; index < incoming.Count; index++)
        {
            if (index >= AudioDevices.Count) { AudioDevices.Add(incoming[index]); changed = true; }
            else if (!Equals(AudioDevices[index], incoming[index])) { AudioDevices[index] = incoming[index]; changed = true; }
        }
        while (AudioDevices.Count > incoming.Count)
        {
            AudioDevices.RemoveAt(AudioDevices.Count - 1);
            changed = true;
        }
        return changed;
    }

    private void ApplySnapshot(TranscriptionWorkflowSnapshot snapshot)
    {
        // Warning: do not decide this from State. An import holds State at "Importing", so every
        // snapshot of a completed workflow looked new; TranscriptionSaved refreshes the devices, which
        // raises the next snapshot, and the app recursed until its stack overflowed. The count is
        // recorded before the event, so a snapshot raised from inside it is not new either.
        var completedNow = snapshot.CompletedCount > _completedCount;
        if (completedNow) _completedCount = snapshot.CompletedCount;
        // Warning: a bound picker writes null back when the collection it lists is emptied. The
        // null-while-not-empty guard on SelectedAudioDevice cannot catch that one, because the
        // list IS empty at that instant. Without the flag the workflow loses its device on every
        // refresh — and every file transcription raises several.
        _applyingSnapshot = true;
        try
        {
            var listChanged = SyncAudioDevices(snapshot.AudioDevices);
            if (listChanged) Notify(nameof(HasAudioDevices));
            var selected = AudioDevices.FirstOrDefault(item => item.Id == snapshot.SelectedAudioDeviceId);
            if (listChanged && Equals(selected, _selectedAudioDevice))
            {
                // The picker dropped its selection when the collection moved under it, and this
                // view model's value did not change — so notifying it again publishes a value the
                // binding has already sent, and the picker stays blank. Publish null first, so the
                // notification that follows carries a value the binding has to push.
                _selectedAudioDevice = null;
                Notify(nameof(SelectedAudioDevice));
            }
            _selectedAudioDevice = selected;
            Notify(nameof(SelectedAudioDevice));
        }
        finally { _applyingSnapshot = false; }
        DevicesChanged?.Invoke(this, EventArgs.Empty);
        // Also during an import: a dictation can run then, the import may be waiting for it, and it
        // must stay stoppable.
        CanStop = snapshot.CanStop;
        var completedFile = HasFileLane && ShowLanes(snapshot);
        if (!HasFileLane && !_isImporting)
        {
            Show(snapshot);
            CanStartRecording = snapshot.CanStartRecording;
            CanCancel = snapshot.CanCancel;
            CanTranscribeFile = snapshot.CanTranscribeFile;
        }
        ((AsyncCommand)StartCommand).RaiseCanExecuteChanged();
        ((AsyncCommand)StopCommand).RaiseCanExecuteChanged();
        ((AsyncCommand)CancelCommand).RaiseCanExecuteChanged();
        ((AsyncCommand)CancelFileCommand).RaiseCanExecuteChanged();
        ((AsyncCommand)TranscribeFileCommand).RaiseCanExecuteChanged();
        if (completedNow) TranscriptionSaved?.Invoke(this, new(snapshot.CompletedTranscriptId));
        if (completedFile) TranscriptionSaved?.Invoke(this, new(_files.Snapshot.CompletedTranscriptId));
    }

    private void Show(TranscriptionWorkflowSnapshot snapshot)
    {
        ErrorTitle = null;
        State = snapshot.State.ToString();
        Message = snapshot.Message;
        ErrorCode = snapshot.ErrorCode;
    }

    /// <summary>
    /// One place on the screen for two jobs: the dictation while it runs, else the file while it runs,
    /// else whichever ended last. True when the file lane has completed a transcription since the last call.
    /// </summary>
    private bool ShowLanes(TranscriptionWorkflowSnapshot dictation)
    {
        var file = _files.Snapshot;
        var completed = file.CompletedCount > _completedFileCount;
        _completedFileCount = file.CompletedCount;
        var (dictationSaid, fileSaid) = (Said(dictation), Said(file));
        var (dictationSpoke, fileSpoke) = (dictationSaid != _dictationSaid, fileSaid != _fileSaid);
        (_dictationSaid, _fileSaid) = (dictationSaid, fileSaid);
        if (dictationSpoke || fileSpoke) _fileSpokeLast = fileSpoke;

        CanStartRecording = dictation.CanStartRecording;
        CanCancel = dictation.CanCancel;
        CanTranscribeFile = _fileJobs is null ? !_isImporting && file.CanTranscribeFile : file.Backend.IsAvailable;
        Notify(nameof(IsFileJobRunning));
        if (dictation.CanCancel)
        {
            if (fileSpoke && file is { State: TranscriptionWorkflowState.Failed, ErrorCode: { } code })
                _heldFileFailure = (code, file.Message, null);
            Show(dictation);
        }
        else if (_isImportTranscribing) Show(file);
        else if (_isImporting) ShowImport();
        else if (file.CanCancel) Show(file);
        else if (_heldFileFailure is { } held && dictation.ErrorCode is null)
        {
            _heldFileFailure = null;
            Show(dictation);
            ReportInputFailure(held.Code, held.Message, held.Title);
        }
        else if (dictationSpoke || fileSpoke || State is "Importing") Show(_fileSpokeLast ? file : dictation);
        return completed;

        static (string, string, string?) Said(TranscriptionWorkflowSnapshot snapshot) =>
            (snapshot.State.ToString(), snapshot.Message, snapshot.ErrorCode);
    }

    private void ShowImport()
    {
        State = "Importing";
        ErrorTitle = null;
        Message = _importMessage;
        ErrorCode = null;
    }

    private void ShowImportMessage(string message)
    {
        _importMessage = message;
        if (!HasFileLane || !_workflow.Snapshot.CanCancel) Message = message;
    }

    private void BeginImport(string path)
    {
        ImportFileName = Path.GetFileName(path) is { Length: > 0 } name ? name : path;
        _importMessage = "Preparing audio…";
        IsImporting = true;
        ImportProgress = 0;
        if (HasFileLane)
        {
            ApplySnapshot(_workflow.Snapshot);
            return;
        }
        State = "Importing";
        ErrorTitle = null;
        Message = "Preparing audio…";
        ErrorCode = null;
        CanStartRecording = false;
        CanCancel = true;
        CanTranscribeFile = false;
        RaiseWorkflowCommands();
    }

    private void EndImport()
    {
        IsImportTranscribing = false;
        IsImporting = false;
        ImportProgress = 0;
        ApplySnapshot(_workflow.Snapshot);
    }

    private void RaiseWorkflowCommands()
    {
        ((AsyncCommand)StartCommand).RaiseCanExecuteChanged();
        ((AsyncCommand)StopCommand).RaiseCanExecuteChanged();
        ((AsyncCommand)CancelCommand).RaiseCanExecuteChanged();
        ((AsyncCommand)TranscribeFileCommand).RaiseCanExecuteChanged();
    }
}
