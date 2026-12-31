namespace HyperWhisper.ModelManagement;

/// <summary>
/// Remembers over a restart that a model was being loaded. whisper.cpp and llama.cpp end the whole
/// process on some damaged files instead of reporting them, and the app loads the selected model
/// when it starts. Without this note such a file would close the app at every start. Quitting the
/// app, or a computer that lost power, during a load says nothing about the file.
/// </summary>
public static class LocalModelLoadGuard
{
    private const string Suffix = ".loading";
    /// <summary>The notes of this run's own loads, with how many share each.</summary>
    private static readonly Dictionary<string, int> Open = new(StringComparer.Ordinal);
    private static readonly string Session = ReadSession();

    // Runs when the app ends by itself or is asked to, not when native code ends it.
    static LocalModelLoadGuard() => AppDomain.CurrentDomain.ProcessExit += (_, _) => ForgetOpenLoads();

    /// <summary>The loads that still run are not the reason why the app ends.</summary>
    internal static void ForgetOpenLoads()
    {
        lock (Open)
        {
            foreach (var note in Open.Keys) Delete(note);
            Open.Clear();
        }
    }

    /// <summary>True when the last load of exactly this file never came back. One that still runs here says nothing.</summary>
    public static bool NeverCameBack(string modelPath)
    {
        lock (Open)
        {
            if (Open.ContainsKey(modelPath + Suffix)) return false;
            try { return File.Exists(modelPath + Suffix) && File.ReadAllText(modelPath + Suffix) == Stamp(modelPath); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return false; }
        }
    }

    /// <summary>Leaves the note until the returned value is disposed. A folder that cannot be written gets none.</summary>
    public static IDisposable Enter(string modelPath)
    {
        lock (Open)
        {
            Open[modelPath + Suffix] = Open.GetValueOrDefault(modelPath + Suffix) + 1;
            try { File.WriteAllText(modelPath + Suffix, Stamp(modelPath)); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
        return new Note(modelPath + Suffix);
    }

    // A new download of the same model is another file.
    private static string Stamp(string modelPath)
    {
        var file = new FileInfo(modelPath);
        return $"{file.Length} {file.LastWriteTimeUtc.Ticks} {Session}";
    }

    /// <summary>Linux names each start of the computer. Elsewhere the note counts until the file changes.</summary>
    private static string ReadSession()
    {
        try { return File.ReadAllText("/proc/sys/kernel/random/boot_id").Trim(); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return string.Empty; }
    }

    private static void Leave(string note)
    {
        lock (Open)
        {
            if (!Open.TryGetValue(note, out var loads)) return;
            // Another load of the same file still runs.
            if (loads > 1) { Open[note] = loads - 1; return; }
            Open.Remove(note);
            Delete(note);
        }
    }

    private static void Delete(string note)
    {
        try { File.Delete(note); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    private sealed class Note(string path) : IDisposable
    {
        private int _left;
        public void Dispose() { if (Interlocked.Exchange(ref _left, 1) == 0) Leave(path); }
    }
}
