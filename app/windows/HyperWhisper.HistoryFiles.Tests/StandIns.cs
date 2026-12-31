using System.Collections.Concurrent;

// Stand-ins for the app classes the linked files reach that need Windows or the resources.

namespace HyperWhisper.Services
{
    public static class LoggingService
    {
        public static ConcurrentQueue<string> Lines { get; } = new();

        public static void Debug(string message) => Lines.Enqueue(message);
        public static void Info(string message) => Lines.Enqueue(message);
        public static void Warn(string message, Exception? ex = null) => Lines.Enqueue($"{message} {ex?.GetType().Name}");
        public static void Error(string message, Exception? ex = null) => Lines.Enqueue($"{message} {ex?.GetType().Name}");
        public static string DescribePath(string? path) => $"*{Path.GetExtension(path)}";
    }

    public sealed class StorageService
    {
        public static StorageService Instance { get; } = new();
        public string? ValidationError => null;

        public string GetRecordingsFolder() =>
            Directory.CreateDirectory(Path.Combine(AppPaths.AppDataRoot, "recordings")).FullName;
    }

    public static class SettingsService
    {
        public static string GetLegacyAudioFolder() => AppPaths.LegacyAudioDirectory;
    }
}

namespace HyperWhisper.Localization
{
    /// <summary>Gives the key back, so a check can name the text it expects.</summary>
    public static class Loc
    {
        public static string S(string key, params object[] args) => key;
    }
}
