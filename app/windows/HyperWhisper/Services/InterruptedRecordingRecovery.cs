using System.IO;

namespace HyperWhisper.Services;

/// <summary>What the recovery needs from History. <see cref="InterruptedRecordingHistory"/> is the app's one.</summary>
internal interface IInterruptedRecordingHistory
{
    /// <summary>Whether a row has this id, and the audio path it names.</summary>
    bool TryFind(Guid id, out string? audioPath);

    /// <summary>Whether any row, saved or pending, names this audio file.</summary>
    bool NamesFile(string fileName);

    /// <summary>Adds the failed, retryable row. False when a crash could still lose it.</summary>
    bool Add(Guid id, DateTime startedUtc, double durationSeconds, string audioPath);

    /// <summary>
    /// Points the row at its moved audio, unless it must keep its old path. The recovery asks
    /// <see cref="TryFind"/> what became of it: this can throw before or after the save.
    /// </summary>
    void MoveTo(Guid id, string audioPath);

    string RecordingsFolder { get; }
}

/// <summary>
/// Finds the dictations an earlier run left unfinished (a crash, a kill, a quit or a Windows
/// shutdown mid-recording) and puts each in History, playable and retryable. Mirrors the
/// orphan-WAV sweep of the macOS CrashRecoveryManager.
/// <para>
/// The order is what makes a second crash safe. The row takes the id in the file name, so
/// it can be found again and is never added twice:
/// </para>
/// <list type="number">
/// <item>Add the row, naming the temp file. Before this the header is untouched, so the next
/// start finds the file again.</item>
/// <item>Finish the header.</item>
/// <item>Copy the audio to the recordings folder and point the row at the copy. Until then
/// the row names the temp file, which is still there.</item>
/// <item>Ask the row which file it names, whatever happened in the step before, and delete the
/// other one; both when the user deleted the row. While the temp file exists, the next start
/// repeats from the first step that is not done.</item>
/// </list>
/// </summary>
internal static class InterruptedRecordingRecovery
{
    /// <summary>
    /// Handles every recording in <paramref name="folder"/> that started before
    /// <paramref name="startedBeforeUtc"/>. Never throws; a file that fails is left for the
    /// next start. Slow (disk, and SQLite's 30 s busy wait): not for the UI thread.
    /// </summary>
    /// <returns>How many rows were added.</returns>
    internal static int Run(string folder, DateTime startedBeforeUtc, IInterruptedRecordingHistory history)
    {
        var added = 0;
        try
        {
            foreach (var path in Directory.GetFiles(folder, "hyperwhisper_*.wav"))
            {
                try
                {
                    if (RecoverOne(path, startedBeforeUtc, history)) added++;
                }
                catch (Exception ex)
                {
                    // Not the message: it can hold the path, and so the account name.
                    LoggingService.Warn($"InterruptedRecordingRecovery: left {LoggingService.DescribePath(path)} for the next start ({ex.GetType().Name}, 0x{ex.HResult:X8})");
                }
            }
        }
        catch (DirectoryNotFoundException)
        {
            // This profile has never recorded.
        }
        catch (Exception ex)
        {
            LoggingService.Warn($"InterruptedRecordingRecovery: could not list the recordings ({ex.GetType().Name}, 0x{ex.HResult:X8})");
        }

        if (added > 0)
            LoggingService.Info($"InterruptedRecordingRecovery: added {added} interrupted recording(s) to History");
        return added;
    }

    private static bool RecoverOne(string path, DateTime startedBeforeUtc, IInterruptedRecordingHistory history)
    {
        var onboarding = InterruptedRecordingFiles.IsOnboarding(path);
        if (!InterruptedRecordingFiles.IsDictation(path, out var id) && !onboarding) return false;

        var startedUtc = File.GetCreationTimeUtc(path);
        if (startedUtc >= startedBeforeUtc) return false;

        // Throws for a file a live recording still writes.
        var read = InterruptedRecordingFiles.Read(path);
        if (onboarding)
        {
            File.Delete(path);
            return false;
        }

        if (read is not { } audio)
        {
            LoggingService.Warn($"InterruptedRecordingRecovery: recording {id} is not a readable WAV; left in place");
            return false;
        }

        var added = false;
        if (!history.TryFind(id, out var rowPath))
        {
            if (audio is { IsFinished: true, AudioBytes: > 0 } || history.NamesFile(Path.GetFileName(path)))
                return false;

            if (audio.AudioBytes == 0)
            {
                File.Delete(path);
                return false;
            }

            // The untouched header is then still the only lasting record, so stop here.
            if (!history.Add(id, startedUtc, audio.DurationSeconds, path)) return false;
            rowPath = path;
            added = true;
        }

        try
        {
            FinishRow(path, id, rowPath, audio, history);
        }
        catch (Exception ex)
        {
            LoggingService.Warn($"InterruptedRecordingRecovery: recording {id} was added to History, but finishing it failed ({ex.GetType().Name}, 0x{ex.HResult:X8})");
        }
        return added;
    }

    private static void FinishRow(
        string path, Guid id, string? rowPath, RecordingAudio audio, IInterruptedRecordingHistory history)
    {
        if (!audio.IsFinished) InterruptedRecordingFiles.Finish(path);

        if (!IsSameFile(rowPath, path) && File.Exists(rowPath))
        {
            File.Delete(path);
            return;
        }

        var target = Path.Combine(history.RecordingsFolder, $"{id}.wav");
        var copied = false;
        try
        {
            CopyToDisk(path, target);
            copied = true;
            history.MoveTo(id, target);
        }
        finally
        {
            // Only the row knows which file it names now: the move can fail before or after its
            // save, and the user can delete the row meanwhile. When the row cannot be read, this
            // throws and both files stay for the next start.
            var exists = history.TryFind(id, out rowPath);
            var moved = exists && copied && IsSameFile(rowPath, target);
            try
            {
                if (moved || !exists) File.Delete(path);
            }
            finally
            {
                if (!moved) File.Delete(target);
            }
        }
    }

    private static bool IsSameFile(string? a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>Copies and flushes, because the source is deleted next. Replaces what a crash left half-copied.</summary>
    private static void CopyToDisk(string source, string target)
    {
        using var from = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var to = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None);
        from.CopyTo(to);
        to.Flush(flushToDisk: true);
    }
}
