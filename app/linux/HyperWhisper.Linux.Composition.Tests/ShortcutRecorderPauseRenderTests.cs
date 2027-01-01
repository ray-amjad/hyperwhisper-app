using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Input;
using HyperWhisper.PortableApplication.ViewModels;

// Issue #3297, on a real X server. While a shortcut recorder box has focus the app must hold no
// grab: a grabbed chord fires instead of reaching the box. A second X client tries to take the same
// chord, which the server refuses only while the app holds it. The box itself is then driven key by
// key: a refused Ctrl+Shift+F9 must not leave its Ctrl+Shift prefix behind.
static class ShortcutRecorderPauseRenderTests
{
    public const string ProbeArgument = "--probe-shortcut-recorder-pause";

    public const string MissedActivationArgument = "--probe-shortcut-recorder-missed-activation";

    public static async Task RunAsync()
    {
        await XvfbProbe.RunAsync(ProbeArgument, "the #3297 shortcut recorder probe", "en", "1440x900");
        await XvfbProbe.RunAsync(MissedActivationArgument, "the #3297 probe with no Activated event", "en", "1440x900");
    }

    private const uint Shift = 1, Control = 4, Alt = 8;
    private const uint ControlKey = 0xffe3, F9Key = 0xffc6, F10Key = 0xffc7;

    /// <summary>
    /// With <paramref name="missedActivation"/> Avalonia never learns that the window is active: a window
    /// manager says it publishes the active window, and its value never changes. A real launch gets there
    /// when the value left by the last closed window is, by chance, the new window's own id.
    /// </summary>
    public static int RunProbe(bool missedActivation)
    {
        using var other = new OtherClient();
        if (missedActivation) other.PublishAsSilentWindowManager();
        return MainWindowProbe.Run(probe => RunAsync(probe, other, missedActivation));
    }

    private static async Task RunAsync(MainWindowProbeContext probe, OtherClient other, bool missedActivation)
    {
        var settings = probe.Shell.Settings;
        // Toggle keeps the default Ctrl+Alt; push-to-talk has its own X connection and grab.
        settings.PushToTalkMode = "CustomShortcut";
        settings.PushToTalkShortcutModifiers = "Control, Shift";
        settings.PushToTalkShortcutKey = "F9";
        probe.GoTo("shortcuts");
        await MainWindowProbeContext.Settle(900);
        Live("page open", toggle: true, pushToTalk: true);

        var ours = probe.Window.TryGetPlatformHandle()!.Handle;
        other.MoveKeyboard(ours);
        await MainWindowProbeContext.Settle();
        probe.Expect("Avalonia knows the window is active", probe.Window.IsActive, !missedActivation);
        Live("window has the keyboard, no box focused", toggle: true, pushToTalk: true);
        var box = probe.Named<TextBox>("SettingsToggleKey");
        box.Focus();
        await MainWindowProbeContext.Settle();
        Live("box focused", toggle: false, pushToTalk: false);

        // Another window takes the keyboard: the box keeps its focus inside ours, and our shortcuts work.
        other.MoveKeyboard(IntPtr.Zero);
        await MainWindowProbeContext.Settle();
        Live("another window active", toggle: true, pushToTalk: true);
        other.MoveKeyboard(ours);
        await MainWindowProbeContext.Settle();
        Live("window active again", toggle: false, pushToTalk: false);
        probe.Window.Hide();
        await MainWindowProbeContext.Settle();
        Live("window hidden", toggle: true, pushToTalk: true);
        probe.Window.Show();
        await MainWindowProbeContext.Settle();
        Live("window shown without the keyboard", toggle: true, pushToTalk: true);
        other.MoveKeyboard(ours);
        box.Focus();
        await MainWindowProbeContext.Settle();
        Live("window shown, box focused", toggle: false, pushToTalk: false);

        // Push-to-talk's own chord, pressed in the Toggle box.
        Press(box, Key.LeftCtrl); Press(box, Key.LeftShift, KeyModifiers.Control);
        await MainWindowProbeContext.Settle(900);
        Press(box, Key.F9, KeyModifiers.Control | KeyModifiers.Shift);
        Release(box, Key.F9, Key.LeftShift, Key.LeftCtrl);
        await MainWindowProbeContext.Settle(900);
        probe.Expect("Ctrl+Shift+F9 refused: toggle", settings.ToggleShortcutDisplay, "Ctrl+Alt");
        probe.Expect("Ctrl+Shift+F9 refused: box", box.Text, "Ctrl+Alt");
        probe.Expect("Ctrl+Shift+F9 refused: message", probe.Named<TextBlock>("SettingsToggleKeyError").Text,
            "This shortcut is already used for Push to Talk (Ctrl+Shift+F9)");

        probe.Named<TextBox>("SettingsCancelKey").Focus();
        probe.Expect("leaving the refused box clears its message", probe.Named<TextBlock>("SettingsToggleKeyError").IsVisible, false);
        probe.Expect("leaving the refused box clears its border", box.Classes.Contains("error"), false);
        box.Focus();

        // A free chord is taken and saved, and stays off until the box loses focus.
        Press(box, Key.LeftCtrl); Press(box, Key.F10, KeyModifiers.Control); Release(box, Key.F10, Key.LeftCtrl);
        await MainWindowProbeContext.Settle(900);
        probe.Expect("Ctrl+F10 recorded: toggle", settings.ToggleShortcutDisplay, "Ctrl+F10");
        probe.Expect("Ctrl+F10 recorded, box focused: live", other.IsTaken(F10Key, Control), false);
        probe.Named<TextBox>("SettingsCancelKey").Focus();
        await MainWindowProbeContext.Settle();
        probe.Expect("next box focused: Ctrl+F10 live", other.IsTaken(F10Key, Control), false);
        probe.Named<ComboBox>("SettingsPushToTalkMode").Focus();
        await MainWindowProbeContext.Settle();
        probe.Expect("box left: Ctrl+F10 live", other.IsTaken(F10Key, Control), true);
        Live("box left", toggle: false, pushToTalk: true);

        // A modifier-only chord, the shipped default's shape, is recorded when the keys come up.
        box.Focus();
        Press(box, Key.LeftCtrl); Press(box, Key.LeftAlt, KeyModifiers.Control);
        probe.Expect("Ctrl+Alt still held: toggle", settings.ToggleShortcutDisplay, "Ctrl+F10");
        Release(box, Key.LeftCtrl, Key.LeftAlt);
        probe.Expect("Ctrl+Alt released: toggle", settings.ToggleShortcutDisplay, "Ctrl+Alt");
        Press(box, Key.LeftCtrl); Release(box, Key.LeftCtrl);
        probe.Expect("a lone Ctrl: toggle", settings.ToggleShortcutDisplay, "Ctrl+Alt");
        probe.Expect("a lone Ctrl: message shown", probe.Named<TextBlock>("SettingsToggleKeyError").IsVisible, true);
        await MainWindowProbeContext.Settle(900);

        // Leaving the page with the box still focused brings the shortcuts back too.
        probe.GoTo("home");
        await MainWindowProbeContext.Settle();
        Live("page left", toggle: true, pushToTalk: true);

        void Live(string step, bool toggle, bool pushToTalk)
        {
            probe.Expect($"{step}: Ctrl+Alt live", other.IsTaken(ControlKey, Alt), toggle);
            probe.Expect($"{step}: Ctrl+Shift+F9 live", other.IsTaken(F9Key, Control | Shift), pushToTalk);
        }
    }

    private static void Press(TextBox box, Key key, KeyModifiers modifiers = KeyModifiers.None) => box.RaiseEvent(
        new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, KeyModifiers = modifiers });

    private static void Release(TextBox box, params Key[] keys)
    {
        foreach (var key in keys) box.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyUpEvent, Key = key });
    }

    /// <summary>Another program on the same display that wants a chord for itself.</summary>
    private sealed class OtherClient : IDisposable
    {
        private readonly IntPtr _display = XOpenDisplay(IntPtr.Zero);

        /// <summary>True while someone else holds the grab for this chord.</summary>
        public bool IsTaken(uint keysym, uint modifiers)
        {
            var refused = false;
            XErrorHandler handler = (_, _) => { refused = true; return 0; };
            var root = XDefaultRootWindow(_display);
            var key = XKeysymToKeycode(_display, keysym);
            var previous = XSetErrorHandler(Marshal.GetFunctionPointerForDelegate(handler));
            try
            {
                XGrabKey(_display, key, modifiers, root, false, 1, 1);
                XSync(_display, false);
                if (!refused) XUngrabKey(_display, key, modifiers, root);
                XSync(_display, false);
            }
            finally { XSetErrorHandler(previous); GC.KeepAlive(handler); }
            return refused;
        }

        /// <summary>What a window manager does on a switch: gives the keyboard to this window, or (zero) to none.</summary>
        public void MoveKeyboard(IntPtr window) { XSetInputFocus(_display, window, 0, 0); XSync(_display, false); }

        /// <summary>Claims to publish _NET_ACTIVE_WINDOW and then never writes it.</summary>
        public void PublishAsSilentWindowManager()
        {
            const int xaAtom = 4, xaWindow = 33;
            var root = XDefaultRootWindow(_display);
            var window = XCreateSimpleWindow(_display, root, 0, 0, 1, 1, 0, 0, 0);
            var check = XInternAtom(_display, "_NET_SUPPORTING_WM_CHECK", false);
            foreach (var target in (IntPtr[])[window, root])
                XChangeProperty(_display, target, check, xaWindow, 32, 0, ref window, 1);
            var active = XInternAtom(_display, "_NET_ACTIVE_WINDOW", false);
            XChangeProperty(_display, root, XInternAtom(_display, "_NET_SUPPORTED", false), xaAtom, 32, 0, ref active, 1);
            XSync(_display, false);
        }

        public void Dispose() => XCloseDisplay(_display);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int XErrorHandler(IntPtr display, IntPtr error);
        [DllImport("libX11.so.6")] private static extern IntPtr XOpenDisplay(IntPtr name);
        [DllImport("libX11.so.6")] private static extern IntPtr XDefaultRootWindow(IntPtr display);
        [DllImport("libX11.so.6")] private static extern byte XKeysymToKeycode(IntPtr display, nuint keysym);
        [DllImport("libX11.so.6")] private static extern int XGrabKey(IntPtr display, int key, uint modifiers, IntPtr window, [MarshalAs(UnmanagedType.Bool)] bool ownerEvents, int pointerMode, int keyboardMode);
        [DllImport("libX11.so.6")] private static extern int XUngrabKey(IntPtr display, int key, uint modifiers, IntPtr window);
        [DllImport("libX11.so.6")] private static extern IntPtr XInternAtom(IntPtr display, string name, [MarshalAs(UnmanagedType.Bool)] bool onlyIfExists);
        [DllImport("libX11.so.6")] private static extern IntPtr XCreateSimpleWindow(IntPtr display, IntPtr parent, int x, int y, uint width, uint height, uint borderWidth, nuint border, nuint background);
        [DllImport("libX11.so.6")] private static extern int XChangeProperty(IntPtr display, IntPtr window, IntPtr property, IntPtr type, int format, int mode, ref IntPtr data, int count);
        [DllImport("libX11.so.6")] private static extern int XSetInputFocus(IntPtr display, IntPtr window, int revertTo, nuint time);
        [DllImport("libX11.so.6")] private static extern int XSync(IntPtr display, [MarshalAs(UnmanagedType.Bool)] bool discard);
        [DllImport("libX11.so.6")] private static extern int XCloseDisplay(IntPtr display);
        [DllImport("libX11.so.6")] private static extern IntPtr XSetErrorHandler(IntPtr handler);
    }
}
