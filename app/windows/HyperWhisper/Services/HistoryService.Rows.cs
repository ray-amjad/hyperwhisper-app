using System.IO;
using HyperWhisper.Data.Entities;
using HyperWhisper.Localization;

namespace HyperWhisper.Services;

/// <summary>
/// Writes that belong to one History row: the copy "Retry With..." transcribes, a file job the
/// user stopped, and a text the user edited.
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
