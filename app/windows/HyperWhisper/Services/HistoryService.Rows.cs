using System.IO;
using HyperWhisper.Data.Entities;
using HyperWhisper.Localization;

namespace HyperWhisper.Services;

/// <summary>
/// Writes that belong to one History row: the copy "Retry With..." transcribes, a file job the
/// user stopped, a text the user edited, and the recording without its silence.
/// </summary>
public partial class HistoryService
{
    /// <summary>
    /// Copies a row's audio into the recordings folder under a new name, for a new row that
    /// must not lose it when the first one is deleted. Throws when the file cannot be copied.
    /// </summary>
    internal string CopyAudioForNewRow(string audioPath)
    {
        var copy = Path.Combine(
            _storageService.GetRecordingsFolder(), $"{Guid.NewGuid()}{SavedAudioExtension(audioPath)}");
        try
        {
            File.Copy(audioPath, copy, overwrite: false);
            return copy;
        }
        catch
        {
            // A full disk leaves part of the file behind.
            DeleteAudioFile(copy);
            throw;
        }
    }

    /// <summary>
    /// The row a saved recording is transcribed into again, as
    /// <see cref="CreateProcessingTranscriptAsync"/>. A row whose text never arrived passes its
    /// recording ID on, because it is still the same recording.
    /// </summary>
    internal Task<HistoryInsertResult> CreateTranscribeAgainRowAsync(
        double duration, string modeName, string audioFilePath, Guid? recordingId)
    {
        var transcript = NewProcessingTranscript(duration, modeName, audioFilePath);
        if (recordingId is { } known) transcript.RecordingId = known;
        return Task.Run(() => InsertProcessingTranscript(transcript));
    }

    /// <summary>
    /// The text of a recording is final on one row: the other rows that share its recording ID
    /// drop it, so a later retry of them counts as new.
    /// </summary>
    internal void RetireRecordingId(Guid recordingId)
    {
        List<Transcript> rows;
        lock (_lock)
        {
            using var context = NewRowWriteContext();
            rows = context.Transcripts.Where(t => t.RecordingId == recordingId).ToList();
            foreach (var row in rows) row.RecordingId = null;
            if (rows.Count > 0) context.SaveChanges();

            foreach (var pending in Pending.GetAll().Where(t => t.RecordingId == recordingId))
            {
                pending.RecordingId = null;
                Pending.Upsert(pending);
                rows.Add(pending);
            }
        }

        foreach (var row in rows) TranscriptUpdated?.Invoke(this, row);
    }

    /// <summary>
    /// Stores the text the user edited in History, and nothing else, so a row that changed
    /// meanwhile keeps its other values. The raw transcription stays as it was.
    /// </summary>
    /// <returns>False when the row is gone. Throws when the database refuses the write.</returns>
    internal bool SaveEditedText(Guid id, string text)
    {
        // The processed text is what History shows. A row without one shows Text.
        void Apply(Transcript row)
        {
            if (row.PostProcessedText != null) row.PostProcessedText = text;
            row.Text = text;
        }

        Transcript updated;
        lock (_lock)
        {
            if (Pending.Get(id) is { } pending)
            {
                Apply(pending);
                Pending.Upsert(pending);
                updated = pending;
            }
            else
            {
                using var context = NewRowWriteContext();
                if (context.Transcripts.Find(id) is not { } existing) return false;
                Apply(existing);
                context.SaveChanges();
                updated = existing;
            }
        }

        LoggingService.Info($"HistoryService: Saved the edited text of transcript {id}");
        TranscriptUpdated?.Invoke(this, updated);
        return true;
    }

    /// <summary>
    /// Moves the copy a transcription was made from, the recording without its silence, next to
    /// the recordings and names it on the row, so History can play it. It takes the place of an
    /// earlier one. Without a row the copy is deleted. Slow for a long recording: call it off
    /// the UI thread. Never throws.
    /// </summary>
    /// <param name="compress">Writes an M4A in place of the WAV, or returns null and keeps it.</param>
    internal void SaveTrimmedCopy(Guid rowId, string scratchPath, Func<string, string?> compress)
    {
        var path = scratchPath;
        string? kept = null;
        try
        {
            // A cancelled dictation has no row. Do not compress for nothing.
            if (GetTranscript(rowId) == null) return;

            path = compress(scratchPath) ?? scratchPath;
            kept = Path.Combine(
                _storageService.GetRecordingsFolder(), $"{Guid.NewGuid()}_trimmed{Path.GetExtension(path)}");
            File.Move(path, kept);
            if (!NameTrimmedCopy(rowId, kept, out var earlier)) return;
            kept = null;
            DeleteReleasedFile(earlier);
        }
        catch (Exception ex)
        {
            LoggingService.Warn($"HistoryService: Could not keep the trimmed audio of transcript {rowId}: {ex.GetType().Name}");
        }
        finally
        {
            DeleteAudioFile(kept);
            try
            {
                File.Delete(path);
                File.Delete(scratchPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LoggingService.Warn($"HistoryService: A trimmed scratch copy could not be deleted ({ex.GetType().Name}); the next run removes it");
            }
        }
    }

    /// <summary>
    /// Deletes a file the History page may still have open. It lets go of it on the UI thread,
    /// soon after the row's event.
    /// </summary>
    private void DeleteReleasedFile(string? path)
    {
        for (var attempt = 0; attempt < 10 && File.Exists(path); attempt++)
        {
            if (attempt > 0) Thread.Sleep(300);
            DeleteAudioFile(path);
        }
    }

    /// <summary>Writes the row's trimmed path and nothing else. False when the row is gone.</summary>
    private bool NameTrimmedCopy(Guid rowId, string path, out string? earlier)
    {
        Transcript updated;
        lock (_lock)
        {
            if (Pending.Get(rowId) is { } pending)
            {
                earlier = pending.TrimmedAudioFilePath;
                pending.TrimmedAudioFilePath = path;
                Pending.Upsert(pending);
                updated = pending;
            }
            else
            {
                earlier = null;
                using var context = NewRowWriteContext();
                if (context.Transcripts.Find(rowId) is not { } existing) return false;
                earlier = existing.TrimmedAudioFilePath;
                existing.TrimmedAudioFilePath = path;
                context.SaveChanges();
                updated = existing;
            }
        }

        // The page lets go of the earlier file on this event, before it is deleted.
        TranscriptUpdated?.Invoke(this, updated);
        return true;
    }

    /// <summary>
    /// A file job that was stopped keeps its row, with the audio for Retry: failed as
    /// cancelled, or completed when its text had already arrived. Never throws.
    /// </summary>
    internal void KeepCancelledFileJob(Transcript transcript)
    {
        if (transcript.Status != TranscriptStatus.Completed)
        {
            var reason = Loc.S("status.fileTranscriptionCancelled");
            transcript.Status = TranscriptStatus.Failed;
            transcript.FailedReason = reason;
            transcript.Text = reason;
        }

        try
        {
            UpdateTranscript(transcript, keepLiveAudioPath: true);
        }
        catch (Exception ex)
        {
            LoggingService.Warn($"HistoryService: Failed to save the cancelled transcript {transcript.Id}: {ex.Message}");
        }
    }
}
