using CommunityToolkit.Mvvm.ComponentModel;
using HyperWhisper.Data.Entities;
using HyperWhisper.Localization;
using HyperWhisper.Models;
using HyperWhisper.Services;
using HyperWhisper.Services.FileJobs;

namespace HyperWhisper.ViewModels;

/// <summary>
/// A file job and a dictation side by side, as on macOS: each has its own state, status line
/// and cancel, and neither cancels the other. A file job still starts only when no dictation
/// is in flight.
/// </summary>
public partial class MainViewModel
{
    /// <summary>
    /// True while a file is transcribed. <see cref="IsTranscribing"/> is the dictation's own.
    /// </summary>
    [ObservableProperty]
    private bool _isFileTranscribing;

    private CancellationTokenSource? _fileTranscriptionCts;

    /// <summary>The running file job's mode, from before its model loads until it ends.</summary>
    private volatile Mode? _fileJobMode;

    /// <summary>The line the running file job shows on the status bar, or null.</summary>
    private string? _fileJobStatusText;

    /// <summary>A file job ended during a dictation; the selected mode's model waits for that.</summary>
    private bool _restoreModelAfterDictation;

    /// <summary>A dictation or a file is being transcribed: the model in use must stay.</summary>
    private bool IsAnyTranscribing => IsTranscribing || IsFileTranscribing;

    /// <summary>
    /// The running file job needs the on-device model that is loaded, and <paramref name="mode"/>
    /// needs another one.
    /// </summary>
    internal bool FileJobKeepsModelFrom(Mode? mode) =>
        _fileJobMode is { } job && mode != null && !DictationBesideFile.CanRun(job, mode);

    /// <summary>Says why no dictation starts. False when one can.</summary>
    private bool RefuseDictationBesideFile(Mode mode)
    {
        if (!FileJobKeepsModelFrom(mode)) return false;

        LoggingService.Info("StartRecordingAsync: A file job uses another on-device model; not recording");
        ShowErrorToastRequested?.Invoke(this, new ErrorToastEventArgs(
            Loc.S("transcribe.file.busy.title"), showSettingsButton: false));
        return true;
    }

    /// <summary>The progress window's Cancel. Escape belongs to the dictation.</summary>
    private void CancelFileTranscription()
    {
        if (_fileTranscriptionCts is not { IsCancellationRequested: false } cts) return;
        LoggingService.Info("MainViewModel: Cancelling the file transcription");
        cts.Cancel();
    }

    /// <summary>Shows the file job's line, unless a dictation has its own up.</summary>
    private void ShowFileJobStatus()
    {
        _fileJobStatusText = Loc.S("status.fileTranscribing");
        if (_jobStatusText == null) StatusText = _fileJobStatusText;
    }

    /// <summary>
    /// Shows how the file job ended, unless a dictation has its own line up. A failure also has
    /// its toast, and History keeps the row either way.
    /// </summary>
    private void ShowFileJobResult(string text)
    {
        if (_jobStatusText == null) StatusText = text;
    }

    /// <summary>As <see cref="EndJobStatus"/>, for the file job. A dictation's line stays.</summary>
    private bool EndFileJobStatus()
    {
        var idle = _jobStatusText ?? Loc.S("status.ready.withHotkey", HotkeyText);
        StatusText = StatusTextAfterJob(StatusText, _fileJobStatusText, idle);
        _fileJobStatusText = null;
        return StatusText != idle || _jobStatusText != null;
    }

    partial void OnIsFileTranscribingChanged(bool value)
    {
        // The file job then restores the selected mode's model itself.
        if (!value && !IsRecording && !IsTranscribing) DisposeParakeetIfNotNeededForSelectedMode();
    }

    /// <summary>
    /// A dictation ended: put back what the selected mode needs. A file job that still runs
    /// does that at its own end.
    /// </summary>
    private void SettleModelAfterDictation()
    {
        if (IsFileTranscribing) return;

        DisposeParakeetIfNotNeededForSelectedMode();
        if (_restoreModelAfterDictation) RestoreSelectedModeModelAfterFileJob(keepStatusText: true);
        else LoadWhisperHeldOutByParakeetJob(keepStatusText: true);
    }
}
