using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace HyperWhisper.Linux.Platform.Injection;

/// <summary>
/// The physical key that types "v" on the active keyboard layout. The virtual keyboard sends key
/// positions, so on Dvorak the QWERTY place of V would send Ctrl+K. A layout with no "v" of its own
/// (Cyrillic, Greek) keeps the QWERTY place: apps read shortcuts there by position.
/// </summary>
internal sealed partial class PasteKeyResolver
{
    private const uint KeysymV = 0x76;
    /// <summary>X11 and xkbcommon number the same keys eight higher than the kernel.</summary>
    private const int KeycodeOffset = 8;

    /// <summary>
    /// The keys a letter can be on. The virtual keyboard offers only these with Ctrl and Shift. The top
    /// row stays out, so udev does not count it as a full keyboard.
    /// </summary>
    public static readonly ushort[] LetterKeys = [.. Range(16, 27), .. Range(30, 41), .. Range(43, 53)];

    internal delegate string? Ask(string executable, params string[] arguments);
    internal readonly record struct Layout(string Name, string Variant);

    private readonly string _desktop;
    private readonly string _configDirectory;
    private readonly Ask _ask;
    private readonly Func<ushort?> _x11;

    public PasteKeyResolver() : this(Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP") ?? string.Empty,
        Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } config
            ? config : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config"),
        AskHelper, X11Key) { }

    internal PasteKeyResolver(string desktop, string configDirectory, Ask ask, Func<ushort?> x11)
    {
        _desktop = desktop;
        _configDirectory = configDirectory;
        _ask = ask;
        _x11 = x11;
    }

    public ushort Resolve()
    {
        try
        {
            if (ActiveLayout() is { } layout) return KeyFor(layout) ?? UInputPasteBackend.KeyV;
            return _x11() ?? UInputPasteBackend.KeyV;
        }
        catch { return UInputPasteBackend.KeyV; }
    }

    internal Layout? ActiveLayout()
    {
        if (_desktop.Contains("GNOME", StringComparison.OrdinalIgnoreCase))
        {
            // The most recent source is the active one. The list is empty until the user first switches.
            foreach (var key in (string[])["mru-sources", "sources"])
                if (_ask("gsettings", "get", "org.gnome.desktop.input-sources", key) is { } sources
                    && InputSource().Match(sources) is { Success: true } first)
                    return first.Groups[1].Value == "xkb" ? Split(first.Groups[2].Value) : null;
            return null;
        }
        if (!_desktop.Contains("KDE", StringComparison.OrdinalIgnoreCase)) return null;
        var file = Path.Combine(_configDirectory, "kxkbrc");
        if (!File.Exists(file)) return null;
        var settings = LayoutSection(File.ReadAllLines(file));
        // Without "Use" Plasma leaves the system layout, which X11 also reports.
        if (!settings.TryGetValue("Use", out var use) || use != "true" || !settings.TryGetValue("LayoutList", out var names)) return null;
        var layouts = names.Split(',');
        var variants = settings.GetValueOrDefault("VariantList", string.Empty).Split(',');
        var answer = _ask("gdbus", "call", "--session", "--dest", "org.kde.keyboard", "--object-path", "/Layouts",
            "--method", "org.kde.KeyboardLayouts.getLayout");
        var index = answer is not null && Number().Match(answer) is { Success: true } number ? int.Parse(number.Groups[1].Value) : 0;
        if (index >= layouts.Length) index = 0;
        return new(layouts[index].Trim(), index < variants.Length ? variants[index].Trim() : string.Empty);
    }

    /// <summary>GNOME writes "us+dvorak".</summary>
    private static Layout Split(string source)
    {
        var parts = source.Split('+', 2);
        return new(parts[0], parts.Length > 1 ? parts[1] : string.Empty);
    }

    private static Dictionary<string, string> LayoutSection(string[] lines)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var inside = false;
        foreach (var line in lines.Select(line => line.Trim()))
        {
            if (line.StartsWith('[')) inside = line == "[Layout]";
            else if (inside && line.IndexOf('=') is > 0 and var at) values[line[..at]] = line[(at + 1)..];
        }
        return values;
    }

    /// <summary>The key of a named layout, from the same compiler the desktop uses.</summary>
    internal static ushort? KeyFor(Layout layout)
    {
        var context = xkb_context_new(0);
        if (context == IntPtr.Zero) return null;
        try
        {
            var names = new RuleNames { Layout = layout.Name, Variant = layout.Variant };
            var keymap = xkb_keymap_new_from_names(context, ref names, 0);
            if (keymap == IntPtr.Zero) return null;
            try
            {
                return FindKey(key => xkb_keymap_key_get_syms_by_level(keymap, (uint)(key + KeycodeOffset), 0, 0, out var syms) == 1
                    ? (uint)Marshal.ReadInt32(syms) : 0);
            }
            finally { xkb_keymap_unref(keymap); }
        }
        finally { xkb_context_unref(context); }
    }

    private static ushort? X11Key()
    {
        var display = XOpenDisplay(IntPtr.Zero);
        if (display == IntPtr.Zero) return null;
        try
        {
            const uint coreKeyboard = 0x100;
            var group = XkbGetState(display, coreKeyboard, out var state) == 0 ? state.Group : 0;
            return FindKey(key => (uint)XkbKeycodeToKeysym(display, (byte)(key + KeycodeOffset), group, 0));
        }
        finally { _ = XCloseDisplay(display); }
    }

    private static ushort? FindKey(Func<ushort, uint> keysym)
    {
        if (keysym(UInputPasteBackend.KeyV) == KeysymV) return UInputPasteBackend.KeyV;
        foreach (var key in LetterKeys)
            if (keysym(key) == KeysymV) return key;
        return null;
    }

    private static string? AskHelper(string name, params string[] arguments)
    {
        if (CommandClipboardBackend.FindExecutable(name) is not { } executable) return null;
        try
        {
            var result = ExternalProcessRunner.RunAsync(executable, arguments, null, CancellationToken.None,
                TimeSpan.FromMilliseconds(500), 64 * 1024).GetAwaiter().GetResult();
            return result.ExitCode == 0 ? Encoding.UTF8.GetString(result.Output) : null;
        }
        catch { return null; }
    }

    private static IEnumerable<ushort> Range(int first, int last) =>
        Enumerable.Range(first, last - first + 1).Select(key => (ushort)key);

    [GeneratedRegex(@"\('([^']*)',\s*'([^']*)'\)")] private static partial Regex InputSource();
    [GeneratedRegex(@"\((?:uint32 )?(\d+),?\)")] private static partial Regex Number();

    [StructLayout(LayoutKind.Sequential)]
    private struct RuleNames
    {
        [MarshalAs(UnmanagedType.LPUTF8Str)] public string? Rules;
        [MarshalAs(UnmanagedType.LPUTF8Str)] public string? Model;
        [MarshalAs(UnmanagedType.LPUTF8Str)] public string? Layout;
        [MarshalAs(UnmanagedType.LPUTF8Str)] public string? Variant;
        [MarshalAs(UnmanagedType.LPUTF8Str)] public string? Options;
    }

    /// <summary>XkbStateRec: only the effective group, its first byte, is read.</summary>
    [StructLayout(LayoutKind.Sequential, Size = 32)]
    private struct KeyboardState { public byte Group; }

    [DllImport("libxkbcommon.so.0")] private static extern IntPtr xkb_context_new(int flags);
    [DllImport("libxkbcommon.so.0")] private static extern void xkb_context_unref(IntPtr context);
    [DllImport("libxkbcommon.so.0")] private static extern IntPtr xkb_keymap_new_from_names(IntPtr context, ref RuleNames names, int flags);
    [DllImport("libxkbcommon.so.0")] private static extern void xkb_keymap_unref(IntPtr keymap);
    [DllImport("libxkbcommon.so.0")] private static extern int xkb_keymap_key_get_syms_by_level(IntPtr keymap, uint key, uint layout, uint level, out IntPtr syms);
    [DllImport("libX11.so.6")] private static extern IntPtr XOpenDisplay(IntPtr displayName);
    [DllImport("libX11.so.6")] private static extern int XCloseDisplay(IntPtr display);
    [DllImport("libX11.so.6")] private static extern int XkbGetState(IntPtr display, uint device, out KeyboardState state);
    [DllImport("libX11.so.6")] private static extern nint XkbKeycodeToKeysym(IntPtr display, byte keycode, int group, int level);
}
