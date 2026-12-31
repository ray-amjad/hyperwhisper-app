using System.Collections.Concurrent;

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
    private static readonly ConcurrentDictionary<string, byte> Open = new(StringComparer.Ordinal);
    private static readonly string Session = ReadSession();

    // Runs when the app ends by itself or is asked to, not when native code ends it.
    static LocalModelLoadGuard() => AppDomain.CurrentDomain.ProcessExit += (_, _) => ForgetOpenLoads();

    /// <summary>The loads that still run are not the reason why the app ends.</summary>
    internal static void ForgetOpenLoads() { foreach (var path in Open.Keys) Remove(path); }

    /// <summary>True when the last load of exactly this file never came back.</summary>
    public static bool NeverCameBack(string modelPath)
    {
        try { return File.Exists(modelPath + Suffix) && File.ReadAllText(modelPath + Suffix) == Stamp(modelPath); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Leaves the note until the returned value is disposed. A folder that cannot be written gets none.</summary>
    public static IDisposable Enter(string modelPath)
    {
        Open[modelPath + Suffix] = 0;
        try { File.WriteAllText(modelPath + Suffix, Stamp(modelPath)); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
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

    private static void Remove(string note)
    {
        Open.TryRemove(note, out _);
        try { File.Delete(note); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    private sealed class Note(string path) : IDisposable
    {
        public void Dispose() => Remove(path);
    }
}
