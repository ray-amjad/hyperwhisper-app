//
//  StreamingReconnectBudgetTests.swift
//  hyperwhisperTests
//
//  The live-streaming reconnect budget, pinned (#1655).
//
//  `handleUnexpectedDisconnect` asks the shared core after every dropped
//  WebSocket whether to reconnect (`HwLiveReconnect`, macOS preset). A drop
//  after a connection that stayed up for 60 s or more is an isolated blip and
//  resets the budget (#246: a long dictation must not die from 3 blips spread
//  over an hour). Rapid drops add up, and the 4th one gives up with
//  "Connection lost after multiple retries".
//
//  The rule lives in `hw_net::live::LiveReconnect`, a sans-IO state machine
//  that takes the time as an argument, so these cases need no socket, no
//  clock and no sleep. They replay
//  `shared-conformance/live-reconnect-vectors.json`, the same file Rust
//  (`hw-core/tests/live_reconnect_vectors.rs`), Linux
//  (`HyperWhisper.LiveStreaming.Tests`) and the Windows smoke tests replay.
//

import Foundation
import Testing
@testable import HyperWhisper

@Suite("Streaming reconnect budget")
struct StreamingReconnectBudgetTests {

    struct Document: Decodable {
        let policies: [String: Policy]
        let closeVerdicts: [CloseVerdict]
        let sequences: [Sequence]
    }

    struct Policy: Decodable {
        let maxAttempts: UInt32
        let freshBudgetPerDrop: Bool
        let stableResetMs: UInt64?
        let retryFailedAttempt: Bool
        let backoffBaseMs: UInt32
        let backoff: String
        let maxReconnectsWithoutTranscript: UInt32?
    }

    struct CloseVerdict: Decodable {
        let code: UInt16
        let verdict: String
    }

    struct Sequence: Decodable {
        let name: String
        let policy: String
        let steps: [Step]
        let attempts: UInt32
    }

    struct Step: Decodable {
        let event: String
        let nowMs: UInt64?
        let closeCode: UInt16?
        let upgradeStatus: UInt16?
        let ending: Bool?
        let expect: String?
    }

    private let document: Document

    init() throws {
        let url = URL(fileURLWithPath: #filePath)
            .deletingLastPathComponent()
            .deletingLastPathComponent()
            .deletingLastPathComponent()
            .deletingLastPathComponent()
            .appendingPathComponent("shared-conformance/live-reconnect-vectors.json")
        document = try JSONDecoder().decode(Document.self, from: Data(contentsOf: url))
    }

    private static let presets: [String: HwLiveReconnectPolicy] = [
        "macos": liveReconnectPolicyMacos(),
        "windows": liveReconnectPolicyWindows(),
        "sharedDotnet": liveReconnectPolicySharedDotnet(),
    ]

    private static func describe(_ action: HwLiveReconnectAction) -> String {
        switch action {
        case let .reconnect(attempt, delayMs):
            return "reconnect \(attempt) \(delayMs)"
        case .quiet:
            return "quiet"
        case let .fail(reason):
            switch reason {
            case .creditsExhausted: return "fail creditsExhausted"
            case .maxDuration: return "fail maxDuration"
            case let .terminalClose(code): return "fail terminalClose \(code)"
            case let .upgradeRefused(refusal):
                switch refusal {
                case .insufficientCredits: return "fail upgradeRefused insufficientCredits"
                case .unauthorized: return "fail upgradeRefused unauthorized"
                }
            case .retriesExhausted: return "fail retriesExhausted"
            case .noTranscript: return "fail noTranscript"
            case .reconnectFailed: return "fail reconnectFailed"
            }
        }
    }

    @Test("The macOS preset is 60 s and 3 reconnects at 1 s, one attempt per drop")
    func macosPreset() {
        let policy = liveReconnectPolicyMacos()
        #expect(policy.stableResetMs == 60_000)
        #expect(policy.maxAttempts == 3)
        #expect(policy.backoffBaseMs == 1_000)
        #expect(policy.backoff == .constant)
        #expect(!policy.retryFailedAttempt)
        #expect(!policy.freshBudgetPerDrop)
        #expect(policy.maxReconnectsWithoutTranscript == nil)
    }

    @Test("Every preset matches the vector file")
    func presetsMatchVectors() throws {
        for (name, expected) in document.policies {
            let actual = try #require(Self.presets[name], "unknown preset \(name)")
            #expect(actual.maxAttempts == expected.maxAttempts, "\(name)")
            #expect(actual.freshBudgetPerDrop == expected.freshBudgetPerDrop, "\(name)")
            #expect(actual.stableResetMs == expected.stableResetMs, "\(name)")
            #expect(actual.retryFailedAttempt == expected.retryFailedAttempt, "\(name)")
            #expect(actual.backoffBaseMs == expected.backoffBaseMs, "\(name)")
            #expect((actual.backoff == .linear ? "linear" : "constant") == expected.backoff, "\(name)")
            #expect(actual.maxReconnectsWithoutTranscript == expected.maxReconnectsWithoutTranscript, "\(name)")
        }
    }

    @Test("Close verdicts match the vector file")
    func closeVerdictsMatchVectors() {
        for row in document.closeVerdicts {
            let verdict: String
            switch liveCloseVerdict(code: row.code) {
            case .transient: verdict = "transient"
            case .creditsExhausted: verdict = "creditsExhausted"
            case .maxDuration: verdict = "maxDuration"
            case .terminal: verdict = "terminal"
            }
            #expect(verdict == row.verdict, "close code \(row.code)")
        }
    }

    @Test("Event sequences match the vector file")
    func sequencesMatchVectors() throws {
        var checked = 0
        for sequence in document.sequences {
            let names = sequence.policy == "*" ? ["macos", "windows", "sharedDotnet"] : [sequence.policy]
            for name in names {
                let policy = try #require(Self.presets[name], "unknown preset \(name)")
                let session = HwLiveReconnect(policy: policy)
                for (index, step) in sequence.steps.enumerated() {
                    var got: String?
                    switch step.event {
                    case "connected":
                        session.onConnected(nowMs: step.nowMs ?? 0)
                    case "transcript":
                        session.onTranscript()
                    case "stop":
                        session.onStop()
                    case "drop":
                        got = Self.describe(session.onDrop(
                            nowMs: step.nowMs ?? 0,
                            closeCode: step.closeCode,
                            upgradeStatus: step.upgradeStatus,
                            ending: step.ending ?? false
                        ))
                    case "attemptFailed":
                        got = Self.describe(session.onAttemptFailed(
                            upgradeStatus: step.upgradeStatus,
                            ending: step.ending ?? false
                        ))
                    default:
                        Issue.record("\(sequence.name): unknown event \(step.event)")
                    }
                    #expect(got == step.expect, "\(sequence.name) [\(name)] step \(index)")
                }
                #expect(session.attempts() == sequence.attempts, "\(sequence.name) [\(name)] attempts")
                checked += 1
            }
        }
        #expect(checked >= 20)
    }

    @Test("The 3rd rapid drop reconnects, the 4th gives up")
    func fourthRapidDropIsExhausted() {
        let session = HwLiveReconnect(policy: liveReconnectPolicyMacos())
        session.onConnected(nowMs: 0)
        var outcomes: [String] = []
        for i in 1...4 {
            outcomes.append(Self.describe(session.onDrop(nowMs: UInt64(i) * 1_000, closeCode: nil, upgradeStatus: nil, ending: false)))
            session.onConnected(nowMs: UInt64(i) * 1_000 + 500)
        }
        #expect(outcomes == ["reconnect 1 1000", "reconnect 2 1000", "reconnect 3 1000", "fail retriesExhausted"])
    }
}
