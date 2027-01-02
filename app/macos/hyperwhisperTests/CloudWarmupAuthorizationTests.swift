import Foundation
import Testing
@testable import HyperWhisper

private final class CloudWarmupRecorder: @unchecked Sendable {
    static let shared = CloudWarmupRecorder()

    struct Request {
        let url: URL?
        let authorization: String?
    }

    private let lock = NSLock()
    private var received: [Request] = []

    func reset() { lock.withLock { received = [] } }
    var requests: [Request] { lock.withLock { received } }

    func record(_ request: URLRequest) {
        lock.withLock {
            received.append(Request(
                url: request.url,
                authorization: request.value(forHTTPHeaderField: "Authorization")
            ))
        }
    }
}

private final class CloudWarmupURLProtocol: URLProtocol {
    override class func canInit(with request: URLRequest) -> Bool { true }
    override class func canonicalRequest(for request: URLRequest) -> URLRequest { request }
    override func stopLoading() {}

    override func startLoading() {
        CloudWarmupRecorder.shared.record(request)
        guard let url = request.url,
              let response = HTTPURLResponse(url: url, statusCode: 204, httpVersion: "HTTP/1.1", headerFields: nil) else {
            client?.urlProtocol(self, didFailWithError: URLError(.badURL))
            return
        }
        client?.urlProtocol(self, didReceive: response, cacheStoragePolicy: .notAllowed)
        client?.urlProtocolDidFinishLoading(self)
    }
}

@MainActor
@Suite("Cloud warmup authorization", .serialized)
struct CloudWarmupAuthorizationTests {

    private func provider(active: Bool, key: String?) -> (HyperWhisperCloudProvider, URLSession) {
        CloudWarmupRecorder.shared.reset()
        let configuration = URLSessionConfiguration.ephemeral
        configuration.protocolClasses = [CloudWarmupURLProtocol.self]
        let session = URLSession(configuration: configuration)
        let licenseManager = LicenseManager(
            networkService: StubLicenseNetwork(storedKey: key),
            loadStoredLicenseOnInit: false,
            notificationCenter: NotificationCenter()
        )
        if active { licenseManager.licenseStatus = .active }
        let credits = HyperWhisperCloudManager(
            licenseManager: licenseManager,
            transport: { _ in throw URLError(.notConnectedToInternet) }
        )
        return (HyperWhisperCloudProvider(
            licenseManager: licenseManager,
            creditManager: credits,
            settingsManager: nil,
            session: session
        ), session)
    }

    private func waitForRequests(_ count: Int) async -> [CloudWarmupRecorder.Request] {
        let deadline = Date().addingTimeInterval(2)
        while Date() < deadline {
            let requests = CloudWarmupRecorder.shared.requests
            if requests.count >= count { return requests }
            try? await Task.sleep(nanoseconds: 10_000_000)
        }
        return CloudWarmupRecorder.shared.requests
    }

    @Test func hotkeyWarmupUsesTheActiveAccountKeyOnTheCloudURL() async {
        let (provider, session) = provider(active: true, key: "warmup-test-key")
        defer { session.invalidateAndCancel() }

        provider.prewarmConnection()
        let requests = await waitForRequests(1)

        #expect(requests.count == 1)
        #expect(requests.first?.url?.host == URL(string: NetworkConfig.hyperwhisperCloudURL)?.host)
        #expect(requests.first?.url?.query == nil)
        #expect(requests.first?.authorization == "Bearer warmup-test-key")
    }

    @Test func keepaliveWarmupHasNoAuthorizationHeader() async {
        let (keepaliveProvider, keepaliveSession) = provider(active: true, key: "warmup-test-key")
        defer { keepaliveSession.invalidateAndCancel() }

        keepaliveProvider.prewarmConnectionForced()
        let keepaliveRequests = await waitForRequests(1)
        #expect(keepaliveRequests.first?.authorization == nil)
    }

    @Test func hotkeyAfterKeepaliveWithoutAStoredKeySendsOneHeaderlessCheck() async {
        let (provider, session) = provider(active: true, key: nil)
        defer { session.invalidateAndCancel() }

        provider.prewarmConnectionForced()
        let keepaliveRequests = await waitForRequests(1)
        #expect(keepaliveRequests.first?.authorization == nil)

        provider.prewarmConnection()
        let requests = await waitForRequests(2)
        #expect(requests.count == 2)
        #expect(requests.last?.authorization == nil)

        provider.prewarmConnection()
        try? await Task.sleep(nanoseconds: 50_000_000)
        #expect(CloudWarmupRecorder.shared.requests.count == 2)
    }

    @Test func hotkeyAfterKeepaliveSendsOneCredentialCheckWithinTheDebounce() async {
        let (provider, session) = provider(active: true, key: "warmup-test-key")
        defer { session.invalidateAndCancel() }

        provider.prewarmConnectionForced()
        let keepaliveRequests = await waitForRequests(1)
        #expect(keepaliveRequests.first?.authorization == nil)

        provider.prewarmConnection()
        let hotkeyRequests = await waitForRequests(2)
        #expect(hotkeyRequests.count == 2)
        #expect(hotkeyRequests.last?.authorization == "Bearer warmup-test-key")

        provider.prewarmConnection()
        try? await Task.sleep(nanoseconds: 50_000_000)
        #expect(CloudWarmupRecorder.shared.requests.count == 2)
    }

    @Test func redirectGuardRemovesTheAccountKey() {
        var request = URLRequest(url: URL(string: "https://redirect.example/warmup")!)
        request.setValue("Bearer warmup-test-key", forHTTPHeaderField: "Authorization")

        #expect(AccountKeyRedirectGuard.withoutAccountKey(request).value(forHTTPHeaderField: "Authorization") == nil)
    }
}
