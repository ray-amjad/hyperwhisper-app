using System.Diagnostics;
using HyperWhisper.Linux.Platform.Desktop;
using HyperWhisper.Linux.Platform.Injection;
using HyperWhisper.Platform.Abstractions;

namespace HyperWhisper.Linux.Platform.Input;

/// <summary>Keeps Escape from the app in front while it cancels a recording. False gives it back.</summary>
internal interface IEscapeHold : IDisposable
{
    void Set(bool held);
}

/// <summary>
/// The evdev reader sees keys, but cannot keep them from others. On Wayland only the desktop can, so it
/// is asked to give Escape a binding that does nothing for as long as the recording may be cancelled.
/// A small helper process holds that binding and takes it back when its input closes, which also
/// happens when this process dies. So a crash cannot leave the desktop without its Escape key.
/// </summary>
internal sealed class SessionEscapeHold : IEscapeHold
{
    private readonly IReadOnlyList<string> _command;
    private readonly object _gate = new();
    private Task _tail = Task.CompletedTask;
    private Process? _helper;
    private bool _held;
    private bool _disposed;

    internal SessionEscapeHold(IReadOnlyList<string> command) => _command = command;

    /// <summary>Null on a desktop with no known way to do this. There Escape cancels and also reaches the app.</summary>
    public static SessionEscapeHold? ForSession()
    {
        if (Set("HYPRLAND_INSTANCE_SIGNATURE") && CommandClipboardBackend.FindExecutable("hyprctl") is { } hyprctl)
            return new(["/bin/sh", "-c", HyprlandScript, "sh", hyprctl]);
        if (Set("SWAYSOCK") && CommandClipboardBackend.FindExecutable("swaymsg") is { } swaymsg)
            return new(["/bin/sh", "-c", SwayScript, "sh", swaymsg]);
        if ((Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP") ?? string.Empty).Contains("GNOME", StringComparison.OrdinalIgnoreCase)
            && CommandClipboardBackend.FindExecutable("python3") is { } python)
            return new([python, "-c", GnomeScript]);
        return null;

        static bool Set(string name) => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name));
    }

    // Both scripts leave a binding of the user's own alone, and ignore the signals that end the app, so
    // that the last line always runs.
    internal const string SwayScript = """
trap '' HUP INT TERM
"$1" -t get_binding_state | grep -q '"default"' || exit 0
"$1" -t get_config | grep -Eq '(^|\\n|")[[:space:]]*bind(sym|code) +(--[a-z-]+ +)*Escape( |$)' && exit 0
"$1" bindsym Escape nop >/dev/null || exit 0
cat >/dev/null
"$1" unbindsym Escape >/dev/null
""";

    internal const string HyprlandScript = """
trap '' HUP INT TERM
"$1" binds | grep -Eiq '^[[:space:]]*key: escape$' && exit 0
"$1" keyword bind ',Escape,exec,true' >/dev/null || exit 0
cat >/dev/null
"$1" keyword unbind ',Escape' >/dev/null
""";

    /// <summary>The companion extension gives Escape back when this process leaves the session bus.</summary>
    private const string GnomeScript = $"""
import sys
from gi.repository import Gio
name='{LinuxApplicationContextProvider.GnomeBusName}'
bus=Gio.bus_get_sync(Gio.BusType.SESSION,None)
bus.call_sync(name,'/org/gnome/Shell/Extensions/HyperWhisper',name,'HoldEscape',None,None,
    Gio.DBusCallFlags.NO_AUTO_START,1000,None)
sys.stdin.read()
""";

    public void Set(bool held)
    {
        lock (_gate)
        {
            if (_disposed || _held == held) return;
            Queue(held);
        }
    }

    /// <summary>Done once every change so far has reached the desktop.</summary>
    internal Task Settled { get { lock (_gate) return _tail; } }

    // One after another, away from the UI: a late release must not take the key from the next recording.
    private void Queue(bool held)
    {
        _held = held;
        _tail = _tail.ContinueWith(_ => { if (held) Start(); else Stop(); },
            CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    private void Start()
    {
        var info = new ProcessStartInfo(_command[0])
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
        };
        foreach (var argument in _command.Skip(1)) info.ArgumentList.Add(argument);
        try
        {
            _helper = Process.Start(info);
            _helper?.BeginOutputReadLine();
            _helper?.BeginErrorReadLine();
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException) { }
    }

    private void Stop()
    {
        if (_helper is not { } helper) return;
        _helper = null;
        using (helper)
        {
            try { helper.StandardInput.Close(); }
            catch (IOException) { }
            helper.WaitForExit(TimeSpan.FromSeconds(2));
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            if (_held) Queue(false);
        }
    }

    /// <summary>Only bare Escape, the cancel key as it ships, is one other apps act on all the time.</summary>
    internal static bool IsNeededFor(IEnumerable<NamedShortcut> shortcuts) => shortcuts.Any(shortcut =>
        shortcut is { Name: LinuxInteractionCoordinator.SessionCancelActionName, Shortcut.Modifiers: ShortcutModifiers.None }
        && string.Equals(shortcut.Shortcut.Key.Value, "Escape", StringComparison.OrdinalIgnoreCase));
}
