using System.Collections.Frozen;

namespace HyperWhisper.Linux.Platform.Injection;

/// <summary>The names an app can be known by: its process, its window class, its accessibility name.</summary>
internal sealed record PasteTargetApp(IReadOnlyList<string> Names)
{
    public static readonly PasteTargetApp Unknown = new([]);
    public static PasteTargetApp Of(params string?[] names) =>
        new([.. names.OfType<string>().Where(name => !string.IsNullOrWhiteSpace(name))]);
    public PasteTargetApp And(PasteTargetApp? other) => other is null ? this : new([.. Names, .. other.Names]);
}

internal enum PasteShortcut
{
    ControlV,
    /// <summary>Terminals keep Ctrl+V for the shell.</summary>
    ControlShiftV,
}

/// <summary>What a paste has to do differently for the app it goes to.</summary>
internal static class PasteTargetRules
{
    private static readonly FrozenSet<string> Terminals = Set(
        "alacritty", "blackbox", "console", "contour", "cool-retro-term", "cosmic-term", "deepin-terminal", "foot",
        "footclient", "ghostty", "gnome-terminal", "gnome-terminal-", "gnome-terminal-server", "guake", "hyper", "kgx",
        "kitty", "konsole", "lxterminal", "mate-terminal", "ptyxis", "ptyxis-agent", "qterminal", "rio", "sakura",
        "st", "st-256color", "tabby", "terminator", "terminology", "terminus", "termite", "tilda", "tilix", "warp",
        "warp-terminal", "wezterm", "wezterm-gui", "xfce4-terminal", "yakuake");

    /// <summary>Terminals with no shortcut that pastes the clipboard, so a key press would be a lost text.</summary>
    private static readonly FrozenSet<string> TerminalsWithoutPaste = Set("rxvt", "urxvt", "urxvtd", "uxterm", "xterm");

    /// <summary>
    /// Windows that show another computer. That side gets the clipboard a moment later, may skip a copy
    /// marked as private, and may read it only when the user pastes again.
    /// </summary>
    private static readonly FrozenSet<string> RemoteDesktops = Set(
        "anydesk", "connections", "freerdp", "gnome-connections", "gnome-connectio", "horizon-client", "krdc",
        "moonlight", "nxplayer", "parsec", "parsecd", "rdesktop", "remmina", "remote-viewer", "rustdesk",
        "sdl-freerdp", "sdl-freerdp3", "teamviewer", "tigervnc", "vinagre", "virt-manager", "virt-viewer", "vmware-view",
        "vncviewer", "wfica", "wlfreerdp", "wlfreerdp3", "x2goclient", "xfreerdp", "xfreerdp3");

    public static bool IsTerminal(PasteTargetApp app, FocusedFieldKind kind) =>
        kind == FocusedFieldKind.Terminal || Matches(app, Terminals);

    public static bool HasNoPasteShortcut(PasteTargetApp app) => Matches(app, TerminalsWithoutPaste);

    public static bool IsRemoteDesktop(PasteTargetApp app) => Matches(app, RemoteDesktops);

    private static FrozenSet<string> Set(params string[] names) => names.ToFrozenSet(StringComparer.Ordinal);

    private static bool Matches(PasteTargetApp app, FrozenSet<string> names) =>
        app.Names.Any(name => names.Contains(Normalize(name)) || names.Contains(LastPart(Normalize(name))));

    private static string Normalize(string name) => name.Trim().ToLowerInvariant().Replace(' ', '-');

    /// <summary>"org.gnome.Ptyxis" and "com.mitchellh.ghostty" are named by their last part.</summary>
    private static string LastPart(string name) => name[(name.LastIndexOf('.') + 1)..];
}
