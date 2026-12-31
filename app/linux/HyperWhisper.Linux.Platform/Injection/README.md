# Linux text-injection desktop gates

The adapter always writes the transcript to the clipboard before attempting the
synthetic `Ctrl+V` (`Ctrl+Shift+V` in a terminal). It never records or logs transcript text, keys, clipboard
payloads, or window identifiers.

## Capabilities and required desktop checks

- `SecureFieldGuardAvailable` requires `python3`, PyGObject, and the AT-SPI 2
  introspection package (`python3-gi` and `gir1.2-atspi-2.0` on Debian/Ubuntu).
  The guard refuses a focused AT-SPI `PASSWORD_TEXT` role. An unavailable or
  inconclusive accessibility query is explicitly best-effort and does not claim
  protection.
- On X11, `CapturedTargetFocusAvailable` requires `xprop`. The captured window is
  brought back with `wmctrl`, or with the same EWMH request without it, and is
  validated twice.
- On Wayland the target is the focused window when the desktop can name it:
  Hyprland, Sway, the GNOME and KDE companions, and any X11 app on XWayland. That
  window gets the paste while it has the focus, also with no accessibility tree,
  and Hyprland, Sway, GNOME and XWayland can bring it back first. A window that
  does not come back within 500 ms stops at copy.
- Where no desktop names the window, the AT-SPI adapter captures a content-free
  identity (process id plus accessibility-tree path). Paste is allowed while that
  accessible, or another text field in the active window of the same process, has
  the focus at both checks. Anything else safely stops at copy.
- A focused button, link, icon or menu in the active window takes no text, so the
  transcript is only copied there.
- `PasteTargetRules.cs` names the apps with their own way to paste. xterm and
  rxvt have no paste shortcut and get a copy. A remote desktop gets the text
  without the private mark, 150 ms to pass it on, and no clipboard restore.
- Both adapters capture every advertised MIME payload (up to 64 formats and 32
  MiB). Restoration uses one in-process `libX11` selection owner, replacing its
  prior in-memory snapshot atomically and serving every captured target exactly
  while the service lives. Stable Avalonia is hosted by X11/XWayland, so on
  GNOME and KDE Wayland the compositor's XWayland clipboard bridge exposes that
  multi-target selection to native Wayland clients. No snapshot bytes are
  written to temporary files. `PreservesAllClipboardFormats` is true only when
  that owner successfully connects to `DISPLAY`; a pure Wayland session without
  XWayland reports false. It can restore a genuinely single-format snapshot
  through `wl-copy`, but rejects a multi-format snapshot with
  `clipboard_restore_partial` before changing the clipboard.
- The synthetic `Ctrl+V` comes from a uinput virtual keyboard (Ctrl, Shift and
  the letter keys only; udev tags it `ID_INPUT_KEY`, which libinput treats as a keyboard).
  It is created when a dictation session starts, off the calling thread, and kept
  until the session ends, so the compositor has attached it by paste time. A
  paste on a device younger than 300 ms waits the rest; the device is destroyed
  200 ms after the session ends (or after an out-of-session paste), never right
  after the write. The key sent is the one that types "v" on the active layout
  (GNOME and KDE settings, else the X server), so Dvorak pastes too.
- Every clipboard, X11 focus, and Python AT-SPI helper is bounded by a five-second
  deadline. Timeout terminates the helper process tree and degrades to the safe
  capability/fallback result.

`HYPERWHISPER_LIVE_DESKTOP=1` makes the platform tests ask a real session: it opens
small windows of its own and checks the focus, the caret, the way back to a window
and, on X11, the screen text. It sends no keys.

Before shipping, manually verify text, HTML, and PNG round trips across the
XWayland bridge and the advertised capability values on GNOME Wayland, KDE
Plasma Wayland, and an Xorg session. `wl-paste` capture consists of one bounded
request per advertised MIME type, so a source application replacing its
clipboard midway causes capture to fail or produce only the still-readable
targets; the Wayland protocol does not offer third-party clients a transaction
that freezes another owner's payloads.
