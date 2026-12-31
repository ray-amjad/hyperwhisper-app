// Stand-ins for the app classes that HistoryService reaches and that need Windows or the resources.

namespace HyperWhisper.Services
{
    public static class LoggingService
    {
        public static void Debug(string message) { }
        public static void Info(string message) { }
        public static void Warn(string message, Exception? ex = null) { }
        public static void Error(string message, Exception? ex = null) => Console.WriteLine($"  log: {message} {ex?.Message}");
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
    public static class Loc
    {
        public static string S(string key, params object[] args) => key;
    }
}
