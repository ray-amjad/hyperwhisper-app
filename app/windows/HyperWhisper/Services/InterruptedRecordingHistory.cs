using HyperWhisper.Data.Entities;

namespace HyperWhisper.Services;

/// <summary><see cref="InterruptedRecordingRecovery"/>'s view of <see cref="HistoryService"/>.</summary>
internal sealed class InterruptedRecordingHistory : IInterruptedRecordingHistory
{
    private static HistoryService History => HistoryService.Instance;

    public string RecordingsFolder => StorageService.Instance.GetRecordingsFolder();

    public bool TryFind(Guid id, out string? audioPath)
    {
        var row = History.GetTranscript(id);
        audioPath = row?.AudioFilePath;
        return row != null;
    }

    public bool NamesFile(string fileName) => History.HasAudioFileNamed(fileName);

    public bool Add(Guid id, DateTime startedUtc, double durationSeconds, string audioPath)
    {
        // No mode name: nothing on disk says which mode was recording, and a guess could
        // send on-device audio to the cloud (RetryModeResolver). "Retry With..." asks.
        var transcript = new Transcript
        {
            Id = id,
            RecordingId = Guid.NewGuid(),
            Date = startedUtc,
            Duration = durationSeconds,
            AudioFilePath = audioPath,
        };
        HistoryService.MarkInterrupted(transcript);
        try
        {
            return !History.InsertProcessingTranscript(transcript).HeldInMemoryOnly;
        }
        catch (Exception ex) when (History.PendingTranscriptCount == 0 && History.GetTranscript(id) != null)
        {
            // The database has the row; a TranscriptAdded subscriber failed after that. Go on,
            // or its audio stays under an unfinished header and plays nothing until the next start.
            LoggingService.Warn($"InterruptedRecordingHistory: recording {id} is stored, but announcing it failed ({ex.GetType().Name})");
            return true;
        }
    }

    // A row still waiting in pending-history.json keeps its path until the database has it:
    // that file's own write can fail unseen, and the old audio is deleted after this.
    public void MoveTo(Guid id, string audioPath)
    {
        if (History.PendingTranscriptCount == 0) History.UpdateAudioFilePath(id, audioPath);
    }
}
