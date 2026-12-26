using System.Runtime.InteropServices;
using Avalonia;

namespace HyperWhisper.Linux;

internal static class Program
{
    public static bool IsSmokeTest { get; private set; }

    /// <summary>Audio files this process was started with: Open With, or typed.</summary>
    public static IReadOnlyList<string> OpenedFiles { get; private set; } = [];

    [STAThread]
    public static int Main(string[] args)
    {
        CapMallocArenas();
        IsSmokeTest = args.Contains("--smoke-test", StringComparer.Ordinal);
        if (!IsSmokeTest)
            OpenedFiles = LinuxOpenedFileArguments.Resolve(args, WorkingDirectory(), Console.Error.WriteLine);
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    // Throws when the folder is gone. Absolute paths still work then.
    private static string WorkingDirectory()
    {
        try { return Environment.CurrentDirectory; }
        catch (IOException) { return "/"; }
    }

    // Freed Whisper buffers stay in per-thread glibc arenas: https://github.com/ray-amjad/hyperwhisper-app/issues/1088
    private static void CapMallocArenas()
    {
        if (!OperatingSystem.IsLinux()) return;
        // mallopt beats the environment, so leave a cap the user or the launcher already set.
        if (Environment.GetEnvironmentVariable("MALLOC_ARENA_MAX") is not null
            || Environment.GetEnvironmentVariable("GLIBC_TUNABLES")?.Contains("glibc.malloc.arena_max", StringComparison.Ordinal) == true) return;
        try { _ = Mallopt(MArenaMax, 2); }
        catch (EntryPointNotFoundException) { } // non-glibc libc
        catch (DllNotFoundException) { }
    }

    private const int MArenaMax = -8;

    [DllImport("libc", EntryPoint = "mallopt")]
    private static extern int Mallopt(int param, int value);

    public static AppBuilder BuildAvaloniaApp() => AppBuilder
        .Configure<App>()
        .UsePlatformDetect()
#if DEBUG
        .WithDeveloperTools()
#endif
        .WithInterFont()
        .LogToTrace();
}
