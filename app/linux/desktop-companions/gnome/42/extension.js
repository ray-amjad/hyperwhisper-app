const { Gio, GLib, Meta, Shell } = imports.gi;
const Main = imports.ui.main;
const IFACE = `<node><interface name="org.gnome.Shell.Extensions.HyperWhisper"><method name="GetActiveWindow"><arg type="s" direction="out"/></method><method name="ActivateProcess"><arg type="i" direction="in" name="pid"/><arg type="b" direction="out"/></method><method name="HoldEscape"><arg type="b" direction="out"/></method></interface></node>`;
function b64(value) { return GLib.base64_encode(new TextEncoder().encode(value || "")); }
class Companion {
    GetActiveWindow() { const win = global.display.focus_window; if (!win) return "UNAVAILABLE"; const pid = win.get_pid() || 0; const app = win.get_wm_class_instance() || win.get_wm_class() || ""; return `CONTEXT|${pid}|${b64(app)}|${b64(win.get_title() || "")}`; }
    // The window HyperWhisper was dictating into comes back. The first in the list was used last.
    ActivateProcess(pid) {
        const win = global.display.get_tab_list(Meta.TabList.NORMAL_ALL, null).find(item => item.get_pid() === pid);
        if (win) Main.activateWindow(win);
        return !!win;
    }
    // While a recording runs, Escape cancels it and must not reach the app in front as well. The hold
    // ends when the caller leaves the bus, so a crash cannot take the key from the desktop. The key
    // press itself is thrown away here: nothing is stored or sent.
    HoldEscapeAsync(_parameters, invocation) {
        this.releaseEscape();
        const action = global.display.grab_accelerator("Escape", Meta.KeyBindingFlags.NONE);
        const held = action !== Meta.KeyBindingAction.NONE;
        if (held) {
            Main.wm.allowKeybinding(Meta.external_binding_name_for_action(action), Shell.ActionMode.NORMAL);
            this._escape = action;
            this._caller = Gio.bus_watch_name_on_connection(Gio.DBus.session, invocation.get_sender(),
                Gio.BusNameWatcherFlags.NONE, null, () => this.releaseEscape());
        }
        invocation.return_value(new GLib.Variant("(b)", [held]));
    }
    releaseEscape() {
        if (this._caller) Gio.bus_unwatch_name(this._caller);
        if (this._escape) global.display.ungrab_accelerator(this._escape);
        this._caller = this._escape = 0;
    }
}
let exported = null; let owner = 0; let companion = null;
function init() {}
function enable() { companion = new Companion(); exported = Gio.DBusExportedObject.wrapJSObject(IFACE, companion); exported.export(Gio.DBus.session, "/org/gnome/Shell/Extensions/HyperWhisper"); owner = Gio.bus_own_name_on_connection(Gio.DBus.session, "org.gnome.Shell.Extensions.HyperWhisper", Gio.BusNameOwnerFlags.NONE, null, null); }
function disable() { if (owner) Gio.bus_unown_name(owner); owner = 0; if (exported) exported.unexport(); exported = null; companion?.releaseEscape(); companion = null; }
