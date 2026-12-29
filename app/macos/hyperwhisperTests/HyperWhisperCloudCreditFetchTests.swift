//
//  HyperWhisperCloudCreditFetchTests.swift
//  hyperwhisperTests
//
//  #687: the credit fetch maps every reply from the usage endpoint to one
//  `HyperWhisperCloudError`, and `refreshServerLicenseCache` must reach the
//  server even when a fetch is cached. These drive a real
//  `HyperWhisperCloudManager` through a scripted transport, so each rule runs
//  in production code. The identifier is a dummy: in production it is the
//  account key, a paid-service bearer credential.
//

import Foundation
import Testing
@testable import HyperWhisper

@MainActor
struct HyperWhisperCloudCreditFetchTests {

    private static let identifier = "test-identifier"

    @Test func non200WithMessageThrowsThatMessage() async {
        let server = ScriptedCreditServer([.reply(402, #"{"message":"Out of credits"}"#)])
        let error = await fetchError(server)
        #expect(serverErrorMessage(error) == "Out of credits")
    }

    @Test func non200WithOnlyErrorKeyFallsBackToIt() async {
        let server = ScriptedCreditServer([.reply(402, #"{"error":"not entitled"}"#)])
        let error = await fetchError(server)
        #expect(serverErrorMessage(error) == "not entitled")
    }

    @Test func non200WithNonJSONBodyThrowsHTTPStatus() async {
        let server = ScriptedCreditServer([.reply(503, "<html>Service Unavailable</html>")])
        let error = await fetchError(server)
        #expect(serverErrorMessage(error) == "HTTP 503")
    }

    @Test func urlErrorThrowsTransientNetwork() async {
        let server = ScriptedCreditServer([.fail(URLError(.timedOut))])
        let error = await fetchError(server)
        guard case .transientNetwork = error else {
            Issue.record("expected transientNetwork, got \(String(describing: error))")
            return
        }
    }

    @Test func undecodable200ThrowsInvalidResponse() async {
        let server = ScriptedCreditServer([.reply(200, #"{"credits_remaining":"lots"}"#)])
        let error = await fetchError(server)
        guard case .invalidResponse = error else {
            Issue.record("expected invalidResponse, got \(String(describing: error))")
            return
        }
    }

    @Test func licenseCacheRefreshBypassesWarmCacheAndRejectsUnlicensedAccount() async throws {
        let server = ScriptedCreditServer([
            .reply(200, Self.creditsJSON(isLicensed: false)),
            .reply(200, Self.creditsJSON(isLicensed: false)),
        ])
        let manager = makeManager(server)

        // Warm the 60 s cache, and show it is warm: a second plain fetch is
        // answered from it without reaching the server.
        _ = try await manager.fetchCredits()
        _ = try await manager.fetchCredits()
        #expect(server.requests.count == 1)

        var thrown: Error?
        do {
            try await manager.refreshServerLicenseCache(for: Self.identifier)
        } catch {
            thrown = error
        }

        #expect(server.requests.count == 2)
        // A device id stays in the query and is never sent as an account key.
        #expect(server.requests.first?.url?.query?.hasPrefix("identifier=") == true)
        #expect(server.requests.first?.value(forHTTPHeaderField: "Authorization") == nil)

        // The account key is in the header, and nowhere in the URL (#2012).
        let refresh = try #require(server.requests.last)
        #expect(refresh.value(forHTTPHeaderField: "Authorization") == "Bearer \(Self.identifier)")
        #expect(refresh.url?.query == "force_refresh=true")

        guard case .invalidResponse(let message) = thrown as? HyperWhisperCloudError else {
            Issue.record("expected invalidResponse, got \(String(describing: thrown))")
            return
        }
        #expect(message == "Server license-cache refresh did not confirm a licensed account")
    }

    /// The server's answer to an unknown key, with no request and no crash.
    @Test(arguments: ["two words", "bad\r\nX-Evil: 1", "cl\u{e9}", ""])
    func textThatCannotBeAKeyIsAnInvalidKey(_ text: String) async {
        let server = ScriptedCreditServer([])
        let manager = makeManager(server)
        do {
            try await manager.refreshServerLicenseCache(for: text)
            Issue.record("refreshServerLicenseCache returned instead of throwing")
        } catch {
            #expect(serverErrorMessage(error as? HyperWhisperCloudError)
                == "The provided license key is invalid or expired")
        }
        #expect(server.requests.isEmpty)
    }

    @Test func aRedirectDropsTheAccountKeyAndKeepsTheOtherHeaders() throws {
        var request = URLRequest(url: try #require(URL(string: "https://elsewhere.invalid/usage")))
        request.setValue("Bearer \(Self.identifier)", forHTTPHeaderField: "Authorization")
        request.setValue("application/json", forHTTPHeaderField: "Accept")
        let followed = AccountKeyRedirectGuard.withoutAccountKey(request)
        #expect(followed.url == request.url)
        #expect(followed.value(forHTTPHeaderField: "Authorization") == nil)
        #expect(followed.value(forHTTPHeaderField: "Accept") == "application/json")
    }

    // MARK: - Helpers

    private func makeManager(_ server: ScriptedCreditServer) -> HyperWhisperCloudManager {
        HyperWhisperCloudManager(
            licenseManager: LicenseManager(
                networkService: StubLicenseNetwork(),
                loadStoredLicenseOnInit: false,
                notificationCenter: NotificationCenter()
            ),
            transport: { try await server.send($0) }
        )
    }

    private func fetchError(_ server: ScriptedCreditServer) async -> HyperWhisperCloudError? {
        let manager = makeManager(server)
        do {
            _ = try await manager.fetchCredits(forceRefresh: true)
            Issue.record("fetchCredits returned instead of throwing")
            return nil
        } catch let error as HyperWhisperCloudError {
            #expect(server.requests.count == 1)
            return error
        } catch {
            Issue.record("expected HyperWhisperCloudError, got \(error)")
            return nil
        }
    }

    private func serverErrorMessage(_ error: HyperWhisperCloudError?) -> String? {
        guard case .serverError(let message) = error else {
            Issue.record("expected serverError, got \(String(describing: error))")
            return nil
        }
        return message
    }

    private static func creditsJSON(isLicensed: Bool) -> String {
        """
        {"credits_remaining":120.5,"minutes_remaining":12,"credits_per_minute":10,\
        "is_licensed":\(isLicensed),"is_anonymous":\(!isLicensed)}
        """
    }
}

/// Answers each credit request with the next scripted reply, and records it.
@MainActor
private final class ScriptedCreditServer {
    enum Reply {
        case reply(Int, String)
        case fail(Error)
    }

    private var replies: [Reply]
    private(set) var requests: [URLRequest] = []

    init(_ replies: [Reply]) {
        self.replies = replies
    }

    func send(_ request: URLRequest) async throws -> (Data, URLResponse) {
        requests.append(request)
        guard !replies.isEmpty else {
            throw URLError(.resourceUnavailable)
        }
        switch replies.removeFirst() {
        case .fail(let error):
            throw error
        case .reply(let status, let body):
            let url = request.url ?? URL(string: "https://example.invalid")!
            let response = HTTPURLResponse(url: url, statusCode: status, httpVersion: "HTTP/1.1", headerFields: nil)!
            return (Data(body.utf8), response)
        }
    }
}
