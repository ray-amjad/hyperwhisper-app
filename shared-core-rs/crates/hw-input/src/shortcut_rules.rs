//! Which keyboard shortcuts a recorder may save, and which action already
//! uses a combo (#628, #1474, #1631, #2114). One copy for every head.
//!
//! Only the pure rules live here. Each head keeps its own key capture, its own
//! key names, its own hotkey registration and its own messages.
//!
//! - A key name is the head's own spelling of the non-modifier key, with two
//!   fixed spellings the rules read: `Escape`, `Tab` and `F1` .. `F24`. An
//!   empty name means no key is held (a modifier-only chord).
//! - A bare key (no modifier held) is refused unless typing never produces it:
//!   F1-F24 and Escape (the shipped Cancel default is a bare Escape). A bare
//!   letter, digit, Space, Tab or Enter would fire the action on every press of
//!   that key while the user types.
//! - A single bare modifier is refused; a multi-modifier chord such as Ctrl+Alt
//!   (the default toggle chord) is a real shortcut.
//! - A combo conflicts with the first OTHER action, in the page's order, whose
//!   saved combo is the same chord.

/// A key typing never produces, so it may be a shortcut with no modifier held:
/// `Escape`, or `F` followed by digits naming 1 to 24 (`F01` counts as `F1`).
pub fn shortcut_is_dedicated_key(key: &str) -> bool {
    if key == "Escape" {
        return true;
    }
    match key.strip_prefix('F') {
        Some(digits) if !digits.is_empty() && digits.bytes().all(|b| b.is_ascii_digit()) => {
            matches!(digits.parse::<u32>(), Ok(1..=24))
        }
        _ => false,
    }
}

/// The recorder's verdict on a captured chord.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum ShortcutVerdict {
    /// Save it.
    Accept,
    /// Nothing is held: not a capture yet (an empty shortcut is "unassigned").
    Ignore,
    /// One modifier alone would steal ordinary typing.
    SingleModifier,
    /// A key ordinary typing produces, with no modifier held.
    TypingKey,
}

/// The verdict on a chord of `modifier_count` held modifiers plus `key`
/// (empty when only modifiers are held).
pub fn shortcut_verdict(modifier_count: u32, key: &str) -> ShortcutVerdict {
    if key.is_empty() {
        return match modifier_count {
            0 => ShortcutVerdict::Ignore,
            1 => ShortcutVerdict::SingleModifier,
            _ => ShortcutVerdict::Accept,
        };
    }
    if modifier_count > 0 || shortcut_is_dedicated_key(key) {
        ShortcutVerdict::Accept
    } else {
        ShortcutVerdict::TypingKey
    }
}

/// One chord: the four modifiers and the key (empty for none).
#[derive(Clone, Debug, PartialEq, Eq, Default)]
pub struct ShortcutChord {
    pub ctrl: bool,
    pub alt: bool,
    pub shift: bool,
    /// Win on Windows, Super on Linux, Command on macOS.
    pub meta: bool,
    pub key: String,
}

impl ShortcutChord {
    /// How many modifiers are held.
    pub fn modifier_count(&self) -> u32 {
        [self.ctrl, self.alt, self.shift, self.meta]
            .iter()
            .filter(|&&held| held)
            .count() as u32
    }

    /// Nothing held at all: the shortcut is unassigned.
    pub fn is_empty(&self) -> bool {
        self.key.is_empty() && self.modifier_count() == 0
    }
}

/// A STORED action shortcut that must not stay live (#2114): anything
/// [`shortcut_verdict`] refuses, plus Tab with no Ctrl, Alt or Meta (Shift+Tab
/// is focus navigation, never recorded since #2110). Shift plus any other key
/// stays legal. An empty shortcut is not unsafe.
pub fn shortcut_is_unsafe_stored(chord: &ShortcutChord) -> bool {
    if chord.is_empty() {
        return false;
    }
    if chord.key.is_empty() {
        return chord.modifier_count() == 1;
    }
    if chord.ctrl || chord.alt || chord.meta {
        return false;
    }
    chord.key == "Tab" || (!chord.shift && !shortcut_is_dedicated_key(&chord.key))
}

/// One action's saved combo, in the order the Shortcuts page lists them.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct ShortcutBinding {
    /// The head's own identifier for the action.
    pub action: String,
    /// The saved combo, or `None` when the action has none.
    pub chord: Option<ShortcutChord>,
}

/// The first action other than `editing` whose saved combo is `candidate`, or
/// `None` when the combo is free (or only `editing` uses it). An empty
/// candidate never conflicts, and an empty saved combo never matches.
pub fn shortcut_first_conflict<'a>(
    candidate: &ShortcutChord,
    editing: Option<&str>,
    bindings: &'a [ShortcutBinding],
) -> Option<&'a str> {
    if candidate.is_empty() {
        return None;
    }
    bindings
        .iter()
        .find(|b| Some(b.action.as_str()) != editing && b.chord.as_ref() == Some(candidate))
        .map(|b| b.action.as_str())
}

#[cfg(test)]
mod tests {
    use super::*;

    fn chord(ctrl: bool, alt: bool, shift: bool, meta: bool, key: &str) -> ShortcutChord {
        ShortcutChord { ctrl, alt, shift, meta, key: key.to_string() }
    }

    #[test]
    fn dedicated_keys_are_escape_and_f1_to_f24() {
        for key in ["Escape", "F1", "F12", "F24", "F01"] {
            assert!(shortcut_is_dedicated_key(key), "{key}");
        }
        for key in ["F0", "F25", "F", "F+1", "f1", "Esc", "Tab", "A", "", "F99999999999"] {
            assert!(!shortcut_is_dedicated_key(key), "{key}");
        }
    }

    #[test]
    fn verdicts() {
        assert_eq!(shortcut_verdict(0, ""), ShortcutVerdict::Ignore);
        assert_eq!(shortcut_verdict(1, ""), ShortcutVerdict::SingleModifier);
        assert_eq!(shortcut_verdict(2, ""), ShortcutVerdict::Accept);
        assert_eq!(shortcut_verdict(0, "A"), ShortcutVerdict::TypingKey);
        assert_eq!(shortcut_verdict(0, "F5"), ShortcutVerdict::Accept);
        assert_eq!(shortcut_verdict(1, "A"), ShortcutVerdict::Accept);
    }

    #[test]
    fn unsafe_stored() {
        assert!(!shortcut_is_unsafe_stored(&ShortcutChord::default()));
        assert!(shortcut_is_unsafe_stored(&chord(false, false, true, false, "Tab")));
        assert!(!shortcut_is_unsafe_stored(&chord(false, false, true, false, "A")));
        assert!(!shortcut_is_unsafe_stored(&chord(true, false, false, false, "Tab")));
        assert!(shortcut_is_unsafe_stored(&chord(false, true, false, false, "")));
    }

    #[test]
    fn first_conflict_skips_the_action_being_edited() {
        let ctrl_j = chord(true, false, false, false, "J");
        let bindings = vec![
            ShortcutBinding { action: "a".into(), chord: Some(ctrl_j.clone()) },
            ShortcutBinding { action: "b".into(), chord: None },
            ShortcutBinding { action: "c".into(), chord: Some(ctrl_j.clone()) },
        ];
        assert_eq!(shortcut_first_conflict(&ctrl_j, None, &bindings), Some("a"));
        assert_eq!(shortcut_first_conflict(&ctrl_j, Some("a"), &bindings), Some("c"));
        assert_eq!(shortcut_first_conflict(&ShortcutChord::default(), None, &bindings), None);
    }
}
