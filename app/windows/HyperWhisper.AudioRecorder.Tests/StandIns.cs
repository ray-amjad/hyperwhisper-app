// Stand-ins for the two app services the linked files name. The real LoggingService
// writes to %LOCALAPPDATA%, and the real Loc needs the app's .resx files.

namespace HyperWhisper.Services
{
    public static class LoggingService
    {
        public static void Debug(string message) { }
        public static void Info(string message) { }
        public static void Warn(string message) { }
        public static void Error(string message, Exception? exception = null) { }
        public static string DescribePath(string? path) => path ?? "(none)";
    }
}

namespace HyperWhisper.Localization
{
    public static class Loc
    {
        public static string S(string key, params object[] args) => key;
    }
}

// Imported by the linked files, but they use nothing from it.
namespace HyperWhisper.Data.Entities
{
    internal static class Placeholder;
}

// The app gets WaveIn from NAudio.WinForms, which needs Windows Forms.
namespace NAudio.Wave
{
    internal static class WaveIn
    {
        public static int DeviceCount => WaveInEvent.DeviceCount;
        public static WaveInCapabilities GetCapabilities(int deviceNumber) => WaveInEvent.GetCapabilities(deviceNumber);
    }
}
