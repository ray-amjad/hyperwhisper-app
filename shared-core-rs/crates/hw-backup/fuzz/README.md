# `hw-backup` fuzz target

Backup files are chosen by whoever is restoring them — including a file copied
from another machine, another platform, or a hostile source. The shared-core
release profile sets `panic = "abort"`, so a panic in parse / validate / the
macOS settings adapter is not an import error: it is the whole HyperWhisper
process going away, with no unwinding and no Sentry breadcrumb. This target
exists to keep that from happening.

## Run it

```bash
cd shared-core-rs/crates/hw-backup/fuzz
cargo +nightly fuzz run backup -- -max_total_time=300
```

The `+nightly` is **required**. The ancestor `shared-core-rs/rust-toolchain.toml`
pins 1.86 even down here, and cargo-fuzz needs nightly's `-Z` sanitizer flags.

First-time setup, if `cargo fuzz` is not installed:

```bash
rustup toolchain install nightly
cargo +nightly install cargo-fuzz --locked   # +nightly required: cargo-fuzz's
                                             # own lock pins a dep needing 1.91
```

Building the target also needs a C++ compiler for libFuzzer (`apt-get install
g++` on Debian/Ubuntu), or `cc-rs` fails with `failed to find tool "c++"`.

## What it checks

Beyond "does not panic":

1. Every document `validate_str` accepts must `parse_backup` — issue #2090.
2. Typed fields of a parsed backup round-trip through `serialize_backup` →
   `parse_backup`. Extra JSON numbers above 2^53 in unknown keys can drift by a
   ULP: `serde_json` stores them as `f64`. That is a JSON-number limitation,
   not a structural bug (fuzz finding, 2026-12-19).
3. `to_records` / `from_records` do not panic on a parsed backup.
4. Arbitrary JSON as `MacosSettings` survives `macos_settings_to_universal`
   and `universal_to_macos_settings`.
5. `normalize_universal_mode_value` and the cloud-routing migrators survive
   an arbitrary JSON value.

## Corpus

`corpus/backup/` is committed on purpose, and the `.gitignore` un-ignores it.
The seeds are the four `shared-backup/examples/` fixtures plus a handful of
degenerate shapes (empty object, legacy v1, truncated, deeply nested settings).

Machine-found additions are **not** committed; only the curated seeds are.

## CI does not run this

Deliberately. It needs nightly, a network fetch for `libfuzzer-sys`, and a C++
toolchain — none of which the shared-core or Linux CI jobs have. This package
also sits outside the Cargo workspace (`exclude` in `shared-core-rs/Cargo.toml`
plus its own `[workspace]` table) so that `libfuzzer-sys` and `arbitrary`
never enter the offline resolve or `shared-core-rs/Cargo.lock`.
