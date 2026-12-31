using HyperWhisper.Data.Entities;

namespace HyperWhisper.Services.Transcription;

/// <summary>
/// History's "Retry With...": transcribes a saved recording again as a NEW row with its own
/// copy of the audio. The first row keeps its text (macOS TranscriptActionHandler).
/// </summary>
public static class TranscribeAgainJob
{
    /// <param name="audioPath">The saved audio of <paramref name="source"/>.</param>
    /// <param name="transcribe">
    /// Transcribes the new row and saves how it ended. Throws only when it was cancelled.
    /// </param>
    /// <param name="replaced">Cancelled when the user starts another file job instead.</param>
    /// <returns>The new row, or null when the job was replaced before there was one.</returns>
    /// <exception cref="Exception">The audio could not be copied or the row not made; nothing is left behind.</exception>
    public static async Task<Transcript?> RunAsync(
        HistoryService history,
        Transcript source,
        string audioPath,
        string modeName,
        Func<Transcript, CancellationToken, Task> transcribe,
        CancellationToken replaced)
    {
        // Read now: the row is live, and a retry of it can end while this waits.
        var duration = source.Duration;
        var recordingId = source.Status == TranscriptStatus.Completed ? null : source.RecordingId;

        // Off the UI thread: an hour of WAV is over 100 MB.
        var copy = await Task.Run(() => history.CopyAudioForNewRow(audioPath), CancellationToken.None);
        if (replaced.IsCancellationRequested)
        {
            history.DeleteAudioFile(copy);
            return null;
        }

        Transcript row;
        try
        {
            row = (await history.CreateTranscribeAgainRowAsync(duration, modeName, copy, recordingId)).Transcript;
        }
        catch
        {
            history.DeleteAudioFile(copy);
            throw;
        }

        // Deleting the new row stops its transcription: there is nothing left to write to.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(replaced);
        var deleted = false;
        void OnDeleted(object? sender, Guid id)
        {
            if (id != row.Id) return;
            deleted = true;
            stop.Cancel();
        }

        history.TranscriptDeleted += OnDeleted;
        try
        {
            await transcribe(row, stop.Token);
            if (recordingId is { } shared && row.Status == TranscriptStatus.Completed)
                history.RetireRecordingId(shared);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            LoggingService.Info(deleted
                ? $"TranscribeAgainJob: Transcript {row.Id} was deleted; stopped its transcription"
                : $"TranscribeAgainJob: Transcript {row.Id} was replaced by another file job");
            if (!deleted) history.KeepCancelledFileJob(row);
        }
        catch (Exception ex) when (row.Status != TranscriptStatus.Processing)
        {
            // It ended, but the database refused to say so. Once more, or the row spins
            // until the next launch.
            LoggingService.Warn($"TranscribeAgainJob: Saving transcript {row.Id} failed ({ex.GetType().Name}); trying again");
            history.UpdateTranscript(row);
        }
        finally
        {
            history.TranscriptDeleted -= OnDeleted;
        }

        return row;
    }
}
