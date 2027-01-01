// One-shot hang/crash probes that are too expensive (or too structured) for
// the random driver: WordDiffEngine LCS growth, JSONValue nesting, and
// ModeNamePolicy weird Unicode.

import Foundation

@main
struct HangProbe {
    static func main() {
        run()
    }
}

func time<T>(_ label: String, _ body: () -> T) -> T {
    let start = Date()
    let result = body()
    let ms = Date().timeIntervalSince(start) * 1000
    fputs("\(label): \(String(format: "%.1f", ms)) ms\n", stderr)
    return result
}

func run() {
// WordDiffEngine LCS is a (n+1)*(m+1) Int table. 400×400 is 160k cells;
// 2000×2000 is 4M cells. If either hangs the app on a large paste, that's
// the bug.
for n in [50, 200, 400, 800, 2000, 4000] {
    let original = (0..<n).map { "a\($0)" }.joined(separator: " ")
    let edited = (0..<n).map { "b\($0)" }.joined(separator: " ")
    _ = time("WordDiff \(n)×\(n)") {
        WordDiffEngine.findSingleWordSubstitutions(original: original, edited: edited)
    }
}

for depth in [32, 64, 96, 128, 192, 256, 384, 512, 768, 1024] {
    let data = Data((String(repeating: "[", count: depth) + "1" + String(repeating: "]", count: depth)).utf8)
    time("JSONValue array depth \(depth)") {
        _ = try? JSONDecoder().decode(JSONValue.self, from: data)
    }
}

let weird: [String] = [
    "",
    " ",
    "\u{0301}",
    "A\u{0301}",
    String(repeating: "\u{0301}", count: 64),
    "🇯🇵",
    "👨‍👩‍👧‍👦",
    "\u{200B}\u{FEFF}",
    "\u{FFFD}",
    "İ",
    "ß",
    "Untitled",
    " untitled ",
]
for name in weird {
    let stored = ModeNamePolicy.storageName(name, replacing: nil)
    let key = ModeNamePolicy.comparisonKey(stored)
    fputs("mode \(name.debugDescription) → \(stored.debugDescription) key=\(String(describing: key))\n", stderr)
    precondition(key != nil, "comparisonKey(storageName) was nil")
    let storedAgain = ModeNamePolicy.storageName(stored, replacing: stored)
    precondition(storedAgain == stored, "storageName not idempotent for \(stored.debugDescription)")
}

fputs("hang-probe: ok\n", stderr)
}
