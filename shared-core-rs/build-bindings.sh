#!/usr/bin/env bash
# Generate UniFFI bindings for all platforms from the built library.
# Swift + Kotlin use the self-hosted (version-matched) generator; C# uses the
# external uniffi-bindgen-cs. See README.
#
# macOS: builds the release dylib and writes Swift + Kotlin, plus C# when
# uniffi-bindgen-cs is installed (skipped with a warning otherwise).
#
# Linux: builds the DEBUG .so — a Linux release build strips the UniFFI
# metadata symbols, and the generators then silently write nothing — and writes
# Swift + C#. uniffi-bindgen-cs is required here (C# is the main reason to run
# this on Linux). Kotlin is skipped: no committed Kotlin binding exists.
set -euo pipefail
cd "$(dirname "$0")"

CS_INSTALL="cargo install --locked uniffi-bindgen-cs --git https://github.com/NordSecurity/uniffi-bindgen-cs --tag v0.9.2+v0.28.3"

case "$(uname -s)" in
  Darwin) OS=macos ;;
  Linux) OS=linux ;;
  *)
    echo "!! build-bindings.sh supports macOS and Linux, not $(uname -s)" >&2
    exit 1
    ;;
esac

# Find uniffi-bindgen-cs on PATH (on Linux, also where `cargo install` puts it).
CS_BIN=""
if command -v uniffi-bindgen-cs >/dev/null 2>&1; then
  CS_BIN="$(command -v uniffi-bindgen-cs)"
elif [[ "$OS" == linux && -x "${CARGO_HOME:-$HOME/.cargo}/bin/uniffi-bindgen-cs" ]]; then
  CS_BIN="${CARGO_HOME:-$HOME/.cargo}/bin/uniffi-bindgen-cs"
fi

# Run a generator into a fresh temp dir and fail loudly if it writes no file
# there, then copy the output into the committed binding dir. A generator fed a
# library without UniFFI metadata exits 0 having written nothing; without this
# check the run would "succeed" and leave stale bindings in place.
# GEN_TMP is removed by the EXIT trap too, so a generator that fails (and
# trips set -e) does not leave its temp dir behind.
GEN_TMP=""
trap 'if [[ -n "$GEN_TMP" ]]; then rm -rf "$GEN_TMP"; fi' EXIT
generate() {
  local label="$1" out_dir="$2"
  shift 2
  local tmp
  tmp="$(mktemp -d)"
  GEN_TMP="$tmp"
  "$@" "$tmp"
  if [[ -z "$(find "$tmp" -type f -print -quit)" ]]; then
    echo "!! $label generator wrote no file (is the UniFFI metadata in $LIB?)" >&2
    exit 1
  fi
  mkdir -p "$out_dir"
  cp -R "$tmp"/. "$out_dir"/
  rm -rf "${tmp:?}"
  GEN_TMP=""
}

if [[ "$OS" == linux ]]; then
  if [[ -z "$CS_BIN" ]]; then
    echo "!! uniffi-bindgen-cs not installed. Install with:" >&2
    echo "   $CS_INSTALL" >&2
    exit 1
  fi
  echo "==> building debug lib (a Linux release build strips the UniFFI metadata)"
  cargo build
  LIB="target/debug/libhyperwhisper_core.so"
else
  echo "==> building release lib (for library-mode metadata)"
  cargo build --release
  LIB="target/release/libhyperwhisper_core.dylib"
fi

echo "==> swift bindings"
generate swift bindings/swift \
  cargo run --features cli --bin uniffi-bindgen -- generate \
  --library "$LIB" --language swift --out-dir

if [[ "$OS" == macos ]]; then
  echo "==> kotlin bindings"
  generate kotlin bindings/kotlin \
    cargo run --features cli --bin uniffi-bindgen -- generate \
    --library "$LIB" --language kotlin --out-dir
fi

if [[ -n "$CS_BIN" ]]; then
  echo "==> c# bindings"
  generate c# bindings/csharp "$CS_BIN" --library "$LIB" --out-dir
else
  echo "!! uniffi-bindgen-cs not installed — skipping C#. Install with:"
  echo "   $CS_INSTALL"
fi

# The macOS app vendors byte-copies of the Swift binding (project.pbxproj
# references those paths directly). Refresh them here, or the bindings step of tools/check.sh
# fails on the next PR. The C# binding has no copies — every .NET head compiles
# bindings/csharp/ through HyperWhisper.SharedCore (issue #275).
echo "==> syncing vendored copies"
../tools/check-binding-drift.sh --fix

echo "==> done"
