#!/usr/bin/env bash
# Replay both reducers with the same virtual clock. No checkout or network needed.
set -euo pipefail
cd "$(dirname "$0")"
base=${1:-origin/main}
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT

git show "$base:./src/ptt.rs" > "$tmp/before.rs"
cp src/ptt.rs "$tmp/after.rs"
for version in before after; do
    mkdir "$tmp/$version"
    echo 'pub use tests::replay;' >> "$tmp/$version.rs"
    git show "$base:./src/ptt/tests.rs" > "$tmp/$version/tests.rs"
    cat >> "$tmp/$version/tests.rs" <<'RUST'

pub fn replay(up: u64, down: u64, end: u64, other: bool) -> (String, usize, usize, usize) {
    let mut d = Driver::linux(true);
    d.press();
    d.advance(up);
    d.release();
    d.advance(down - up);
    d.press();
    d.advance(end - down);
    d.release();
    d.advance(20);
    if other { d.send(PttEvent::Interference); }
    d.advance(2000);
    assert!(d.deadlines.is_empty() && !d.interference_armed);
    (format!("{:?}", d.state.state), d.pressed, d.released, d.interfered)
}
RUST
done

cat > "$tmp/check.rs" <<'RUST'
mod before;
mod after;

#[test]
fn no_probe() {
    for end in [180, 300] {
        let old = before::replay(60, 120, end, true);
        assert_eq!(old, ("Idle".into(), 0, 0, 1));
        assert_eq!(after::replay(60, 120, end, true), old);
    }
    // The explicit fast-tap exception. Main merges the taps and auto-stops.
    assert_eq!(before::replay(200, 230, 300, false), ("Idle".into(), 1, 1, 0));
    assert_eq!(after::replay(200, 230, 300, false), ("LatchActive".into(), 1, 0, 0));
}
RUST
rustc --edition 2021 --test "$tmp/check.rs" -o "$tmp/check"
"$tmp/check" --exact no_probe
