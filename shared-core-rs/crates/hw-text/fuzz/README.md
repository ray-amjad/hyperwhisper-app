# `hw-text` fuzz target

Every function here runs in the middle of a transcription: autocapitalize on
insert, filler-word removal, voice commands, wrapper-marker stripping, Whisper
non-speech markers, and the per-item vocabulary replacement. The shared-core
release profile sets `panic = "abort"`, so a panic is the whole HyperWhisper
process going away with the user's dictation in it. This target exists to keep
that from happening.

## Run it

```bash
cd shared-core-rs/crates/hw-text/fuzz
cargo +nightly fuzz run text -- -max_total_time=300
```

The `+nightly` is **required**. The ancestor `shared-core-rs/rust-toolchain.toml`
pins 1.86 even down here, and cargo-fuzz needs nightly's `-Z` sanitizer flags.

First-time setup, if `cargo fuzz` is not installed:

```bash
rustup toolchain install nightly
cargo +nightly install cargo-fuzz --locked
```

Building the target also needs a C++ compiler for libFuzzer.

## Input shape

Fields are separated by `\0`:

```
<text>\0<language>\0<word>\0<replacement>
```

A missing field is the empty string. Language is what `remove_filler_words`
branches on (`en`, `en-GB`, `de`, `auto`, garbage). Word/replacement drive
`apply_hardened_replacement`.

## What it checks

Beyond "does not panic":

1. Every entry point is **pure** — the same inputs give the same answer twice.
2. `remove_filler_words` for a non-English language is a no-op (byte-identical).
3. `apply_hardened_replacement` with an empty word or replacement is a no-op.
4. `remove_trailing_period` never grows the string.

## Corpus

`corpus/text/` is committed on purpose. The seeds cover filler runs, wrapper
markers, voice commands, CJK, first-person pronouns, and a `$&` replacement
that must stay literal.

`hardened-regex-oom` is the 48-byte input that used to OOM inside
`RegexBuilder::build` under ASAN. Machine-found additions beyond the curated
seeds are **not** committed.

## CI does not run this

Deliberately. Same reasons as the other shared-core fuzz packages: nightly,
`libfuzzer-sys`, and a C++ toolchain. This package sits outside the Cargo
workspace so those never enter `shared-core-rs/Cargo.lock`.
