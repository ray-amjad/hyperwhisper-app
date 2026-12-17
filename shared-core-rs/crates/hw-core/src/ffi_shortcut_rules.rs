//! UniFFI surface for the shortcut recorder rules (`hw_input::shortcut_rules`):
//! which chords a recorder may save, which stored chords must not stay live,
//! and which other action already uses a combo.
//!
//! Mirrors the leaf types so `hw-input` stays uniffi-free. Each head keeps its
//! own key capture, key names, hotkey registration and messages. Pinned by
//! `shared-conformance/shortcut-rules-vectors.json`.

use hw_input::shortcut_rules::{self, ShortcutBinding, ShortcutChord, ShortcutVerdict};

/// The recorder's verdict on a captured chord. Mirrors `ShortcutVerdict`.
#[derive(uniffi::Enum, Clone, Copy, Debug, PartialEq, Eq)]
pub enum HwShortcutVerdict {
    /// Save it.
    Accept,
    /// Nothing is held: not a capture yet.
    Ignore,
    /// One modifier alone would steal ordinary typing.
    SingleModifier,
    /// A key ordinary typing produces, with no modifier held.
    TypingKey,
}

impl From<ShortcutVerdict> for HwShortcutVerdict {
    fn from(v: ShortcutVerdict) -> Self {
        match v {
            ShortcutVerdict::Accept => HwShortcutVerdict::Accept,
            ShortcutVerdict::Ignore => HwShortcutVerdict::Ignore,
            ShortcutVerdict::SingleModifier => HwShortcutVerdict::SingleModifier,
            ShortcutVerdict::TypingKey => HwShortcutVerdict::TypingKey,
        }
    }
}

/// One chord. Mirrors `ShortcutChord`. `key` is the head's own key name, with
/// `Escape`, `Tab` and `F1`..`F24` spelled that way; empty for no key.
#[derive(uniffi::Record, Clone, Debug, PartialEq, Eq)]
pub struct HwShortcutChord {
    pub ctrl: bool,
    pub alt: bool,
    pub shift: bool,
    /// Win on Windows, Super on Linux, Command on macOS.
    pub meta: bool,
    pub key: String,
}

impl From<HwShortcutChord> for ShortcutChord {
    fn from(c: HwShortcutChord) -> Self {
        ShortcutChord {
            ctrl: c.ctrl,
            alt: c.alt,
            shift: c.shift,
            meta: c.meta,
            key: c.key,
        }
    }
}

/// One action's saved combo, in the page's order. Mirrors `ShortcutBinding`.
#[derive(uniffi::Record, Clone, Debug, PartialEq, Eq)]
pub struct HwShortcutBinding {
    /// The head's own identifier for the action.
    pub action: String,
    /// The saved combo, or none.
    pub chord: Option<HwShortcutChord>,
}

impl From<HwShortcutBinding> for ShortcutBinding {
    fn from(b: HwShortcutBinding) -> Self {
        ShortcutBinding {
            action: b.action,
            chord: b.chord.map(Into::into),
        }
    }
}

/// True for a key typing never produces: `Escape` and `F1`..`F24`.
#[uniffi::export]
pub fn shortcut_is_dedicated_key(key: String) -> bool {
    shortcut_rules::shortcut_is_dedicated_key(&key)
}

/// The verdict on `modifier_count` held modifiers plus `key` (empty for none).
#[uniffi::export]
pub fn shortcut_verdict(modifier_count: u32, key: String) -> HwShortcutVerdict {
    shortcut_rules::shortcut_verdict(modifier_count, &key).into()
}

/// True when a STORED action shortcut must not stay live (#2114).
#[uniffi::export]
pub fn shortcut_is_unsafe_stored(chord: HwShortcutChord) -> bool {
    shortcut_rules::shortcut_is_unsafe_stored(&chord.into())
}

/// The first action other than `editing` whose saved combo is `candidate`, or
/// none when the combo is free.
#[uniffi::export]
pub fn shortcut_first_conflict(
    candidate: HwShortcutChord,
    editing: Option<String>,
    bindings: Vec<HwShortcutBinding>,
) -> Option<String> {
    let bindings: Vec<ShortcutBinding> = bindings.into_iter().map(Into::into).collect();
    shortcut_rules::shortcut_first_conflict(&candidate.into(), editing.as_deref(), &bindings)
        .map(str::to_string)
}
