#!/usr/bin/python3
"""Minimal StatusNotifierItem bridge with a closed, content-free action protocol."""

import base64
import json
import os
import stat
import sys
import unicodedata

import gi

gi.require_version("Gio", "2.0")
from gi.repository import Gio, GLib


ITEM_XML = """<node><interface name='org.kde.StatusNotifierItem'>
<method name='Activate'><arg type='i' direction='in'/><arg type='i' direction='in'/></method>
<method name='SecondaryActivate'><arg type='i' direction='in'/><arg type='i' direction='in'/></method>
<method name='ContextMenu'><arg type='i' direction='in'/><arg type='i' direction='in'/></method>
<method name='Scroll'><arg type='i' direction='in'/><arg type='s' direction='in'/></method>
<property name='Category' type='s' access='read'/><property name='Id' type='s' access='read'/>
<property name='Title' type='s' access='read'/><property name='Status' type='s' access='read'/>
<property name='IconName' type='s' access='read'/><property name='Menu' type='o' access='read'/>
<property name='ItemIsMenu' type='b' access='read'/>
<property name='IconPixmap' type='a(iiay)' access='read'/><property name='ToolTip' type='(sa(iiay)ss)' access='read'/>
<signal name='NewTitle'/><signal name='NewIcon'/><signal name='NewToolTip'/></interface></node>"""
MENU_XML = """<node><interface name='com.canonical.dbusmenu'>
<method name='GetLayout'><arg type='i' direction='in'/><arg type='i' direction='in'/><arg type='as' direction='in'/><arg type='u' direction='out'/><arg type='(ia{sv}av)' direction='out'/></method>
<method name='Event'><arg type='i' direction='in'/><arg type='s' direction='in'/><arg type='v' direction='in'/><arg type='u' direction='in'/></method>
<method name='GetGroupProperties'><arg type='ai' direction='in'/><arg type='as' direction='in'/><arg type='a(ia{sv})' direction='out'/></method>
<method name='EventGroup'><arg type='a(isvu)' direction='in'/><arg type='ai' direction='out'/></method>
<method name='AboutToShow'><arg type='i' direction='in'/><arg type='b' direction='out'/></method>
<method name='AboutToShowGroup'><arg type='ai' direction='in'/><arg type='ai' direction='out'/><arg type='ai' direction='out'/></method>
<signal name='LayoutUpdated'><arg type='u'/><arg type='i'/></signal>
<property name='Version' type='u' access='read'/><property name='TextDirection' type='s' access='read'/><property name='Status' type='s' access='read'/></interface></node>"""

# IDs and output tokens are compile-time constants. D-Bus event data, menu labels,
# coordinates, and caller identity are never forwarded to the application.
ACTIONS = {
    1: "record-start",
    2: "record-stop",
    5: "history",
    6: "settings",
    17: "help",
    18: "support",
    19: "feedback",
    21: "modes",
    22: "show",
    23: "hide",
    25: "quit",
}

# English, by catalog key, until the application sends its own language in its first
# status line. Every key here is one the application translates and sends.
TRAY_CATALOG = {
    "menu.microphone": "Microphone",
    "home.gettingStarted.recording.title": "Start Recording", "menu.recording.stop": "Stop Recording",
    "sidebar.history": "History", "sidebar.settings": "Settings", "menu.select.mode": "Select Mode",
    "menu.mode.none": "No modes available", "menu.mode.unnamed": "Unnamed", "menu.mode.more": "More...",
    "menu.transcribe.file": "Transcribe File", "settings.resources.help.center": "Help Center",
    "settings.resources.contact.support": "Contact Support", "settings.resources.feedback": "Send Feedback",
    "settings.api.show": "Show", "settings.api.hide": "Hide", "common.quit": "Quit",
    "menu.bar.state.recording": "Recording", "menu.bar.state.processing": "Processing",
}


class Status:
    """What the application last said about itself: its language, what it is doing, the
    record shortcut and its version."""

    def __init__(self):
        self.labels = TRAY_CATALOG
        self.rtl = False
        self.activity = None
        self.shortcut = ""
        self.version = ""
        self.icon = None

    def apply(self, message):
        labels, activity = message.get("labels"), message.get("activity")
        shortcut, version, icon = message.get("shortcut"), message.get("version"), message.get("icon")
        if type(labels) is not dict or activity not in ("idle", "recording", "processing"):
            return False
        if type(message.get("rtl")) is not bool or type(shortcut) is not str or type(version) is not str:
            return False
        if icon is not None:
            icon = decode_icon(icon)
            if icon is None:
                return False
        self.labels = {key: clean(labels[key]) if type(labels.get(key)) is str and labels[key].strip() else text
                       for key, text in TRAY_CATALOG.items()}
        self.rtl, self.activity, self.icon = message["rtl"], activity, icon
        self.shortcut, self.version = clean(shortcut), clean(version)
        return True

    @property
    def title(self):
        if self.activity not in ("recording", "processing"):
            return "HyperWhisper"
        return "HyperWhisper - " + self.labels["menu.bar.state." + self.activity]


def decode_icon(icon):
    """{"size":<int>,"argb":<base64>}, 32-bit ARGB rows in network order, or None."""
    if type(icon) is not dict or type(icon.get("argb")) is not str:
        return None
    size = icon.get("size")
    try:
        pixels = base64.b64decode(icon["argb"], validate=True)
    except ValueError:
        return None
    if type(size) is not int or not 1 <= size <= 64 or len(pixels) != size * size * 4:
        return None
    return (size, size, pixels)


def label(key):
    # dbusmenu reads a single underscore as a mnemonic marker.
    return STATUS.labels[key].replace("_", "__")


def emit(action):
    if action in ACTIONS.values():
        print("ACTION|" + action, flush=True)


def item_call(_conn, _sender, _path, _iface, method, _params, invocation):
    if method == "Activate":
        emit("show")
    elif method == "SecondaryActivate":
        emit("hide")
    invocation.return_value(None)


def item_property(_conn, _sender, _path, _iface, prop):
    # An icon name wins over a pixmap on every host, so it is empty while the red icon shows.
    pixmap = [STATUS.icon] if STATUS.icon is not None else []
    name = "" if pixmap else "hyperwhisper"
    values = {
        "Category": "ApplicationStatus",
        "Id": "hyperwhisper",
        "Title": STATUS.title,
        "Status": "Active",
        "IconName": name,
        "IconPixmap": pixmap,
        "ToolTip": (name, pixmap, STATUS.title, ""),
        "Menu": "/Menu",
        "ItemIsMenu": False,
    }
    signature = {"Menu": "o", "ItemIsMenu": "b", "IconPixmap": "a(iiay)", "ToolTip": "(sa(iiay)ss)"}.get(prop, "s")
    return GLib.Variant(signature, values[prop])


def properties(label=None, separator=False, children=False, enabled=True, toggle=None, visible=None):
    if separator:
        return {"type": GLib.Variant("s", "separator")}
    result = {}
    if label is not None:
        result.update({"label": GLib.Variant("s", label), "enabled": GLib.Variant("b", enabled)})
    if children:
        result["children-display"] = GLib.Variant("s", "submenu")
    if toggle is not None:
        result.update({"toggle-type": GLib.Variant("s", "radio"), "toggle-state": GLib.Variant("i", 1 if toggle else 0)})
    if visible is not None:
        result["visible"] = GLib.Variant("b", visible)
    return result


def node(item_id, label=None, children=None, separator=False, enabled=True, toggle=None, visible=None):
    return (item_id, properties(label, separator, bool(children), enabled, toggle, visible), children or [])


def layout_value(item, depth=-1):
    """The (ia{sv}av) for one item, down to the recursionDepth the host asked for:
    -1 is everything, 0 the item alone (KDE asks for 1 and fetches each submenu itself)."""
    item_id, props, children = item
    if depth == 0:
        return (item_id, props, [])
    below = depth - 1 if depth > 0 else -1
    return (item_id, props, [GLib.Variant("(ia{sv}av)", layout_value(child, below)) for child in children])


def served_submenus(item, depth=-1):
    """Ids whose children a GetLayout of this depth put in front of the host."""
    item_id, _props, children = item
    if depth == 0 or not children:
        return []
    below = depth - 1 if depth > 0 else -1
    ids = [item_id]
    for child in children:
        ids += served_submenus(child, below)
    return ids


def item_properties(item):
    item_id, props, children = item
    table = {item_id: props}
    for child in children:
        table.update(item_properties(child))
    return table


def find_item(item, item_id):
    if item[0] == item_id:
        return item
    for child in item[2]:
        found = find_item(child, item_id)
        if found is not None:
            return found
    return None


# Lists pushed by the application on stdin, one JSON object per line. The modes:
#   {"v":1,"generation":<int>,"active":<int>,"enabled":<bool>,"more":<bool>,"modes":[<str>,...]}
# and the microphones, whose first row is "Default", whose second is the saved but
# unplugged device when "missing" is true, and whose other rows are the connected devices:
#   {"v":1,"menu":"microphones","generation":<int>,"active":<int>,"enabled":<bool>,"missing":<bool>,"rows":[<str>,...]}
# The status names what the application is doing, in its own language; "labels" has a text
# for each key of TRAY_CATALOG, and "icon" is the red icon, only while recording:
#   {"v":1,"menu":"status","activity":"idle"|"recording"|"processing","rtl":<bool>,"shortcut":<str>,
#    "version":<str>,"labels":{<key>:<str>,...},"icon":{"size":<int>,"argb":<base64>}|null}
# This is the ONLY input the helper reads, and it is output-only from the user's
# point of view: names become dbusmenu labels on the user's own desktop. Nothing
# from here, and nothing from D-Bus, is ever echoed back to the application. A
# click on a row emits the closed token "mode-select|<generation>|<index>",
# "file-mode-select|<generation>|<index>" or "microphone-select|<generation>|<index>", two bounded integers the application
# resolves against the list it sent.
MAXIMUM_INPUT_LINE = 65536
MAXIMUM_MODES = 51            # the app's 50-row cap plus the active mode past it
MAXIMUM_MICROPHONES = 53      # Default, the unplugged one, 50 devices and the selected one past them
MAXIMUM_LABEL_LENGTH = 60     # MenuItemText.MaxLength on Windows
MAXIMUM_GENERATION = 2 ** 31 - 1
ELLIPSIS = "…"
KEPT_FORMAT_CHARACTERS = {"‌", "‍"}  # ZWNJ/ZWJ: Persian words and emoji sequences
HANGUL_FILLERS = {"\u115f", "\u1160", "\u3164", "\uffa0"}  # default-ignorable letters that draw nothing
# Variation selectors (FE00-FE0F and the supplementary E0100-E01EF) and tags (E0000-E007F) included.
INVISIBLE_CHARACTERS = (KEPT_FORMAT_CHARACTERS | {" ", "\u034f"} | {chr(c) for c in range(0xFE00, 0xFE10)}
                        | {chr(c) for c in range(0xE0000, 0xE0080)} | {chr(c) for c in range(0xE0100, 0xE01F0)})
MICROPHONE_ID = 8
SELECT_MODE_ID = 12
TRANSCRIBE_FILE_ID = 14
# Disjoint, so a row id of one list is never a live row of the other.
MODE_ROW_IDS = (1000, 2 ** 29 - 1)
FILE_ROW_IDS = (2 ** 29, 2 ** 30 - 1)
MICROPHONE_ROW_IDS = (2 ** 30, 2 ** 31 - 1)


def clean(name):
    """One bounded line. Control, separator, bidi-override and other format characters
    go, and whitespace runs collapse. A text that draws nothing is empty."""
    kept = []
    for character in name:
        category = unicodedata.category(character)
        if character.isspace() or category in ("Cc", "Zl", "Zp"):
            kept.append(" ")
        elif (category in ("Cf", "Cs", "Co", "Cn") and character not in KEPT_FORMAT_CHARACTERS
              or character in HANGUL_FILLERS):
            continue
        else:
            kept.append(character)
    text = " ".join("".join(kept).split())
    # Joiners and variation selectors alone draw nothing: an empty row is "Unnamed".
    if all(character in INVISIBLE_CHARACTERS for character in text):
        return ""
    if len(text) > MAXIMUM_LABEL_LENGTH:
        text = text[:MAXIMUM_LABEL_LENGTH].rstrip() + ELLIPSIS
    return text


def row_label(name):
    """A row's label; '_' is doubled because dbusmenu reads a single underscore as a
    mnemonic marker."""
    return clean(name).replace("_", "__") or label("menu.mode.unnamed")


def parse_message(line):
    """The JSON object of one line, or None."""
    try:
        message = json.loads(line)
    except (ValueError, RecursionError):
        return None
    if type(message) is not dict or message.get("v") != 1:
        return None
    return message


def parse_rows(message, key, maximum):
    """The fields both lists share: a validated (generation, active, enabled, labels), or None."""
    generation, active = message.get("generation"), message.get("active")
    enabled, rows = message.get("enabled"), message.get(key)
    if type(generation) is not int or not 0 <= generation <= MAXIMUM_GENERATION:
        return None
    if type(enabled) is not bool:
        return None
    if type(rows) is not list or len(rows) > maximum or any(type(row) is not str for row in rows):
        return None
    if type(active) is not int or not -1 <= active < len(rows):
        return None
    return generation, active, enabled, [row_label(row) for row in rows]


class RowMenu:
    """A submenu whose rows the application pushes. Its nodes are built once per pushed
    list, so a change to the other list never re-ids the rows of a menu the user has open."""

    def __init__(self, id_range):
        self.first_id, self.last_id = id_range
        self.next_row_id = self.first_id
        self.generation = None
        self.active = -1
        self.enabled = False
        self.labels = []
        self.rows = {}  # dbusmenu id -> index, for the current layout only
        self.nodes = []

    def allocate_row_ids(self):
        # Fresh ids per layout, so a click a desktop host sends against a menu it
        # fetched before the last update matches nothing instead of the row that
        # now sits at the same position.
        if self.next_row_id + len(self.labels) > self.last_id:
            self.next_row_id = self.first_id
        ids = list(range(self.next_row_id, self.next_row_id + len(self.labels)))
        self.next_row_id += max(len(self.labels), 1)
        self.rows = {item_id: index for index, item_id in enumerate(ids)}
        return ids

    def row_enabled(self, _index):
        return self.enabled

    def row_nodes(self):
        return [node(item_id, text, enabled=self.row_enabled(index), toggle=index == self.active)
                for index, (item_id, text) in enumerate(zip(self.allocate_row_ids(), self.labels))]

    def clicked_index(self, item_id):
        index = self.rows.get(item_id)
        return index if index is not None and self.row_enabled(index) else None


class ModeMenu(RowMenu):
    def __init__(self):
        super().__init__(MODE_ROW_IDS)
        self.nodes = self.build(False)

    def apply(self, message):
        parsed, more = parse_rows(message, "modes", MAXIMUM_MODES), message.get("more")
        if parsed is None or type(more) is not bool:
            return False
        self.generation, self.active, self.enabled, self.labels = parsed
        self.nodes = self.build(more)
        return True

    def build(self, more):
        rows = self.row_nodes()
        if not rows:
            return [node(16, label("menu.mode.none"), enabled=False)]
        if more:
            rows += [node(4, separator=True), node(21, label("menu.mode.more"))]
        return rows

    def token(self, item_id):
        index = self.clicked_index(item_id)
        return None if index is None else "mode-select|%d|%d" % (self.generation, index)


class FileMenu(RowMenu):
    """Transcribe File: the same modes, each asking for a file to transcribe with it."""

    def __init__(self):
        super().__init__(FILE_ROW_IDS)
        self.nodes = [node(27, label("menu.mode.none"), enabled=False)]

    def apply(self, message):
        parsed = parse_rows(message, "modes", MAXIMUM_MODES)
        if parsed is None:
            return False
        self.generation, _active, self.enabled, self.labels = parsed
        self.nodes = ([node(item_id, text, enabled=self.enabled)
                       for item_id, text in zip(self.allocate_row_ids(), self.labels)]
                      or [node(27, label("menu.mode.none"), enabled=False)])
        return True

    def token(self, item_id):
        index = self.clicked_index(item_id)
        return None if index is None else "file-mode-select|%d|%d" % (self.generation, index)


class MicrophoneMenu(RowMenu):
    def __init__(self):
        super().__init__(MICROPHONE_ROW_IDS)
        self.missing = False

    @property
    def published(self):
        return self.generation is not None

    def apply(self, message):
        parsed, missing = parse_rows(message, "rows", MAXIMUM_MICROPHONES), message.get("missing")
        # "Default" is always there, and the unplugged device is always the row after it.
        if parsed is None or type(missing) is not bool or len(parsed[3]) < (2 if missing else 1):
            return False
        self.generation, self.active, self.enabled, self.labels = parsed
        self.missing = missing
        rows = self.row_nodes()
        head = 2 if missing else 1
        separator = [node(10, separator=True)] if len(rows) > head else []
        self.nodes = rows[:head] + separator + rows[head:]
        return True

    def row_enabled(self, index):
        return self.enabled and not (self.missing and index == 1)

    def token(self, item_id):
        index = self.clicked_index(item_id)
        return None if index is None else "microphone-select|%d|%d" % (self.generation, index)


STATUS = Status()
MODES = ModeMenu()
FILES = FileMenu()
MICROPHONES = MicrophoneMenu()


def microphone_item():
    """The Microphone submenu, hidden until the application has sent a list: there is
    nothing true to show in it before that. It is a submenu from the start and always
    states "visible", because hosts (KDE, the GNOME extension) update the properties a
    layout names on an item they already built, but never turn a plain item into a submenu
    or reset a property that went away."""
    props = properties(label("menu.microphone"), children=True, visible=MICROPHONES.published)
    return (MICROPHONE_ID, props, MICROPHONES.nodes)


def record_items():
    """Start or Stop, whichever applies, with the shortcut that does the same. Both show
    until the application has said what it is doing."""
    def text(key):
        shortcut = " (%s)" % STATUS.shortcut.replace("_", "__") if STATUS.shortcut else ""
        return label(key) + shortcut

    recording = STATUS.activity == "recording"
    return [
        node(1, text("home.gettingStarted.recording.title"), enabled=STATUS.activity != "processing", visible=not recording),
        node(2, text("menu.recording.stop"), visible=recording or STATUS.activity is None),
    ]


def menu_layout():
    children = [
        *record_items(),
        node(3, separator=True),
        node(5, label("sidebar.history")),
        node(6, label("sidebar.settings")),
        node(7, separator=True),
        microphone_item(),
        node(SELECT_MODE_ID, label("menu.select.mode"), MODES.nodes),
        node(TRANSCRIBE_FILE_ID, label("menu.transcribe.file"), FILES.nodes),
        node(15, separator=True),
        node(17, label("settings.resources.help.center")),
        node(18, label("settings.resources.contact.support")),
        node(19, label("settings.resources.feedback")),
        node(20, separator=True),
        node(22, label("settings.api.show")),
        node(23, label("settings.api.hide")),
        node(24, separator=True),
        # Hidden until the application says which version it is.
        node(26, STATUS.version.replace("_", "__"), enabled=False, visible=bool(STATUS.version)),
        node(25, label("common.quit")),
    ]
    return node(0, children=children)


class Menu:
    """The whole layout is rebuilt only when the application pushes a change."""

    def __init__(self):
        self.revision = 0
        self.served = {}   # submenu id -> the revision whose children a host last fetched
        self.changed = {}  # submenu id -> the revision its children last changed (default 1)
        self.rebuild(SELECT_MODE_ID)

    def rebuild(self, *changed_ids):
        """changed_ids are the items whose children (or, for the root, whose children's
        properties) differ from the last revision."""
        self.revision += 1
        self.root = menu_layout()
        self.items = item_properties(self.root)
        for changed_id in changed_ids:
            self.changed[changed_id] = self.revision

    def mark_served(self, item, depth):
        for item_id in served_submenus(item, depth):
            self.served[item_id] = self.revision

    def needs_update(self, item_id):
        """AboutToShow's answer: True for a submenu whose children changed since a host
        last fetched them. KDE (libdbusmenu-qt) re-fetches a submenu it already built
        only on LayoutUpdated naming it or on this answer; libdbusmenu-glib and the
        GNOME AppIndicator extension re-fetch the whole layout either way."""
        item = find_item(self.root, item_id)
        if item is None or not item[2]:
            return False
        return self.served.get(item_id, 0) < self.changed.get(item_id, 1)


MENU = Menu()
BUS = None


def update_menu(line):
    message = parse_message(line)
    if message is None:
        return False
    kind = message.get("menu", "modes")
    if kind == "status":
        return update_status(message)
    if kind == "modes":
        changed_ids = (SELECT_MODE_ID, TRANSCRIBE_FILE_ID)
        applied = MODES.apply(message) and FILES.apply(message)
    elif kind == "microphones":
        # The first list also makes the hidden submenu visible, which is a change to the root.
        changed_ids = (MICROPHONE_ID if MICROPHONES.published else 0,)
        applied = MICROPHONES.apply(message)
    else:
        return False
    if not applied:
        return False
    LISTS[kind] = message
    MENU.rebuild(*changed_ids)
    announce(*changed_ids)
    return True


# The lists as they were pushed: a new language names "Unnamed" and the empty list again.
LISTS = {}


def update_status(message):
    changed_ids = (0,)
    before = (STATUS.labels, STATUS.title, STATUS.icon)
    if not STATUS.apply(message):
        return False
    if STATUS.labels != before[0]:
        for kind, menus in (("modes", (MODES, FILES)), ("microphones", (MICROPHONES,))):
            for menu in menus if kind in LISTS else ():
                menu.apply(LISTS[kind])
        if "modes" not in LISTS:
            MODES.nodes = MODES.build(False)
            FILES.nodes = [node(27, label("menu.mode.none"), enabled=False)]
        changed_ids = (0, SELECT_MODE_ID, TRANSCRIBE_FILE_ID, MICROPHONE_ID)
    MENU.rebuild(*changed_ids)
    announce(*changed_ids)
    if BUS is not None:
        changed = (["NewTitle"] if STATUS.title != before[1] else []) + (["NewIcon"] if STATUS.icon != before[2] else [])
        for signal in changed + (["NewToolTip"] if changed else []):
            BUS.emit_signal(None, "/StatusNotifierItem", "org.kde.StatusNotifierItem", signal, None)
    return True


def announce(*changed_ids):
    for changed_id in changed_ids if BUS is not None else ():
        # KDE refreshes exactly the subtree the signal names (parent 0 would leave a built
        # submenu stale); libdbusmenu-glib and the GNOME extension ignore the parent and
        # re-fetch all.
        BUS.emit_signal(None, "/Menu", "com.canonical.dbusmenu", "LayoutUpdated",
                        GLib.Variant("(ui)", (MENU.revision, changed_id)))


class InputReader:
    """Newline framing over a bounded buffer; an oversized line is discarded up
    to its newline rather than truncated into something that parses."""

    def __init__(self, handler):
        self.handler = handler
        self.buffer = b""
        self.discarding = False

    def feed(self, data):
        self.buffer += data
        while True:
            newline = self.buffer.find(b"\n")
            if newline < 0:
                if len(self.buffer) > MAXIMUM_INPUT_LINE:
                    self.buffer = b""
                    self.discarding = True
                return
            line, self.buffer = self.buffer[:newline], self.buffer[newline + 1:]
            if self.discarding:
                self.discarding = False
                continue
            if len(line) <= MAXIMUM_INPUT_LINE:
                try:
                    self.handler(line.decode("utf-8"))
                except UnicodeDecodeError:
                    pass


def stdin_is_app_pipe(fd):
    """The app starts the helper with stdin redirected to a pipe it holds open for the
    helper's whole life. A TTY, /dev/null or a file (a person running the script by
    hand) is not that pipe, and its end means nothing."""
    try:
        mode = os.fstat(fd).st_mode
    except OSError:
        return False
    return stat.S_ISFIFO(mode) or stat.S_ISSOCK(mode)


def watch_stdin(loop):
    reader = InputReader(update_menu)
    try:
        fd = sys.stdin.fileno()
    except (OSError, ValueError, AttributeError):
        return
    exit_on_end = stdin_is_app_pipe(fd)

    def readable(fd, condition):
        try:
            data = os.read(fd, 65536)
        except OSError:
            data = b""
        if data:
            reader.feed(data)
            return True
        # End of the app's pipe: the app exited or crashed without stopping us. Quit,
        # which drops the bus name, so the watcher removes the icon instead of leaving
        # a tray that drives nothing.
        if exit_on_end:
            loop.quit()
        return False

    try:
        GLib.io_add_watch(fd, GLib.PRIORITY_DEFAULT,
                          GLib.IOCondition.IN | GLib.IOCondition.HUP | GLib.IOCondition.ERR, readable)
    except (OSError, ValueError):
        pass


def menu_event(item_id, event_id):
    if event_id != "clicked" or item_id not in MENU.items:
        return
    if item_id in ACTIONS:
        emit(ACTIONS[item_id])
        return
    token = MODES.token(item_id) or FILES.token(item_id) or MICROPHONES.token(item_id)
    if token is not None:
        print("ACTION|" + token, flush=True)


def menu_call(_conn, _sender, _path, _iface, method, params, invocation):
    # libdbusmenu-glib sends EventGroup and AboutToShowGroup, never Event or
    # AboutToShow, to a server whose Version is 3 or more, with no fallback.
    items = MENU.items
    if method == "Event":
        item_id, event_id, _data, _timestamp = params.unpack()
        menu_event(item_id, event_id)
        invocation.return_value(None)
    elif method == "EventGroup":
        events = params.unpack()[0]
        for item_id, event_id, _data, _timestamp in events:
            menu_event(item_id, event_id)
        invocation.return_value(GLib.Variant("(ai)", ([e[0] for e in events if e[0] not in items],)))
    elif method == "GetLayout":
        parent, depth, _names = params.unpack()
        # A negative parent is the root: some watchers ask for -1, and the root is what
        # every request got before the menu had rows that come and go. A positive id
        # that is not in this layout (a row from an older revision) is an error,
        # as libdbusmenu-glib's own server answers, never the whole menu under it.
        item = MENU.root if parent < 0 else find_item(MENU.root, parent)
        if item is None:
            invocation.return_dbus_error("org.freedesktop.DBus.Error.InvalidArgs",
                                         "No menu item with that id")
            return
        depth = depth if depth >= 0 else -1
        MENU.mark_served(item, depth)
        invocation.return_value(GLib.Variant("(u(ia{sv}av))", (MENU.revision, layout_value(item, depth))))
    elif method == "GetGroupProperties":
        ids, names = params.unpack()
        result = [(i, {k: v for k, v in items[i].items() if not names or k in names})
                  for i in (ids or sorted(items)) if i in items]
        invocation.return_value(GLib.Variant("(a(ia{sv}))", (result,)))
    elif method == "AboutToShow":
        invocation.return_value(GLib.Variant("(b)", (MENU.needs_update(params.unpack()[0]),)))
    elif method == "AboutToShowGroup":
        ids = params.unpack()[0]
        invocation.return_value(GLib.Variant("(aiai)", ([i for i in ids if i in items and MENU.needs_update(i)],
                                                        [i for i in ids if i not in items])))
    else:
        invocation.return_dbus_error("org.freedesktop.DBus.Error.UnknownMethod", "Unknown method")


def menu_property(_conn, _sender, _path, _iface, prop):
    values = {
        "Version": GLib.Variant("u", 4),
        "TextDirection": GLib.Variant("s", "rtl" if STATUS.rtl else "ltr"),
        "Status": GLib.Variant("s", "normal"),
    }
    return values[prop]


if not os.environ.get("DBUS_SESSION_BUS_ADDRESS"):
    print("CAPABILITY|unavailable", flush=True)
    raise SystemExit(2)

try:
    bus = Gio.bus_get_sync(Gio.BusType.SESSION, None)
    BUS = bus
    loop = GLib.MainLoop()
    watch_stdin(loop)
    item_info = Gio.DBusNodeInfo.new_for_xml(ITEM_XML).interfaces[0]
    menu_info = Gio.DBusNodeInfo.new_for_xml(MENU_XML).interfaces[0]
    bus.register_object("/StatusNotifierItem", item_info, item_call, item_property, None)
    bus.register_object("/Menu", menu_info, menu_call, menu_property, None)
    name = "org.hyperwhisper.StatusNotifierItem.p%d" % os.getpid()
    Gio.bus_own_name_on_connection(bus, name, Gio.BusNameOwnerFlags.NONE, None, None)
    bus.call_sync(
        "org.kde.StatusNotifierWatcher",
        "/StatusNotifierWatcher",
        "org.kde.StatusNotifierWatcher",
        "RegisterStatusNotifierItem",
        GLib.Variant("(s)", (name,)),
        None,
        Gio.DBusCallFlags.NONE,
        3000,
        None,
    )
    print("CAPABILITY|available", flush=True)
    loop.run()
except Exception:
    print("CAPABILITY|unsupported", flush=True)
    raise SystemExit(3)
