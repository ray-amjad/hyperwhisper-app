namespace HyperWhisper.Services;

// Stand-in for the app's LoggingService, which writes to %LOCALAPPDATA%.
public static class LoggingService
{
    public static void Debug(string message) { }
    public static void Info(string message) { }
    public static void Warn(string message) { }
}
