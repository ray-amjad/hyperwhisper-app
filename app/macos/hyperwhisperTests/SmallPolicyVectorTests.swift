//
//  SmallPolicyVectorTests.swift
//  hyperwhisperTests
//
//  Replays four shared-conformance files through the shared Rust core, the way
//  this head calls it: mic-silence-vectors.json (#2411, through
//  `SilentMicrophoneWatcher` and the core's step function),
//  silence-trim-vectors.json (#1503), history-retention-vectors.json
//  (auto-delete, through `AutoDeleteSettingsSnapshot`) and
//  shortcut-rules-vectors.json (conflicts also through `ShortcutConflictGuard`).
//  Rust (hw-core tests), shared-dotnet, Linux and the Windows smoke tests replay
//  the same files.
//

import Foundation
import Testing
@testable import HyperWhisper

struct SmallPolicyVectorTests {

    private static func load(_ file: String) throws -> [String: Any] {
        let url = URL(fileURLWithPath: #filePath)
            .deletingLastPathComponent()
            .deletingLastPathComponent()
            .deletingLastPathComponent()
            .deletingLastPathComponent()
            .appendingPathComponent("shared-conformance/\(file)")
        let object = try JSONSerialization.jsonObject(with: Data(contentsOf: url))
        return try #require(object as? [String: Any])
    }

    /// A number, or the strings "-inf" / "nan".
    private static func number(_ value: Any?) -> Double {
        switch value {
        case let text as String:
            return text == "nan" ? .nan : -.infinity
        case let number as NSNumber:
            return number.doubleValue
        default:
            Issue.record("not a number: \(String(describing: value))")
            return .nan
        }
    }

    private static func int64(_ value: Any?) -> Int64 {
        (value as? NSNumber)?.int64Value ?? 0
    }

    private static func rows(_ value: Any?) -> [[String: Any]] {
        value as? [[String: Any]] ?? []
    }

    // MARK: - Silent microphone

    @Test func micSilenceConstantsMatchTheVectors() throws {
        let vectors = try Self.load("mic-silence-vectors.json")
        #expect(Double(SilentMicrophoneWatcher.silenceThresholdDbfs) == Self.number(vectors["thresholdDbfs"]))
        #expect(SilentMicrophoneWatcher.warnAfter == Self.number(vectors["warnAfterSeconds"]))
        let heard = Self.rows(vectors["heard"])
        #expect(heard.count >= 8)
        for row in heard {
            let peak = Self.number(row["peakDbfs"])
            #expect(SilentMicrophoneWatcher.isHeard(peakDbfs: Float(peak)) == (row["heard"] as? Bool), "peak \(peak)")
        }
    }

    @Test func micSilenceSequencesThroughTheCoreAndTheWatcher() throws {
        let vectors = try Self.load("mic-silence-vectors.json")
        let sequences = Self.rows(vectors["sequences"])
        #expect(sequences.count >= 16)
        var watched = 0
        for sequence in sequences {
            let name = sequence["name"] as? String ?? "?"
            let steps = Self.rows(sequence["steps"])
            // macOS never sends `listen`: those rows run through the core only.
            let macOSSends = !steps.contains { $0["event"] as? String == "listen" }
            var state = micSilenceIdleState()
            var watcher = SilentMicrophoneWatcher()
            for (index, step) in steps.enumerated() {
                let now = Self.number(step["now"] ?? NSNumber(value: 0))
                let event: HwMicSilenceEvent
                switch step["event"] as? String {
                case "listen": event = .listen
                case "start": event = .start(now: now)
                case "block": event = .block(peakDbfs: Self.number(step["peakDbfs"]), now: now)
                case "tick": event = .tick(now: now)
                default: event = .stop
                }
                state = micSilenceStep(state: state, event: event)
                if macOSSends {
                    switch event {
                    case .start: watcher.start(at: now)
                    case .block(let peak, _): watcher.observe(peakDbfs: Float(peak), at: now)
                    case .tick: watcher.tick(at: now)
                    default: watcher.stop()
                    }
                }

                let expect = step["expect"] as? [String: Any] ?? [:]
                let warning = expect["warning"] as? Bool ?? false
                let phase: HwMicSilencePhase
                switch expect["phase"] as? String {
                case "pending": phase = .pending(heard: expect["heard"] as? Bool ?? false)
                case "listening": phase = .listening(since: Self.number(expect["since"]))
                case "heard": phase = .heard
                default: phase = .idle
                }
                #expect(state.phase == phase, "\(name), step \(index): core phase")
                #expect(state.warning == warning, "\(name), step \(index): core warning")
                if macOSSends {
                    let watcherPhase: SilentMicrophoneWatcher.Phase
                    switch phase {
                    case .listening(let since): watcherPhase = .listening(since: since)
                    case .heard: watcherPhase = .heard
                    default: watcherPhase = .idle
                    }
                    #expect(watcher.phase == watcherPhase, "\(name), step \(index): watcher phase")
                    #expect(watcher.isWarning == warning, "\(name), step \(index): watcher warning")
                }
            }
            if macOSSends { watched += 1 }
        }
        #expect(watched >= 10)
    }

    // MARK: - Trailing-silence trim

    @Test func silenceTrimMatchesTheVectors() throws {
        let vectors = try Self.load("silence-trim-vectors.json")
        var checked = 0
        for row in Self.rows(vectors["fromWindows"]) {
            let rms = (row["windowRms"] as? [Any] ?? []).map { Self.number($0) }
            let keep = audioTrailingSilenceTrimPointFromWindows(
                windowRms: rms,
                sampleCount: UInt64(Self.int64(row["sampleCount"])),
                sampleRate: UInt32(Self.int64(row["sampleRate"])))
            #expect(Int64(keep) == Self.int64(row["keep"]), "\(row["name"] ?? "?")")
            checked += 1
        }
        for row in Self.rows(vectors["fromSamples"]) {
            var samples: [Float] = []
            for segment in Self.rows(row["segments"]) {
                samples += Array(repeating: Float(Self.number(segment["value"])), count: Int(Self.int64(segment["count"])))
            }
            let keep = audioTrailingSilenceTrimPoint(samples: samples, sampleRate: UInt32(Self.int64(row["sampleRate"])))
            #expect(Int64(keep) == Self.int64(row["keep"]), "\(row["name"] ?? "?")")
            checked += 1
        }
        #expect(checked >= 16)
    }

    // MARK: - History retention

    @Test func historyRetentionMatchesTheVectors() throws {
        let vectors = try Self.load("history-retention-vectors.json")
        let units: [String: AutoDeleteTimeUnit] = ["minutes": .minutes, "hours": .hours, "days": .days]
        let maximum = vectors["unitMaximum"] as? [String: Any] ?? [:]
        for (key, unit) in units {
            #expect(Int64(unit.maximumValue) == Self.int64(maximum[key]), "\(key) maximum")
        }
        for row in Self.rows(vectors["clamp"]) {
            let unit = try #require(units[row["unit"] as? String ?? ""])
            #expect(Int64(unit.clampedValue(Int(Self.int64(row["value"])))) == Self.int64(row["clamped"]), "clamp \(row)")
        }

        var items = 0
        for row in Self.rows(vectors["policies"]) {
            let name = row["name"] as? String ?? "?"
            let policy = row["policy"] as? [String: Any] ?? [:]
            let unit = try #require(units[policy["unit"] as? String ?? ""])
            let enabled = policy["enabled"] as? Bool ?? false
            let value = Self.int64(policy["value"])
            let nowSeconds = Self.number(row["now"])

            // The core's epoch form, as the vectors state it.
            let core = historyRetentionCutoff(
                policy: HwRetentionPolicy(enabled: enabled, unit: unit.coreUnit, value: value),
                nowEpochSeconds: nowSeconds)
            let want = row["cutoff"] as? NSNumber
            #expect(core == want?.doubleValue, "\(name): core cutoff")

            // The snapshot the cleanup pass uses gives the same instant.
            let snapshot = AutoDeleteSettingsSnapshot(enabled: enabled, timeUnit: unit, value: Int(value))
            let cutoff = snapshot.deletionCutoffDate(now: Date(timeIntervalSince1970: nowSeconds))
            #expect(cutoff?.timeIntervalSince1970 == want?.doubleValue, "\(name): snapshot cutoff")

            for item in Self.rows(row["items"]) {
                let created = Self.number(item["createdAt"])
                let due = core.map { historyRetentionIsDue(createdAtEpochSeconds: created, cutoffEpochSeconds: $0) } ?? false
                #expect(due == (item["due"] as? Bool), "\(name): item \(created)")
                // The delete query's own test: `date < cutoff`.
                let byDate = cutoff.map { Date(timeIntervalSince1970: created) < $0 } ?? false
                #expect(byDate == due, "\(name): item \(created) by Date")
                items += 1
            }
        }
        #expect(items >= 30)
    }

    // MARK: - Shortcut recorder rules

    private static func chord(_ value: Any?) -> HwShortcutChord? {
        guard let c = value as? [String: Any] else { return nil }
        return HwShortcutChord(
            ctrl: c["ctrl"] as? Bool ?? false,
            alt: c["alt"] as? Bool ?? false,
            shift: c["shift"] as? Bool ?? false,
            meta: c["meta"] as? Bool ?? false,
            key: c["key"] as? String ?? "")
    }

    /// This head's recorder library decides what it saves, so the verdict and
    /// stored-shortcut rows run through the core only, the way Windows and
    /// Linux call it.
    @Test func shortcutVerdictsMatchTheVectors() throws {
        let vectors = try Self.load("shortcut-rules-vectors.json")
        let verdicts: [String: HwShortcutVerdict] = [
            "accept": .accept, "ignore": .ignore, "singleModifier": .singleModifier, "typingKey": .typingKey,
        ]
        var checked = 0
        for row in Self.rows(vectors["dedicatedKeys"]) {
            let key = row["key"] as? String ?? ""
            #expect(shortcutIsDedicatedKey(key: key) == (row["dedicated"] as? Bool), "dedicated \(key)")
            checked += 1
        }
        for row in Self.rows(vectors["verdicts"]) {
            let key = row["key"] as? String ?? ""
            let count = UInt32(Self.int64(row["modifierCount"]))
            let want = try #require(verdicts[row["verdict"] as? String ?? ""])
            #expect(shortcutVerdict(modifierCount: count, key: key) == want, "verdict \(count) + \(key)")
            checked += 1
        }
        for row in Self.rows(vectors["unsafeStored"]) {
            let chord = try #require(Self.chord(row["chord"]))
            #expect(shortcutIsUnsafeStored(chord: chord) == (row["unsafe"] as? Bool), "unsafe \(chord)")
            checked += 1
        }
        #expect(checked >= 45)
    }

    /// Conflicts run through the core AND through `ShortcutConflictGuard.conflictingAction`,
    /// the lookup this head's recorder guard uses (#1474): both must name the same action.
    @Test func shortcutConflictsMatchTheVectors() throws {
        let vectors = try Self.load("shortcut-rules-vectors.json")
        var checked = 0
        for row in Self.rows(vectors["conflicts"]) {
            let name = row["name"] as? String ?? "?"
            let candidate = try #require(Self.chord(row["candidate"]))
            let editing = row["editing"] as? String
            let want = row["conflict"] as? String
            let bindings = Self.rows(row["bindings"]).map {
                HwShortcutBinding(action: $0["action"] as? String ?? "", chord: Self.chord($0["chord"]))
            }
            #expect(shortcutFirstConflict(candidate: candidate, editing: editing, bindings: bindings) == want, "\(name): core")

            // The guard only ever looks up a combo a recorder captured, never an empty one.
            let isEmpty = candidate.key.isEmpty && !candidate.ctrl && !candidate.alt && !candidate.shift && !candidate.meta
            if !isEmpty {
                let pairs: [(name: String, shortcut: HwShortcutChord?)] = bindings.map { (name: $0.action, shortcut: $0.chord) }
                let guarded: String? = ShortcutConflictGuard.conflictingAction(
                    for: candidate,
                    recording: editing,
                    bindings: pairs)
                #expect(guarded == want, "\(name): ShortcutConflictGuard")
            }
            checked += 1
        }
        #expect(checked >= 10)
    }
}
