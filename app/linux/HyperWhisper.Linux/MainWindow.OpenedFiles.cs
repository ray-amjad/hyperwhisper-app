using Avalonia.Threading;
using HyperWhisper.PortableApplication.Transcription;
using HyperWhisper.PortableApplication.ViewModels;

namespace HyperWhisper.Linux;

// Files opened with Open With or on the command line (#656): the same import as the tray's Transcribe
// File, without its picker.
public partial class MainWindow
{
    private LinuxOpenedFileQueue? _openedFiles;
    private Func<bool> _endedBySignal = () => false;
    private int _audioFilePickers;
    private bool _openedFileSaved;

    /// <param name="endedBySignal">Whether a signal is ending the app. A logout must not wait for a notice.</param>
    internal void TranscribeOpenedFiles(LinuxOpenedFileQueue files, Func<bool> endedBySignal)
    {
        (_openedFiles, _endedBySignal) = (files, endedBySignal);
        files.Configure(CanStartOpenedFile, TranscribeOpenedFileAsync, () => _viewModel.Recording?.IsOpenedFileUnfinished == true);
    }

    // An error toast counts as busy: the next import's progress window opens on top of it.
    private bool CanStartOpenedFile() =>
        !_closing && _startup.Succeeded && _onboarding?.IsVisible != true && _audioFilePickers == 0
        && _errorToast?.IsVisible != true && !IsRecordingInFlight(_recordingSession, _viewModel.Recording);

    private async Task<bool> TranscribeOpenedFileAsync(string path)
    {
        var recording = _viewModel.Recording ?? throw new InvalidOperationException("The recorder is unavailable.");
        try
        {
            if (!await recording.TranscribeOpenedFileAsync(path, _lifetime.Token)) return false;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Console.Error.WriteLine($"HyperWhisper could not import an opened file: {exception.GetType().Name}");
            recording.ReportInputFailure("opened_files.failed", L("linux.error.opened_files_not_transcribed")
                + "\n" + LinuxOpenedFileArguments.DisplayName(path));
        }
        if (recording.LastFileTranscribed) _openedFileSaved = true;
        // The error toast is queued at this priority; the next import would clear the error first.
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        if (_openedFiles is { PendingCount: 0 } && _openedFileSaved) ShowFileInHistory();
        return true;
    }

    // As on macOS: once a file is done, the main window comes up with History. Not over a dictation
    // that has begun (it would take the focus the text goes to), nor under an open dialog, nor away
    // from a word that is being edited, which leaving the page would undo.
    private void ShowFileInHistory()
    {
        _openedFileSaved = false;
        if (_closing || OwnedWindows.Count > 0 || _vocabularyEditingItem is not null
            || IsRecordingInFlight(_recordingSession, _viewModel.Recording)) return;
        NavigateFromTray("history");
    }

    // Opened files that wait show History after the last of them.
    private void OnFileTranscribed(object? sender, EventArgs e)
    {
        if (_openedFiles is { PendingCount: > 0 }) _openedFileSaved = true;
        else ShowFileInHistory();
    }

    /// <summary>Keeps opened files waiting while the user picks a file.</summary>
    private async Task WhilePickingAudioFileAsync(Func<Task> pick)
    {
        _audioFilePickers++;
        try { await pick(); }
        finally { _audioFilePickers--; }
    }

    /// <summary>The app is closing: the file this cuts off and those that never started are not lost
    /// without a word.</summary>
    private void StopOpenedFiles()
    {
        if (_openedFiles?.Stop() is not { Count: > 0 } left) return;
        // Before the toast, which takes time to open: a file it names must not be transcribed meanwhile.
        _lifetime.Cancel();
        LinuxOpenedFilesNotice.Show(left, _localization, _endedBySignal() ? null : () => { });
        // The notice outlives this window. A launch in that time must become the instance.
        Closed += (_, _) => _platformServices.SingleInstance.Release();
    }
}
