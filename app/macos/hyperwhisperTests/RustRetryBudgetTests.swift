//
//  RustRetryBudgetTests.swift
//  hyperwhisperTests
//

import Foundation
import Testing
@testable import HyperWhisper

struct RustRetryBudgetTests {

    @Test func jitteredSleepCannotExceedTheRemainingBudget() {
        let admitted = RustRetry.admittedSleepMs(
            coreDelayMs: 10_000,
            sleptMs: 20_000,
            budgetMs: 30_000,
            jitterUnit: 1
        )

        #expect(admitted == 10_000)
        #expect(20_000 + admitted == 30_000)
    }

    @Test func unboundedSleepKeepsTheFullJitter() {
        let admitted = RustRetry.admittedSleepMs(
            coreDelayMs: 10_000,
            sleptMs: 20_000,
            budgetMs: 0,
            jitterUnit: 1
        )

        #expect(admitted == 13_000)
    }

    // MARK: - RustRetry.perform: the driver's transport caps and recovery hook

    /// Counts what one `RustRetry.perform` call did. The seams (`execute`,
    /// `sleep`) run on the caller's task, one at a time.
    private final class Calls {
        var executes = 0
        var hookCodes: [URLError.Code] = []
        var sleeps: [UInt64] = []
    }

    private static let request = HttpRequest(method: .post, url: "https://example.invalid/v1", headers: [], body: .empty)

    /// Every attempt throws `failure(attemptNumber)`; nothing really sleeps.
    private static func performFailing(_ calls: Calls, _ failure: @escaping (Int) -> Error) async -> Error? {
        do {
            _ = try await RustRetry.perform(
                session: URLSession.shared,
                buildRequest: { request },
                parseError: { _ in TranscriptionError.invalidResponse(details: "unexpected HTTP give-up") },
                onTransportError: { error in calls.hookCodes.append(error.code) },
                execute: { _, _ in
                    calls.executes += 1
                    throw failure(calls.executes)
                },
                sleep: { delayMs in calls.sleeps.append(delayMs) }
            )
            return nil
        } catch {
            return error
        }
    }

    @Test func fourConnectionFailuresGiveUpAsTransientNetwork() async {
        let calls = Calls()
        let error = await Self.performFailing(calls) { _ in URLError(.cannotConnectToHost) }

        guard case .transientNetwork? = error as? TranscriptionError else {
            Issue.record("expected transientNetwork, got \(String(describing: error))")
            return
        }
        #expect(calls.executes == 4)
        #expect(calls.sleeps.count == 3)
        #expect(calls.hookCodes == [.cannotConnectToHost])
    }

    @Test func twoTimeoutsGiveUpAsTransientNetwork() async {
        let calls = Calls()
        let error = await Self.performFailing(calls) { _ in URLError(.timedOut) }

        guard case .transientNetwork? = error as? TranscriptionError else {
            Issue.record("expected transientNetwork, got \(String(describing: error))")
            return
        }
        #expect(calls.executes == 2)
        #expect(calls.sleeps.count == 1)
        #expect(calls.hookCodes == [.timedOut])
    }

    @Test func unreadableAudioFileFailsAtOnceAsAudioFileNotFound() async {
        let calls = Calls()
        let error = await Self.performFailing(calls) { _ in
            NSError(domain: NSCocoaErrorDomain, code: NSFileReadNoSuchFileError)
        }

        guard case .audioFileNotFound? = error as? TranscriptionError else {
            Issue.record("expected audioFileNotFound, got \(String(describing: error))")
            return
        }
        #expect(calls.executes == 1)
        #expect(calls.sleeps.isEmpty)
        #expect(calls.hookCodes.isEmpty)
    }

    /// A non-`URLError` transport failure must not spend the one-shot hook: the
    /// first `URLError` after it still gets the DNS/session reset, once.
    @Test func recoveryHookIsSpentOnlyOnAURLError() async {
        let calls = Calls()
        let error = await Self.performFailing(calls) { attempt -> Error in
            if attempt == 1 {
                return TranscriptionError.invalidResponse(details: "Non-HTTP response")
            }
            return URLError(.networkConnectionLost)
        }

        guard case .transientNetwork? = error as? TranscriptionError else {
            Issue.record("expected transientNetwork, got \(String(describing: error))")
            return
        }
        #expect(calls.executes == 4)
        #expect(calls.hookCodes == [.networkConnectionLost])
    }

    // MARK: - shared-conformance/cloud-attempt-vectors.json

    /// Replays the cloud attempt vectors (Rust-unification piece 11) through the
    /// same `cloudAttemptNext` that `RustRetry.perform` drives. Rust, Linux
    /// (`HyperWhisper.SharedCore.Tests`) and the Windows smoke tests replay the
    /// same file.
    @Test func cloudAttemptVectorsMatchTheCore() throws {
        let url = URL(fileURLWithPath: #filePath)
            .deletingLastPathComponent()
            .deletingLastPathComponent()
            .deletingLastPathComponent()
            .deletingLastPathComponent()
            .appendingPathComponent("shared-conformance/cloud-attempt-vectors.json")
        let root = try #require(
            try JSONSerialization.jsonObject(with: Data(contentsOf: url)) as? [String: Any]
        )

        let defaults = cloudAttemptDefaultPolicy()
        let pinned = try #require(root["defaultPolicy"] as? [String: Any])
        #expect((pinned["budgetMs"] as? NSNumber)?.uint64Value == defaults.budgetMs)
        #expect((pinned["maxConnectionFailures"] as? NSNumber)?.uint32Value == defaults.maxConnectionFailures)
        #expect((pinned["maxTimeoutFailures"] as? NSNumber)?.uint32Value == defaults.maxTimeoutFailures)

        let cases = try #require(root["cases"] as? [[String: Any]])
        #expect(cases.count >= 10)
        for testCase in cases {
            let name = testCase["name"] as? String ?? "?"
            var policy = defaults
            if let p = testCase["policy"] as? [String: Any] {
                policy = HwCloudAttemptPolicy(
                    budgetMs: (p["budgetMs"] as? NSNumber)?.uint64Value ?? 0,
                    maxConnectionFailures: (p["maxConnectionFailures"] as? NSNumber)?.uint32Value ?? 0,
                    maxTimeoutFailures: (p["maxTimeoutFailures"] as? NSNumber)?.uint32Value ?? 0
                )
            }
            let jitter = (testCase["jitterUnit"] as? NSNumber)?.doubleValue ?? 0
            var state = cloudAttemptInitialState()
            let steps = try #require(testCase["steps"] as? [[String: Any]])
            for (index, step) in steps.enumerated() {
                let outcome = try Self.outcome(try #require(step["outcome"] as? [String: Any]))
                let result = cloudAttemptNext(policy: policy, state: state, outcome: outcome, jitterUnit: jitter)
                state = result.state
                let expected = try #require(step["expected"] as? [String: Any])
                let label = "\(name) step \(index)"
                #expect(
                    Self.actionDictionary(result.action) as NSDictionary == (expected["action"] as? NSDictionary),
                    "\(label): action \(result.action)"
                )
                #expect(
                    Self.stateDictionary(result.state) as NSDictionary == (expected["state"] as? NSDictionary),
                    "\(label): state \(result.state)"
                )
            }
        }
    }

    private struct UnknownOutcome: Error {}

    private static func outcome(_ o: [String: Any]) throws -> HwCloudAttemptOutcome {
        switch o["kind"] as? String {
        case "response":
            return .response(
                status: (o["status"] as? NSNumber)?.uint16Value ?? 0,
                body: o["body"] as? String ?? "",
                retryAfterSecs: (o["retryAfterSecs"] as? NSNumber)?.int64Value
            )
        case "connection": return .transport(failure: .connection)
        case "timeout": return .transport(failure: .timeout)
        case "localFile": return .transport(failure: .localFile)
        default: throw UnknownOutcome()
        }
    }

    private static func actionDictionary(_ action: HwCloudAttemptAction) -> [String: Any] {
        switch action {
        case .accept:
            return ["kind": "accept"]
        case let .retry(delayMs, runRecoveryHook):
            return ["kind": "retry", "delayMs": NSNumber(value: delayMs), "runRecoveryHook": runRecoveryHook]
        case let .giveUp(reason, failure):
            let reasonName: String
            switch reason {
            case .policy: reasonName = "policy"
            case .budget: reasonName = "budget"
            case .connectionCap: reasonName = "connectionCap"
            case .timeoutCap: reasonName = "timeoutCap"
            case .localFile: reasonName = "localFile"
            }
            let failureDictionary: [String: Any]
            switch failure {
            case let .http(status, retryAfterSecs):
                failureDictionary = [
                    "kind": "http",
                    "status": NSNumber(value: status),
                    "retryAfterSecs": retryAfterSecs.map { NSNumber(value: $0) as Any } ?? NSNull(),
                ]
            case let .network(timedOut, failures):
                failureDictionary = ["kind": "network", "timedOut": timedOut, "failures": NSNumber(value: failures)]
            case .audioFileUnreadable:
                failureDictionary = ["kind": "audioFileUnreadable"]
            }
            return ["kind": "giveUp", "reason": reasonName, "failure": failureDictionary]
        }
    }

    private static func stateDictionary(_ s: HwCloudAttemptState) -> [String: Any] {
        [
            "attempt": NSNumber(value: s.attempt),
            "sleptMs": NSNumber(value: s.sleptMs),
            "connectionFailures": NSNumber(value: s.connectionFailures),
            "timeoutFailures": NSNumber(value: s.timeoutFailures),
            "recoveryRequested": s.recoveryRequested,
        ]
    }

    // MARK: - shared-conformance/cloud-preflight-vectors.json

    /// Replays the cloud preflight and error-kind vectors (Rust-unification
    /// piece 11 part 2) through `cloudPreflightPlan` / `cloudErrorMap`, and
    /// checks the `TranscriptionError` case macOS builds from each kind and
    /// block reason against the file's `macos` column
    /// (`RustCoreMapping.mapTranscriptionError` / `.preflightError`). Rust,
    /// Linux (`HyperWhisper.SharedCore.Tests`) and the Windows smoke tests
    /// replay the same file.
    @Test func cloudPreflightVectorsMatchTheCore() throws {
        let url = URL(fileURLWithPath: #filePath)
            .deletingLastPathComponent()
            .deletingLastPathComponent()
            .deletingLastPathComponent()
            .deletingLastPathComponent()
            .appendingPathComponent("shared-conformance/cloud-preflight-vectors.json")
        let root = try #require(
            try JSONSerialization.jsonObject(with: Data(contentsOf: url)) as? [String: Any]
        )

        let preflight = try #require(root["preflight"] as? [[String: Any]])
        #expect(preflight.count >= 40)
        for testCase in preflight {
            let name = testCase["name"] as? String ?? "?"
            let f = try #require(testCase["facts"] as? [String: Any])
            let facts = HwCloudPreflightFacts(
                provider: (f["provider"] as? String).flatMap { Self.vectorProviders[$0] },
                apiKeyPresent: f["apiKeyPresent"] as? Bool ?? false,
                accountPresent: f["accountPresent"] as? Bool,
                health: try #require(Self.vectorHealth[f["health"] as? String ?? ""]),
                providerReady: f["providerReady"] as? Bool,
                online: f["online"] as? Bool
            )
            let expect = try #require(testCase["expect"] as? [String: Any])
            switch cloudPreflightPlan(facts: facts) {
            case let .ready(provider, credential):
                let ready = expect["ready"] as? [String: Any]
                #expect(ready?["provider"] as? String == Self.providerName(provider), "\(name)")
                #expect(ready?["credential"] as? String == (credential == .apiKey ? "apiKey" : "account"), "\(name)")
            case let .blocked(provider, reason):
                let blocked = expect["blocked"] as? [String: Any]
                #expect(blocked != nil, "\(name): blocked, expected \(expect)")
                #expect(blocked?["provider"] as? String == provider.map(Self.providerName), "\(name)")
                #expect(blocked?["reason"] as? String == Self.reasonName(reason), "\(name)")
            }
        }

        let errors = try #require(root["errors"] as? [[String: Any]])
        #expect(errors.count >= 10)
        for testCase in errors {
            let name = testCase["name"] as? String ?? "?"
            let error = try Self.vectorError(try #require(testCase["error"] as? [String: Any]))
            let http = (testCase["httpStatus"] as? NSNumber)?.intValue
            let insufficient = testCase["insufficientCredits"] as? Bool ?? false
            let mapping = cloudErrorMap(
                error: error,
                httpStatus: http.flatMap { UInt16(exactly: $0) },
                insufficientCredits: insufficient
            )
            let expect = try #require(testCase["expect"] as? [String: Any])
            #expect(Self.kindName(mapping.kind) == expect["kind"] as? String, "\(name)")
            #expect(mapping.status.map { Int($0) } == (expect["status"] as? NSNumber)?.intValue, "\(name)")
            #expect(mapping.retryAfterSecs.map { Int($0) } == (expect["retryAfterSecs"] as? NSNumber)?.intValue, "\(name)")
            #expect(mapping.detail == expect["detail"] as? String, "\(name)")

            let native = RustCoreMapping.mapTranscriptionError(
                error,
                providerName: "Deepgram",
                insufficientCredits: insufficient,
                httpStatus: http
            )
            let want = (testCase["native"] as? [String: Any])?["macos"] as? String
            #expect(Self.caseName(native) == want, "\(name): macOS builds \(native)")
            // The status / Retry-After the macOS case carries must be the core's.
            let wantStatus = (expect["status"] as? NSNumber)?.intValue
            switch native {
            case let .unauthorized(_, statusCode):
                #expect(statusCode == wantStatus, "\(name): unauthorized status")
            case let .serverError(statusCode, message):
                #expect(statusCode == wantStatus, "\(name): serverError status")
                if let detail = expect["detail"] as? String {
                    #expect(message == detail, "\(name): serverError message")
                }
            case let .rateLimited(retryAfter):
                #expect(retryAfter == (expect["retryAfterSecs"] as? NSNumber)?.intValue, "\(name): retryAfter")
            case let .invalidResponse(details):
                #expect(details == (expect["detail"] as? String ?? ""), "\(name): invalidResponse details")
            default:
                break
            }
        }

        let blocks = try #require(root["blockErrors"] as? [[String: Any]])
        for row in blocks {
            guard let want = row["macos"] as? String else { continue }
            let reasonName = row["reason"] as? String ?? "?"
            let reason = try #require(Self.vectorReasons.first { Self.reasonName($0) == reasonName })
            let native = RustCoreMapping.preflightError(
                reason,
                providerDisplayName: "Deepgram",
                providerName: "Deepgram"
            )
            #expect(Self.caseName(native) == want, "block \(reasonName): macOS builds \(native)")
        }
    }

    /// `requiresAPIKey` now asks the core; the three account providers are
    /// the only ones without a key of their own.
    @Test func requiresAPIKeyFollowsTheCoreCredentialRule() {
        #expect(!CloudProvider.hyperwhisper.requiresAPIKey)
        #expect(!CloudProvider.microsoftAzureSpeech.requiresAPIKey)
        #expect(!CloudProvider.googleSpeech.requiresAPIKey)
        #expect(CloudProvider.openai.requiresAPIKey)
        #expect(CloudProvider.meta.requiresAPIKey)
        #expect(CloudProvider.geminiTranscribe.requiresAPIKey)
    }

    private static let vectorProviders: [String: HwProvider] = [
        "hyperWhisperCloud": .hyperWhisperCloud, "openai": .openai, "groq": .groq,
        "elevenlabs": .elevenlabs, "mistral": .mistral, "grok": .grok, "deepgram": .deepgram,
        "soniox": .soniox, "assemblyai": .assemblyai, "gemini": .gemini, "azureMai": .azureMai,
        "googleChirp": .googleChirp, "geminiTranscribe": .geminiTranscribe,
        "geminiTranscribeLive": .geminiTranscribeLive, "meta": .meta,
    ]

    private static func providerName(_ provider: HwProvider) -> String {
        vectorProviders.first { $0.value == provider }?.key ?? "?"
    }

    private static let vectorHealth: [String: HwCloudPreflightHealth] = [
        "notChecked": .notChecked, "unknown": .unknown, "checking": .checking,
        "configured": .configured, "healthy": .healthy, "unauthorized": .unauthorized,
        "unreachable": .unreachable, "notInstalled": .notInstalled,
    ]

    private static let vectorReasons: [HwCloudBlockReason] = [
        .unknownProvider, .apiKeyMissing, .accountRequired, .unauthorized, .unreachable,
        .notInstalled, .healthUnknown, .providerNotReady, .offline,
    ]

    private static func reasonName(_ reason: HwCloudBlockReason) -> String {
        switch reason {
        case .unknownProvider: return "unknownProvider"
        case .apiKeyMissing: return "apiKeyMissing"
        case .accountRequired: return "accountRequired"
        case .unauthorized: return "unauthorized"
        case .unreachable: return "unreachable"
        case .notInstalled: return "notInstalled"
        case .healthUnknown: return "healthUnknown"
        case .providerNotReady: return "providerNotReady"
        case .offline: return "offline"
        }
    }

    private static func kindName(_ kind: HwCloudErrorKind) -> String {
        switch kind {
        case .unauthorized: return "unauthorized"
        case .quotaExceeded: return "quotaExceeded"
        case .insufficientCredits: return "insufficientCredits"
        case .fileTooLarge: return "fileTooLarge"
        case .rateLimited: return "rateLimited"
        case .providerUnavailable: return "providerUnavailable"
        case .noSpeech: return "noSpeech"
        case .invalidRequest: return "invalidRequest"
        case .invalidResponse: return "invalidResponse"
        }
    }

    private struct UnknownVectorError: Error {}

    private static func vectorError(_ e: [String: Any]) throws -> HwTranscriptionError {
        switch e["type"] as? String {
        case "unauthorized": return .Unauthorized
        case "quotaExceeded": return .QuotaExceeded
        case "fileTooLarge": return .FileTooLarge
        case "rateLimited": return .RateLimited(retryAfterSecs: (e["retryAfterSecs"] as? NSNumber)?.uint64Value)
        case "providerUnavailable": return .ProviderUnavailable(status: (e["status"] as? NSNumber)?.uint16Value ?? 0)
        case "noSpeech": return .NoSpeech
        case "badRequest":
            return .BadRequest(status: (e["status"] as? NSNumber)?.uint16Value ?? 0, message: e["message"] as? String ?? "")
        case "parse": return .Parse(message: e["message"] as? String ?? "")
        default: throw UnknownVectorError()
        }
    }

    /// The `TranscriptionError` case name the vector file's `macos` column uses.
    private static func caseName(_ error: TranscriptionError) -> String {
        switch error {
        case .unauthorized: return "unauthorized"
        case .quotaExceeded: return "quotaExceeded"
        case .insufficientCredits: return "insufficientCredits"
        case .audioFileTooLarge: return "audioFileTooLarge"
        case .rateLimited: return "rateLimited"
        case .serverError: return "serverError"
        case .noSpeechDetected: return "noSpeechDetected"
        case .invalidResponse: return "invalidResponse"
        case .apiKeyMissing: return "apiKeyMissing"
        case .transientNetwork: return "transientNetwork"
        case .modelNotDownloaded: return "modelNotDownloaded"
        case .providerNotAvailable: return "providerNotAvailable"
        default: return "other"
        }
    }
}
