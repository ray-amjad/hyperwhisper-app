//
//  DictationFlowVectorTests.swift
//  hyperwhisperTests
//
//  Runs `shared-conformance/dictation-flow-vectors.json` (Rust-unification
//  piece 13) through the dictation coordinator in the shared Rust core
//  (`hw_input::dictation`, through the binding). macOS does not drive its
//  RecordingTranscriptionFlow through the coordinator yet; this pins the
//  decisions it will adopt, and the rows whose `decision` is not `macos` or
//  `agreed` are where today's macOS flow differs. Rust, Linux (.NET) and the
//  Windows SmokeTests replay the same file.
//

import Foundation
import Testing
@testable import HyperWhisper

struct DictationFlowVectorTests {

    private static func load() throws -> [String: Any] {
        let url = URL(fileURLWithPath: #filePath)
            .deletingLastPathComponent()
            .deletingLastPathComponent()
            .deletingLastPathComponent()
            .deletingLastPathComponent()
            .appendingPathComponent("shared-conformance/dictation-flow-vectors.json")
        let data = try Data(contentsOf: url)
        return try #require(try JSONSerialization.jsonObject(with: data) as? [String: Any])
    }

    private static func merge(_ base: [String: Any], _ overrides: Any?) -> [String: Any] {
        var merged = base
        if let extra = overrides as? [String: Any] {
            for (key, value) in extra { merged[key] = value }
        }
        return merged
    }

    private static func flag(_ values: [String: Any], _ key: String) -> Bool {
        (values[key] as? Bool) ?? false
    }

    private static func config(_ values: [String: Any]) -> HwDictationConfig {
        HwDictationConfig(
            streamingEnabled: flag(values, "streaming_enabled"),
            soundEffects: flag(values, "sound_effects"),
            minRecordingMs: (values["min_recording_ms"] as? NSNumber)?.uint64Value ?? 0,
            postProcess: flag(values, "post_process"),
            insertText: flag(values, "insert_text"),
            speechCheck: flag(values, "speech_check"))
    }

    private static func state(_ values: [String: Any]) throws -> HwDictationState {
        let phaseName = (values["phase"] as? String) ?? ""
        let phase = try #require(dictationPhaseFromWire(name: phaseName), "unknown phase \(phaseName)")
        return HwDictationState(
            phase: phase,
            kind: (values["kind"] as? String) == "streaming" ? .streaming : .batch,
            toggleHeld: flag(values, "toggle_held"),
            streamLost: flag(values, "stream_lost"),
            stopPending: flag(values, "stop_pending"),
            cancelRequested: flag(values, "cancel_requested"),
            recordingStartedMs: (values["recording_started_ms"] as? NSNumber)?.uint64Value,
            postProcess: flag(values, "post_process"),
            insertText: flag(values, "insert_text"),
            speechCheck: flag(values, "speech_check"))
    }

    @Test("The binding's defaults are the vector file's defaults")
    func defaultsMatch() throws {
        let defaults = try #require(try Self.load()["defaults"] as? [String: Any])
        let config = try #require(defaults["config"] as? [String: Any])
        let initial = try #require(defaults["initial"] as? [String: Any])
        let initialState = try Self.state(initial)
        #expect(dictationDefaultConfig() == Self.config(config))
        #expect(dictationInitialState() == initialState)
    }

    @Test("Every event sequence produces the vector file's effects and phases")
    func sequencesMatch() throws {
        let document = try Self.load()
        let defaults = try #require(document["defaults"] as? [String: Any])
        let defaultConfig = try #require(defaults["config"] as? [String: Any])
        let defaultInitial = try #require(defaults["initial"] as? [String: Any])
        let cases = try #require(document["cases"] as? [[String: Any]])
        #expect(cases.count >= 50)

        for vector in cases {
            let name = (vector["name"] as? String) ?? "?"
            let caseConfig = Self.merge(defaultConfig, vector["config"])
            var state = try Self.state(Self.merge(defaultInitial, vector["initial"]))
            let steps = try #require(vector["steps"] as? [[String: Any]], "\(name): no steps")
            for (index, row) in steps.enumerated() {
                let eventName = (row["event"] as? String) ?? ""
                let event = try #require(dictationEventFromWire(name: eventName), "\(name): unknown event \(eventName)")
                let result = dictationStep(
                    state: state,
                    config: Self.config(Self.merge(caseConfig, row["config"])),
                    event: event,
                    nowMs: (row["now_ms"] as? NSNumber)?.uint64Value ?? 0)
                let effects = result.effects.map { dictationEffectWireName(effect: $0) }
                let expected = (row["effects"] as? [String]) ?? []
                #expect(effects == expected, "\(name) step \(index) (\(eventName)): effects")
                #expect(
                    dictationPhaseWireName(phase: result.state.phase) == (row["phase"] as? String),
                    "\(name) step \(index) (\(eventName)): phase")
                if let held = row["toggle_held"] as? Bool {
                    #expect(result.state.toggleHeld == held, "\(name) step \(index): toggle_held")
                }
                if let lost = row["stream_lost"] as? Bool {
                    #expect(result.state.streamLost == lost, "\(name) step \(index): stream_lost")
                }
                if let pending = row["stop_pending"] as? Bool {
                    #expect(result.state.stopPending == pending, "\(name) step \(index): stop_pending")
                }
                if let cancel = row["cancel_requested"] as? Bool {
                    #expect(result.state.cancelRequested == cancel, "\(name) step \(index): cancel_requested")
                }
                state = result.state
            }
        }
    }
}
