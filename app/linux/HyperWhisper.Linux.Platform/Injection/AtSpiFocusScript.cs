using System.Text;

namespace HyperWhisper.Linux.Platform.Injection;

/// <summary>What the focused accessible is for a paste.</summary>
internal enum FocusedFieldKind
{
    /// <summary>The app does not say. Pasted into as before.</summary>
    Unknown,
    /// <summary>An editable field.</summary>
    Text,
    /// <summary>A terminal widget, which pastes with Ctrl+Shift+V.</summary>
    Terminal,
    /// <summary>A control that takes no text, such as a button or a file icon.</summary>
    NoText,
}

/// <summary>
/// The python3 side of every AT-SPI question, so all of them agree on which element is focused.
/// Windows that report ACTIVE are searched first: an app in the background can keep an element marked
/// as focused, and the walk stops at the first one. A path starts at the app, not at the desktop, so
/// another app that opens or closes does not change it.
/// </summary>
internal static class AtSpiFocusScript
{
    internal const string Prelude = """
import base64,gi
gi.require_version('Atspi','2.0')
from gi.repository import Atspi
S=Atspi.StateType
R=Atspi.Role
def enc(value):
    return base64.b64encode((value or '').encode('utf-8','replace')).decode('ascii')
def has(node,state):
    try:
        return node.get_state_set().contains(state)
    except Exception:
        return False
def role(*names):
    return {getattr(R,name) for name in names if hasattr(R,name)}
WEB=role('DOCUMENT_WEB')
NOTEXT=role('PUSH_BUTTON','TOGGLE_BUTTON','PUSH_BUTTON_MENU','CHECK_BOX','RADIO_BUTTON','SWITCH','MENU','MENU_BAR',
    'MENU_ITEM','CHECK_MENU_ITEM','RADIO_MENU_ITEM','PAGE_TAB','PAGE_TAB_LIST','SLIDER','SCROLL_BAR','ICON','IMAGE',
    'LINK','LIST_ITEM','TREE_ITEM','DESKTOP_ICON')
def find_focused():
    frames=[]
    desktop=Atspi.get_desktop(0)
    for index in range(desktop.get_child_count()):
        try:
            app=desktop.get_child_at_index(index)
            for number in range(app.get_child_count()):
                window=app.get_child_at_index(number)
                if window is not None: frames.append((not has(window,S.ACTIVE),window,(number,)))
        except Exception:
            pass
    frames.sort(key=lambda frame: frame[0])
    seen=0
    for inactive,window,root in frames:
        stack=[(window,root)]
        while stack and seen < 10000:
            node,path=stack.pop(); seen+=1
            try:
                # GNOME Shell always calls its own empty window focused.
                if has(node,S.FOCUSED) and (path != root or not inactive): return node,path,window,not inactive
                for i in range(node.get_child_count()-1,-1,-1):
                    child=node.get_child_at_index(i)
                    if child is not None: stack.append((child,path+(i,)))
            except Exception:
                pass
    return None
def web_document(node):
    found=None
    for _ in range(200):
        if node is None: break
        try:
            if node.get_role() in WEB: found=node
            node=node.get_parent()
        except Exception:
            break
    return found
def field_kind(node):
    kind=node.get_role()
    if kind == R.TERMINAL: return 'TERMINAL'
    if has(node,S.EDITABLE): return 'TEXT'
    if kind in NOTEXT and web_document(node) is None: return 'NOTEXT'
    return 'UNKNOWN'

""";

    /// <summary>FOCUS|pid|path|SECURE or CLEAR|kind|ACTIVE or INACTIVE|base64 app name, or UNKNOWN.</summary>
    internal const string Focus = Prelude + """
try:
    found=find_focused()
    if found is not None:
        node,path,window,active=found
        app=''
        try:
            app=node.get_application().get_name()
        except Exception:
            pass
        print('FOCUS|%s|%s|%s|%s|%s|%s' % (node.get_process_id(),'.'.join(map(str,path)),
            'SECURE' if node.get_role() == R.PASSWORD_TEXT else 'CLEAR',field_kind(node),
            'ACTIVE' if active else 'INACTIVE',enc(app)))
        raise SystemExit(0)
except Exception:
    pass
print('UNKNOWN')
""";

    internal static AtSpiFocusInfo? ParseFocus(ReadOnlySpan<byte> output)
    {
        var parts = Encoding.UTF8.GetString(output).Trim().Split('|');
        if (parts.Length < 4 || parts[0] != "FOCUS") return null;
        var secure = parts[3] switch
        {
            "SECURE" => SecureFieldState.Secure,
            "CLEAR" => SecureFieldState.NotSecure,
            _ => SecureFieldState.Unknown,
        };
        var info = new AtSpiFocusInfo($"{parts[1]}:{parts[2]}", secure);
        if (parts.Length < 7) return info;
        return info with
        {
            Kind = parts[4] switch
            {
                "TEXT" => FocusedFieldKind.Text,
                "TERMINAL" => FocusedFieldKind.Terminal,
                "NOTEXT" => FocusedFieldKind.NoText,
                _ => FocusedFieldKind.Unknown,
            },
            WindowIsActive = parts[5] == "ACTIVE",
            ProcessId = int.TryParse(parts[1], out var pid) ? pid : 0,
            AppName = Decode(parts[6]),
        };
    }

    internal static string Decode(string value)
    {
        try { return Encoding.UTF8.GetString(Convert.FromBase64String(value)); } catch (FormatException) { return string.Empty; }
    }
}
