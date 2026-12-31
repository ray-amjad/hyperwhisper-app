using System.Diagnostics;

namespace HyperWhisper.Linux;

/// <summary>
/// The desktop's own sound settings. Linux has no address that opens them, so this names the
/// program per desktop and falls back to PulseAudio's mixer. Null when none is installed, and the
/// button is then not shown.
/// </summary>
internal static class LinuxSoundSettings
{
    private static readonly (string Desktop, string Program, string[] Arguments)[] Programs =
    [
        ("KDE", "systemsettings", ["kcm_pulseaudio"]),
        ("GNOME", "gnome-control-center", ["sound"]),
        ("Unity", "gnome-control-center", ["sound"]),
        ("X-Cinnamon", "cinnamon-settings", ["sound"]),
        ("MATE", "mate-volume-control", []),
        ("COSMIC", "cosmic-settings", ["sound"]),
    ];

    private static readonly string[] Mixers = ["pavucontrol", "pwvucontrol"];

    /// <param name="desktop">XDG_CURRENT_DESKTOP, such as "ubuntu:GNOME".</param>
    /// <param name="find">The full path of a program on PATH, or null.</param>
    internal static ProcessStartInfo? Choose(string? desktop, Func<string, string?> find)
    {
        var names = (desktop ?? string.Empty).Split(':', StringSplitOptions.RemoveEmptyEntries);
        foreach (var (name, program, arguments) in Programs)
            if (names.Contains(name, StringComparer.OrdinalIgnoreCase) && find(program) is { } path)
                return new ProcessStartInfo(path, arguments) { UseShellExecute = false };
        return Mixers.Select(find).FirstOrDefault(path => path is not null) is { } mixer
            ? new ProcessStartInfo(mixer) { UseShellExecute = false } : null;
    }

    internal static ProcessStartInfo? Find() =>
        Choose(Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP"), FindOnPath);

    private static string? FindOnPath(string program) =>
        (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(directory => Path.Combine(directory, program))
            .FirstOrDefault(File.Exists);
}
