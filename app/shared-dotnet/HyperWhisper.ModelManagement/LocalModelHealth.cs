using System.Collections.Concurrent;

namespace HyperWhisper.ModelManagement;

/// <summary>
/// The local models that would not load, although their files have the right size. Such a model does
/// not count as installed, so the status bar stops saying Ready and the Model Library offers it again.
/// A new download, a delete or a load that works clears the mark. The Linux side of the Windows
/// LocalModelHealth (#1598).
///
/// The key is the model's file (Whisper, local LLM) or folder (Parakeet family). It lives in memory
/// only: after a restart the next load decides again.
/// </summary>
public static class LocalModelHealth
{
    private static readonly ConcurrentDictionary<string, byte> Broken = new(StringComparer.Ordinal);

    /// <summary>A model was marked or cleared; the argument is its path. Can fire on any thread.</summary>
    public static event Action<string>? Changed;

    public static bool IsBroken(string modelPath) => Broken.ContainsKey(Normalize(modelPath));

    public static void MarkBroken(string modelPath)
    {
        var key = Normalize(modelPath);
        if (Broken.TryAdd(key, 0)) Raise(key);
    }

    public static void ClearBroken(string modelPath)
    {
        var key = Normalize(modelPath);
        if (Broken.TryRemove(key, out _)) Raise(key);
    }

    private static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static void Raise(string path)
    {
        foreach (var handler in Changed?.GetInvocationList() ?? [])
        {
            // A display that fails must not fail the load or the download that reported.
            try { ((Action<string>)handler)(path); }
            catch (Exception) { }
        }
    }
}
