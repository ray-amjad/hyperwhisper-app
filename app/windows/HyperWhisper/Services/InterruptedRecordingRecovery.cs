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

    /// <summary>Points the row at its moved audio. False when it must keep its old path.</summary>
    bool MoveTo(Guid id, string audioPath);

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
/// <item>Delete the temp file. While it exists, the next start repeats from the first step
/// that is not done.</item>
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
            LoggingService.Warn($"InterruptedRecordingRecovery: recording {id} is in History, but its audio is not moved yet ({ex.GetType().Name}, 0x{ex.HResult:X8})");
        }
        return added;
    }

    private static void FinishRow(
        string path, Guid id, string? rowPath, RecordingAudio audio, IInterruptedRecordingHistory history)
    {
        if (!audio.IsFinished) InterruptedRecordingFiles.Finish(path);

        var moved = !string.Equals(rowPath, path, StringComparison.OrdinalIgnoreCase) && File.Exists(rowPath);
        if (!moved)
        {
            var target = Path.Combine(history.RecordingsFolder, $"{id}.wav");
            try
            {
                CopyToDisk(path, target);
            }
            catch
            {
                File.Delete(target);
                throw;
            }

            // When this throws, the row can name either file (a subscriber can fail after the
            // save), so both stay and the next start goes by the path the row has.
            moved = history.MoveTo(id, target);
            // The row keeps the temp file, which plays and retries as well.
            if (!moved) File.Delete(target);
        }

        if (moved) File.Delete(path);
    }

    /// <summary>Copies and flushes, because the source is deleted next. Replaces what a crash left half-copied.</summary>
    private static void CopyToDisk(string source, string target)
    {
        using var from = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var to = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None);
        from.CopyTo(to);
        to.Flush(flushToDisk: true);
    }
}
