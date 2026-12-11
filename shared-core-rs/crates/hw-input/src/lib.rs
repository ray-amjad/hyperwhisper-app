//! `hw-input` — shared input-handling logic for every HyperWhisper head.
//!
//! Milestone: the push-to-talk state machine (issue #287). The same five-state
//! machine was written three times — `BareModifierKeyMonitor.swift` (macOS),
//! `PushToTalkMonitor.cs` (Windows) and `LinuxPushToTalkMonitor.cs` (Linux) —
//! and had already drifted apart. This crate owns the transition table; the
//! platform owns the event source, the timer primitive and the clock.
//!
//! Piece 13 of the Rust unification adds `dictation`: the dictation coordinator
//! (record -> transcribe -> post-process -> insert -> save) as a pure step
//! function, fed by the head's inputs and the outcomes of its effects.
//!
//! The crate is deliberately dependency-free and UniFFI-free. `hw-core`'s
//! `ffi_input` module mirrors these types as UniFFI records/enums, the same way
//! `hw-catalog` and `hw-net` are mirrored.

pub mod dictation;
pub mod ptt;

pub use ptt::*;

// Which shortcuts a recorder may save and which action already uses a combo
// (#628, #1474, #1631, #2114). Reached as `hw_input::shortcut_rules::*`.
pub mod shortcut_rules;
