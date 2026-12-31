#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
PACKAGE_PATH="${1:-}"
PUBLISH_DIR="${HYPERWHISPER_PUBLISH_DIR:-/tmp/hyperwhisper-linux-publish}"
EXPECTED_VERSION="${HYPERWHISPER_PACKAGE_VERSION:-1.0.0}"

if [[ -z "$PACKAGE_PATH" ]]; then
    PACKAGE_PATH="$("$SCRIPT_DIR"/build-deb.sh --publish-dir "$PUBLISH_DIR" --output-dir /tmp)"
fi
if [[ ! -f "$PACKAGE_PATH" ]]; then
    echo "Package not found: $PACKAGE_PATH" >&2
    exit 2
fi

TEST_ROOT="$(mktemp -d -t hyperwhisper-package-test.XXXXXXXX)"
cleanup() {
    rm -rf -- "$TEST_ROOT"
}
trap cleanup EXIT

ROOTFS="$TEST_ROOT/rootfs"
CONTROL="$TEST_ROOT/control"
install -d -m 0755 "$ROOTFS" "$CONTROL"
dpkg-deb --extract "$PACKAGE_PATH" "$ROOTFS"
dpkg-deb --control "$PACKAGE_PATH" "$CONTROL"

assert_file() {
    if [[ ! -f "$1" ]]; then
        echo "Expected file: $1" >&2
        exit 1
    fi
}

assert_file "$ROOTFS/usr/lib/hyperwhisper/HyperWhisper"
assert_file "$ROOTFS/usr/lib/hyperwhisper/libhyperwhisper_core.so"
assert_file "$ROOTFS/usr/lib/hyperwhisper/parakeet-engine/parakeet-engine"
assert_file "$ROOTFS/usr/lib/hyperwhisper/parakeet-engine/libsherpa-onnx-c-api.so"
# The daemon takes its CJK segment-join policy from the shared Rust core (issue
# #286) and runs as its own process, so the loader searches ITS directory rather
# than the app root — it needs its own copy of the core.
assert_file "$ROOTFS/usr/lib/hyperwhisper/parakeet-engine/libhyperwhisper_core.so"
assert_file "$ROOTFS/usr/share/applications/hyperwhisper.desktop"
# "Open With" (issue #656). The types are declared only on the entry that sorts last: on the main one
# they would make HyperWhisper the default player wherever no default is set.
open_with_entry="$ROOTFS/usr/share/applications/zz-hyperwhisper-open-with.desktop"
assert_file "$open_with_entry"
grep -qxF 'Exec=/usr/bin/hyperwhisper %F' "$open_with_entry"
# Exactly these names. One more alias, such as audio/vnd.wave or audio/flac, makes HyperWhisper the default
# app although a player is installed (see SupportedAudioFiles.cs).
open_with_types='audio/x-wav;audio/mpeg;audio/x-m4a;audio/x-flac;application/x-ogg;video/webm;audio/x-aiff;audio/x-aac;audio/x-caf;video/x-m4v;video/quicktime;'
if ! grep -qxF "MimeType=$open_with_types" "$open_with_entry"; then
    echo "The Open With entry must declare exactly: $open_with_types" >&2
    exit 1
fi
if grep -q '^MimeType=' "$ROOTFS/usr/share/applications/hyperwhisper.desktop"; then
    echo "hyperwhisper.desktop must not declare MIME types." >&2
    exit 1
fi
assert_file "$ROOTFS/usr/share/pixmaps/hyperwhisper.png"
assert_file "$ROOTFS/usr/share/hyperwhisper/packaging/70-hyperwhisper-input.rules"
assert_file "$ROOTFS/usr/share/hyperwhisper/companions/status-notifier.py"
assert_file "$ROOTFS/usr/share/hyperwhisper/companions/gnome/42/extension.js"
assert_file "$ROOTFS/usr/share/hyperwhisper/companions/gnome/45/extension.js"
assert_file "$ROOTFS/usr/share/hyperwhisper/companions/kde/package/contents/code/main.js"
assert_file "$ROOTFS/usr/share/hyperwhisper/companions/kde/kde-active-window.py"
assert_file "$ROOTFS/usr/share/man/man1/hyperwhisper.1.gz"
assert_file "$ROOTFS/usr/share/man/man1/hyperwhisper-companionctl.1.gz"
assert_file "$ROOTFS/usr/share/doc/hyperwhisper/changelog.gz"
test -x "$ROOTFS/usr/lib/hyperwhisper/HyperWhisper"
test -x "$ROOTFS/usr/lib/hyperwhisper/parakeet-engine/parakeet-engine"
test ! -L "$ROOTFS/usr/bin/hyperwhisper"
test -x "$ROOTFS/usr/bin/hyperwhisper"
# The launcher's own text, so the expansions must stay unexpanded here.
# shellcheck disable=SC2016
grep -qxF 'export MALLOC_ARENA_MAX="${MALLOC_ARENA_MAX:-2}"' "$ROOTFS/usr/bin/hyperwhisper"
# shellcheck disable=SC2016
grep -qxF 'exec /usr/lib/hyperwhisper/HyperWhisper "$@"' "$ROOTFS/usr/bin/hyperwhisper"
test "$(readlink "$ROOTFS/usr/bin/hyperwhisper-companionctl")" = "../share/hyperwhisper/companions/hyperwhisper-companionctl"
test -x "$ROOTFS/usr/share/hyperwhisper/companions/status-notifier.py"
test -x "$ROOTFS/usr/share/hyperwhisper/companions/hyperwhisper-companionctl"
test "$(dpkg-deb --field "$PACKAGE_PATH" Architecture)" = "amd64"
test "$(dpkg-deb --field "$PACKAGE_PATH" Version)" = "$EXPECTED_VERSION"

for foreign_runtime in \
    linux-arm linux-arm64 macos-arm64 macos-x64 win-arm64 win-x64 win-x86 \
    cuda12/win-x64 vulkan/win-x64; do
    if [[ -e "$ROOTFS/usr/lib/hyperwhisper/runtimes/$foreign_runtime" ]]; then
        echo "Foreign runtime was packaged: $foreign_runtime" >&2
        exit 1
    fi
done
# The CUDA 12 backends ship only in hyperwhisper-cuda (issue #1002); see
# test-cuda-package.sh. The main package must not carry either copy.
for cuda_runtime in runtimes/cuda12 runtimes/linux-x64/native/cuda12; do
    if [[ -e "$ROOTFS/usr/lib/hyperwhisper/$cuda_runtime" ]]; then
        echo "CUDA runtime was packaged in the main package: $cuda_runtime" >&2
        exit 1
    fi
done
# Managed .NET assemblies are *.dll too, so this asks for PE images without a
# CLR header: Windows native DLLs such as onnxruntime.dll.
windows_native_dlls="$(python3 "$SCRIPT_DIR/find-windows-native-dlls.py" "$ROOTFS/usr/lib/hyperwhisper")"
if [[ -n "$windows_native_dlls" ]]; then
    echo "Windows native DLLs were packaged:" >&2
    printf '%s\n' "$windows_native_dlls" >&2
    exit 1
fi
# Installed size must stay under 500 MB (512000 KiB), both on disk and in the
# Installed-Size field apt shows the user.
installed_kib="$(du -sk "$ROOTFS" | awk '{print $1}')"
declared_kib="$(dpkg-deb --field "$PACKAGE_PATH" Installed-Size)"
for size_kib in "$installed_kib" "$declared_kib"; do
    if ((size_kib >= 512000)); then
        echo "Installed size ${size_kib} KiB is not under 500 MB." >&2
        exit 1
    fi
done
grep -qw 'hyperwhisper-cuda' <<< "$(dpkg-deb --field "$PACKAGE_PATH" Suggests)"

for runtime_library in \
    "$ROOTFS/usr/lib/hyperwhisper/runtimes/linux-x64/libwhisper.so" \
    "$ROOTFS/usr/lib/hyperwhisper/runtimes/vulkan/linux-x64/libwhisper.so"; do
    assert_file "$runtime_library"
    if readelf -d "$runtime_library" | grep -Eq '(RPATH|RUNPATH)'; then
        echo "Packaged runtime retains a build-host library path: $runtime_library" >&2
        exit 1
    fi
    if file "$runtime_library" | grep -q 'not stripped'; then
        echo "Packaged runtime retains debug symbols: $runtime_library" >&2
        exit 1
    fi
done

dependencies="$(dpkg-deb --field "$PACKAGE_PATH" Depends)"
for dependency in \
    libc6 libpulse0 pulseaudio-utils ffmpeg libx11-6 libatspi2.0-0 gir1.2-atspi-2.0 libglib2.0-bin python3 python3-gi \
    tesseract-ocr udev wl-clipboard wmctrl x11-utils xclip xdg-desktop-portal; do
    grep -qw "$dependency" <<< "$dependencies"
done

rule_template="$ROOTFS/usr/share/hyperwhisper/packaging/70-hyperwhisper-input.rules"
grep -q 'ENV{ID_INPUT_KEYBOARD}=="1"' "$rule_template"
grep -q 'GROUP="hyperwhisper-input"' "$rule_template"
grep -q 'MODE="0640"' "$rule_template"
grep -q 'KERNEL=="uinput"' "$rule_template"
grep -q 'MODE="0660"' "$rule_template"
active_rules="$(sed -e '/^[[:space:]]*#/d' -e '/^[[:space:]]*$/d' "$rule_template")"
if grep -Eq 'MODE="0?[0-7]{2}[1-7]"|TAG\+="uaccess"' <<< "$active_rules"; then
    echo "udev rule grants access beyond the dedicated input group." >&2
    exit 1
fi

home_reference="\$HOME"
if grep -Eq '(/home/|/root/|~[/ ])' "$CONTROL/postinst" "$CONTROL/postrm" \
    || grep -Fq "$home_reference" "$CONTROL/postinst" "$CONTROL/postrm"; then
    echo "Maintainer scripts must not write to user homes." >&2
    exit 1
fi

export HYPERWHISPER_MAINTAINER_ROOT="$ROOTFS"
"$CONTROL/postinst" configure
installed_rule="$ROOTFS/etc/udev/rules.d/70-hyperwhisper-input.rules"
assert_file "$installed_rule"
first_checksum="$(sha256sum "$installed_rule" | awk '{print $1}')"
"$CONTROL/postinst" configure
test "$first_checksum" = "$(sha256sum "$installed_rule" | awk '{print $1}')"
test "$(grep -c '^hyperwhisper-input:' "$ROOTFS/etc/group")" = "1"
test ! -d "$ROOTFS/home"

"$CONTROL/postrm" upgrade 1.0.1
assert_file "$installed_rule"
"$CONTROL/postrm" remove
test ! -e "$installed_rule"
"$CONTROL/postrm" purge

if find "$ROOTFS" -type f -perm /0002 -print -quit | grep -q .; then
    echo "Package or maintainer script created a world-writable file." >&2
    exit 1
fi

echo "PASS package structure, permissions, dependencies, and maintainer scripts (installed ${installed_kib} KiB, no CUDA, no Windows native DLLs)"
