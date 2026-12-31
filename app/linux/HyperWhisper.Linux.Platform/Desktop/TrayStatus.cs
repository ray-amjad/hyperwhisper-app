using System.Text.Json;

namespace HyperWhisper.Linux.Platform.Desktop;

public enum TrayActivity { Idle, Recording, Processing }

/// <summary>A square 32-bit ARGB image, top row first, in the byte order StatusNotifierItem wants.</summary>
public sealed record TrayPixmap(int Size, byte[] Argb);

/// <summary>
/// What the tray shows besides its two lists: what the app is doing, the shortcut that starts and
/// stops a recording, the version, and every fixed text in the app's language. The helper has English
/// for the same keys until this arrives.
/// </summary>
public sealed record TrayStatus(
    TrayActivity Activity,
    string Shortcut,
    string Version,
    bool RightToLeft,
    IReadOnlyDictionary<string, string> Labels,
    TrayPixmap? Icon = null)
{
    /// <summary>The localization keys of the tray's fixed texts, the keys of the helper's TRAY_CATALOG.</summary>
    public static IReadOnlyList<string> LabelKeys { get; } =
    [
        "menu.microphone", "home.gettingStarted.recording.title", "menu.recording.stop", "sidebar.history", "sidebar.settings",
        "menu.select.mode", "menu.mode.none", "menu.mode.unnamed", "menu.mode.more", "menu.transcribe.file",
        "settings.resources.help.center", "settings.resources.contact.support", "settings.resources.feedback",
        "settings.api.show", "settings.api.hide", "common.quit", "menu.bar.state.recording", "menu.bar.state.processing",
    ];

    /// <summary>One printable ASCII line, like the lists.</summary>
    internal string Serialize() => JsonSerializer.Serialize(new Dictionary<string, object?>
    {
        ["v"] = 1,
        ["menu"] = "status",
        ["activity"] = Activity.ToString().ToLowerInvariant(),
        ["rtl"] = RightToLeft,
        ["shortcut"] = Shortcut,
        ["version"] = Version,
        ["labels"] = Labels,
        ["icon"] = Icon is null ? null : new Dictionary<string, object>
        {
            ["size"] = Icon.Size, ["argb"] = Convert.ToBase64String(Icon.Argb),
        },
    });
}

/// <summary>macOS's MenuBarIconView, and the Windows tray: red while recording, else the normal icon.</summary>
public static class TrayRecordingIcon
{
    // macOS systemRed.
    private const int Red = 0xFF, Green = 0x3B, Blue = 0x30;

    // The app icon is a dark tile with a grey rocket. At or below the first level a pixel is tile, at or
    // above the second it is rocket; between them it is an edge.
    private const int TileLevel = 24;
    private const int RocketLevel = 80;

    /// <summary>
    /// The app icon as a red tile with a white rocket. Takes straight (not premultiplied) BGRA rows and
    /// keeps every pixel's transparency, so the icon keeps its shape.
    /// </summary>
    public static TrayPixmap FromBgra(int size, ReadOnlySpan<byte> bgra)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(bgra.Length, size * size * 4);
        var argb = new byte[bgra.Length];
        for (var i = 0; i < bgra.Length; i += 4)
        {
            var level = Math.Max(bgra[i], Math.Max(bgra[i + 1], bgra[i + 2]));
            var white = Math.Clamp(level - TileLevel, 0, RocketLevel - TileLevel);
            argb[i] = bgra[i + 3];
            argb[i + 1] = Blend(Red, white);
            argb[i + 2] = Blend(Green, white);
            argb[i + 3] = Blend(Blue, white);
        }
        return new(size, argb);
    }

    private static byte Blend(int channel, int white) =>
        (byte)(channel + (255 - channel) * white / (RocketLevel - TileLevel));
}
