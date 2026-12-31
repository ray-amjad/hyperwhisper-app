using System.Text;
using HyperWhisper.Linux.Platform.Injection;

namespace HyperWhisper.Linux.Platform.Desktop;

/// <summary>
/// The focused field and, in a browser, the site and tab, as the accessibility tree tells them. The
/// script gives a site by its host only: the rest of the address never leaves it. Nothing is read from a
/// password field, and at most <see cref="MaximumCharacters"/> characters come from any other one.
/// </summary>
internal sealed record AtSpiFieldContext(int ProcessId, string AppName, string WindowTitle)
{
    internal const int MaximumCharacters = 100;

    public bool WindowIsActive { get; init; }
    public string? ElementType { get; init; }
    public string? Content { get; init; }
    public string? BrowserHost { get; init; }
    public string? BrowserTabTitle { get; init; }

    /// <summary>Process and accessibility names of browsers. The script gets them as its argument.</summary>
    private static readonly string[] Browsers =
    [
        "firefox", "firefox-bin", "firefox-esr", "librewolf", "waterfox", "floorp", "zen", "zen-bin", "zen browser",
        "tor browser", "google chrome", "chrome", "google-chrome", "chromium", "chromium-browse", "chromium-browser",
        "brave", "brave browser", "brave-browser", "microsoft edge", "msedge", "microsoft-edge", "opera", "vivaldi",
        "vivaldi-bin", "epiphany", "web", "falkon", "konqueror", "thorium", "thorium-browser",
    ];

    /// <summary>"Inbox — Mozilla Firefox" is the tab "Inbox".</summary>
    private static readonly string[] BrowserSuffixes =
    [
        "Mozilla Firefox", "Firefox", "Google Chrome", "Chrome", "Chromium", "Brave", "Microsoft Edge", "Opera", "Vivaldi",
        "LibreWolf", "Zen Browser", "Web", "Falkon",
    ];

    internal static IReadOnlyList<string> Arguments { get; } = ["-c", Script, string.Join(',', Browsers), $"{MaximumCharacters}"];

    internal const string Script = AtSpiFocusScript.Prelude + """
import sys
from urllib.parse import urlsplit
BROWSERS=set(sys.argv[1].split(',')); LIMIT=int(sys.argv[2])
TYPES=[('Terminal',role('TERMINAL')),
    ('TextField',role('ENTRY','TEXT','PASSWORD_TEXT','EDITBAR','COMBO_BOX','SPIN_BUTTON','AUTOCOMPLETE')),
    ('WebContent',WEB),('Document',role('DOCUMENT_FRAME','DOCUMENT_TEXT','DOCUMENT_EMAIL','DOCUMENT_PRESENTATION')),
    ('Spreadsheet',role('DOCUMENT_SPREADSHEET','TABLE','TABLE_CELL','TREE_TABLE')),
    ('Button',role('PUSH_BUTTON','TOGGLE_BUTTON')),('ListItem',role('LIST_ITEM','TREE_ITEM')),('Text',role('LABEL','STATIC'))]
def element_type(node):
    if has(node,S.EDITABLE) and node.get_role() not in TYPES[0][1] | TYPES[4][1]: return 'TextField'
    for name,roles in TYPES:
        if node.get_role() in roles: return name
    return 'Other'
def content(node):
    if node.get_role() == R.PASSWORD_TEXT: return ''
    try:
        text=node.get_text_iface()
        if text is None: return ''
        for i in range(Atspi.Text.get_n_selections(text)):
            chosen=Atspi.Text.get_selection(text,i)
            if chosen.end_offset > chosen.start_offset:
                value=Atspi.Text.get_text(text,chosen.start_offset,min(chosen.end_offset,chosen.start_offset+LIMIT))
                return value+('...' if chosen.end_offset-chosen.start_offset > LIMIT else '')
        count=Atspi.Text.get_character_count(text)
        if count <= LIMIT: return Atspi.Text.get_text(text,0,count)
        end=Atspi.Text.get_caret_offset(text)
        end=count if end < 0 else max(LIMIT,min(end,count))
        value=Atspi.Text.get_text(text,end-LIMIT,end)
        return ('...' if end > LIMIT else '')+value+('...' if end < count else '')
    except Exception:
        return ''
def is_browser(node,name):
    names={name.lower()}
    try:
        with open('/proc/%d/comm' % node.get_process_id()) as comm: names.add(comm.read().strip().lower())
    except Exception:
        pass
    return bool(names & BROWSERS)
def shown_document(window):
    stack=[window]; seen=0
    while stack and seen < 400:
        node=stack.pop(); seen+=1
        try:
            if node.get_role() in WEB:
                if has(node,S.SHOWING): return node
                continue
            for i in range(node.get_child_count()-1,-1,-1):
                child=node.get_child_at_index(i)
                if child is not None: stack.append(child)
        except Exception:
            pass
    return None
def host(document):
    for name in ('DocURL','URI','URL'):
        try:
            value=Atspi.Document.get_document_attribute_value(document.get_document_iface(),name)
            found=urlsplit(value or '').hostname
            if found: return found[4:] if found.startswith('www.') else found
        except Exception:
            pass
    return ''
try:
    found=find_focused()
    if found is not None:
        node,path,window,active=found
        app=''
        try:
            app=node.get_application().get_name() or ''
        except Exception:
            pass
        site=tab=''
        if is_browser(node,app):
            document=web_document(node) or shown_document(window)
            if document is not None: site,tab=host(document),document.get_name() or ''
        print('CONTEXT|%s|%s|%s|%s|%s|%s|%s|%s' % (node.get_process_id(),enc(app),enc(window.get_name()),
            'ACTIVE' if active else 'INACTIVE',element_type(node),enc(content(node)),enc(site),enc(tab)))
        raise SystemExit(0)
except Exception:
    pass
print('UNAVAILABLE')
""";

    internal static AtSpiFieldContext? Parse(byte[] output)
    {
        var parts = Encoding.UTF8.GetString(output).Trim().Split('|');
        if (parts.Length is not (4 or 9) || parts[0] != "CONTEXT") return null;
        var context = new AtSpiFieldContext(int.TryParse(parts[1], out var pid) ? pid : 0,
            AtSpiFocusScript.Decode(parts[2]), AtSpiFocusScript.Decode(parts[3]));
        return parts.Length == 4 ? context : context with
        {
            WindowIsActive = parts[4] == "ACTIVE",
            ElementType = Value(parts[5]),
            Content = Value(AtSpiFocusScript.Decode(parts[6])),
            BrowserHost = Value(AtSpiFocusScript.Decode(parts[7])),
            BrowserTabTitle = Value(AtSpiFocusScript.Decode(parts[8])),
        };

        static string? Value(string text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }

    public static bool IsBrowser(string processName) => Browsers.Contains(processName.Trim(), StringComparer.OrdinalIgnoreCase);

    /// <summary>The tab part of a browser window title, or null when it does not end in a browser name.</summary>
    public static string? TabFromWindowTitle(string windowTitle)
    {
        foreach (var suffix in BrowserSuffixes)
            foreach (var separator in (string[])[" — ", " - ", " – "])
                if (windowTitle.EndsWith(separator + suffix, StringComparison.OrdinalIgnoreCase))
                    return windowTitle[..^(separator.Length + suffix.Length)].Trim();
        return null;
    }
}
