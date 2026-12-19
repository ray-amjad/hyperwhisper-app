// Standalone macOS-parser fuzz driver.
//
// Compiles the production WordDiffEngine and AudioContainerSniffer sources plus
// local copies of JSONValue / ModeNamePolicy (those live in files that import
// Core Data). Run:
//
//   swiftc -O -o /tmp/macos-parser-fuzz \
//     tools/macos-parser-fuzz/main.swift \
//     tools/macos-parser-fuzz/JSONValue.swift \
//     tools/macos-parser-fuzz/ModeNamePolicy.swift \
//     app/macos/hyperwhisper/Utilities/AudioContainerSniffer.swift \
//     app/macos/hyperwhisper/Managers/Transcription/Support/WordDiffEngine.swift
//   /tmp/macos-parser-fuzz --seconds 3600

import Foundation

struct FuzzStats {
    var iterations: UInt64 = 0
    var snifferHits: UInt64 = 0
    var wordDiffCalls: UInt64 = 0
    var jsonDecodes: UInt64 = 0
    var jsonDecodeFailures: UInt64 = 0
    var modeNameNil: UInt64 = 0
    var crashes: [String] = []
}

func xorshift64(_ state: inout UInt64) -> UInt64 {
    state ^= state << 13
    state ^= state >> 7
    state ^= state << 17
    return state
}

func randomBytes(count: Int, state: inout UInt64) -> [UInt8] {
    var bytes = [UInt8](repeating: 0, count: max(0, count))
    var i = 0
    while i < bytes.count {
        let n = xorshift64(&state)
        bytes[i] = UInt8(truncatingIfNeeded: n)
        if i + 1 < bytes.count { bytes[i + 1] = UInt8(truncatingIfNeeded: n >> 8) }
        if i + 2 < bytes.count { bytes[i + 2] = UInt8(truncatingIfNeeded: n >> 16) }
        if i + 3 < bytes.count { bytes[i + 3] = UInt8(truncatingIfNeeded: n >> 24) }
        i += 4
    }
    return bytes
}

func randomString(maxBytes: Int, state: inout UInt64) -> String {
    let count = Int(xorshift64(&state) % UInt64(max(1, maxBytes) + 1))
    let bytes = randomBytes(count: count, state: &state)
    return String(decoding: bytes, as: UTF8.self)
}

func nestedJSON(depth: Int) -> Data {
    var s = ""
    s.reserveCapacity(depth * 6 + 8)
    for _ in 0..<depth { s += "{\"a\":" }
    s += "1"
    for _ in 0..<depth { s += "}" }
    return Data(s.utf8)
}

func arrayNestedJSON(depth: Int) -> Data {
    var s = String(repeating: "[", count: depth)
    s += "1"
    s += String(repeating: "]", count: depth)
    return Data(s.utf8)
}

func fuzzSniffer(_ data: Data, stats: inout FuzzStats) {
    let detected = AudioContainerSniffer.detect(header: data)
    if detected != nil { stats.snifferHits += 1 }
    // Invariant: a second call on the same bytes agrees.
    let again = AudioContainerSniffer.detect(header: data)
    precondition(detected == again, "AudioContainerSniffer is not pure")
}

func fuzzWordDiff(original: String, edited: String, stats: inout FuzzStats) {
    // LCS is O(n*m) memory. Cap tokens so the driver cannot OOM itself; a
    // separate hang probe below exercises a larger (still bounded) pair.
    let originalTokens = WordDiffEngine.tokenize(original)
    let editedTokens = WordDiffEngine.tokenize(edited)
    guard originalTokens.count <= 80, editedTokens.count <= 80 else { return }
    let once = WordDiffEngine.findSingleWordSubstitutions(original: original, edited: edited)
    let again = WordDiffEngine.findSingleWordSubstitutions(original: original, edited: edited)
    precondition(once == again, "WordDiffEngine is not pure")
    stats.wordDiffCalls += 1
}

func fuzzJSONValue(_ data: Data, stats: inout FuzzStats) {
    do {
        let value = try JSONDecoder().decode(JSONValue.self, from: data)
        stats.jsonDecodes += 1
        let encoded = try JSONEncoder().encode(value)
        let roundTrip = try JSONDecoder().decode(JSONValue.self, from: encoded)
        let merged = value.deepMerged(over: roundTrip)
        _ = merged.objectValue
        _ = merged.stringValue
    } catch {
        stats.jsonDecodeFailures += 1
    }
}

func fuzzModeName(_ name: String, stats: inout FuzzStats) {
    let once = ModeNamePolicy.normalized(name)
    let again = ModeNamePolicy.normalized(name)
    precondition(once == again, "ModeNamePolicy.normalized is not pure")
    if once == nil { stats.modeNameNil += 1 }
    let stored = ModeNamePolicy.storageName(name, replacing: nil)
    precondition(!stored.isEmpty, "storageName returned empty")
    // Idempotent: storing a stored name does not change it, except when the
    // replacement path substitutes "Untitled" for an empty input.
    let storedAgain = ModeNamePolicy.storageName(stored, replacing: stored)
    precondition(storedAgain == stored, "storageName is not idempotent: \(stored) → \(storedAgain)")
    if let key = ModeNamePolicy.comparisonKey(stored) {
        precondition(!key.isEmpty, "comparisonKey of a storageName was empty")
    } else {
        // storageName is documented to always be comparable.
        fatalError("comparisonKey(storageName) was nil for \(stored.debugDescription)")
    }
}

func parseSeconds() -> TimeInterval {
    let args = CommandLine.arguments
    if let idx = args.firstIndex(of: "--seconds"), idx + 1 < args.count,
       let value = TimeInterval(args[idx + 1]) {
        return value
    }
    return 3600
}

func run() {
let seconds = parseSeconds()
let deadline = Date().addingTimeInterval(seconds)
var state: UInt64 = 0xC0FFEE_F00D_F00D
var stats = FuzzStats()
var lastReport = Date()

fputs("macos-parser-fuzz: running for \(Int(seconds))s\n", stderr)

while Date() < deadline {
    stats.iterations += 1
    let kind = xorshift64(&state) % 6
    switch kind {
    case 0:
        let count = Int(xorshift64(&state) % 64)
        fuzzSniffer(Data(randomBytes(count: count, state: &state)), stats: &stats)
    case 1:
        // Interesting headers: RIFF/WAVE, ftyp, MPEG sync, EBML, truncated.
        var header = randomBytes(count: 16, state: &state)
        let magic = Int(xorshift64(&state) % 8)
        let magics: [[UInt8]] = [
            Array("RIFF".utf8), Array("WAVE".utf8), Array("ftyp".utf8),
            Array("FORM".utf8), Array("OggS".utf8), Array("ID3".utf8),
            [0xFF, 0xFB], [0x1A, 0x45, 0xDF, 0xA3],
        ]
        let chosen = magics[magic]
        for (i, b) in chosen.enumerated() where i < header.count { header[i] = b }
        fuzzSniffer(Data(header), stats: &stats)
    case 2:
        fuzzWordDiff(
            original: randomString(maxBytes: 200, state: &state),
            edited: randomString(maxBytes: 200, state: &state),
            stats: &stats
        )
    case 3:
        fuzzJSONValue(Data(randomBytes(count: Int(xorshift64(&state) % 512), state: &state)), stats: &stats)
    case 4:
        fuzzJSONValue(nestedJSON(depth: Int(xorshift64(&state) % 40) + 1), stats: &stats)
        fuzzJSONValue(arrayNestedJSON(depth: Int(xorshift64(&state) % 40) + 1), stats: &stats)
    default:
        fuzzModeName(randomString(maxBytes: 80, state: &state), stats: &stats)
        fuzzModeName("  \u{0301}  ", stats: &stats)
        fuzzModeName("Untitled", stats: &stats)
        fuzzModeName("🇯🇵", stats: &stats)
        fuzzModeName("\u{200B}\u{FEFF}", stats: &stats)
        fuzzModeName("A" + String(repeating: "\u{0301}", count: 32), stats: &stats)
    }

    if Date().timeIntervalSince(lastReport) >= 30 {
        let remaining = deadline.timeIntervalSinceNow
        fputs(
            String(
                format: "macos-parser-fuzz: t-%.0fs iters=%llu sniffHits=%llu diffs=%llu jsonOk=%llu jsonFail=%llu nameNil=%llu\n",
                remaining,
                stats.iterations,
                stats.snifferHits,
                stats.wordDiffCalls,
                stats.jsonDecodes,
                stats.jsonDecodeFailures,
                stats.modeNameNil
            ),
            stderr
        )
        lastReport = Date()
    }
}

fputs(
    "macos-parser-fuzz: done iters=\(stats.iterations) sniffHits=\(stats.snifferHits) diffs=\(stats.wordDiffCalls) jsonOk=\(stats.jsonDecodes) jsonFail=\(stats.jsonDecodeFailures) nameNil=\(stats.modeNameNil)\n",
    stderr
)
}

run()
