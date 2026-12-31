using System.Collections.Concurrent;

namespace HyperWhisper.Services;

// Stand-in for the app's LoggingService (it writes to %LOCALAPPDATA%), so the linked
// files compile here without the WPF project. Keeps the lines for the privacy checks.
public static class LoggingService
{
    public static ConcurrentQueue<string> Lines { get; } = new();

    public static void Info(string message) => Lines.Enqueue(message);
    public static void Warn(string message) => Lines.Enqueue(message);
    public static void Error(string message, Exception? ex = null) => Lines.Enqueue(message);
}
