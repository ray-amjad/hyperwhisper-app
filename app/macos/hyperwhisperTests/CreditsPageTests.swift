//
//  CreditsPageTests.swift
//  hyperwhisperTests
//
//  "Buy credits" opens the web credits page with the account's reference, which
//  the app asks the website for on the click. These drive a real `LicenseManager`
//  through a scripted reply and record the address it would open.
//

import Foundation
import Testing
@testable import HyperWhisper

private let accountKey = "HW-ABCD-EFGH-JKLM-NPQR"
private let accountReference = "3f0e4c1a-0000-4000-8000-000000000042"
private let page = "https://www.hyperwhisper.com/credits"

private func reply(_ status: Int, _ body: String, _ request: URLRequest) -> (Data, URLResponse) {
    let response = HTTPURLResponse(
        url: request.url!, statusCode: status, httpVersion: "HTTP/1.1", headerFields: nil
    )!
    return (Data(body.utf8), response)
}

@MainActor
struct CreditsPageTests {

    // MARK: - The address

    @Test func theAddressNamesTheReference() {
        #expect(CreditsPage.accountURL(reference: accountReference)?.absoluteString
            == "\(page)?account=\(accountReference)")
    }

    @Test(arguments: [
        nil, "", "unknown", accountKey, "\(accountReference)\n", " \(accountReference)",
        "{\(accountReference)}", "\(accountReference)&license_key=\(accountKey)",
    ] as [String?])
    func anythingButAUUIDOpensThePageForAnUnknownAccount(_ reference: String?) {
        #expect(CreditsPage.accountURL(reference: reference)?.absoluteString
            == "\(page)?account=unknown")
    }

    @Test func aGuestsAddressHasTheDeviceID() {
        #expect(CreditsPage.guestURL(deviceID: "device 1")?.absoluteString
            == "\(page)?device_id=device%201")
    }

    // MARK: - The click

    @Test func aLicensedClickSendsTheKeyInTheHeaderAndOpensTheReference() async throws {
        let rig = Rig(storedKey: accountKey) { reply(200, #"{"credits":5,"account_ref":"\#(accountReference)"}"#, $0) }

        await rig.click()

        #expect(rig.opened == ["\(page)?account=\(accountReference)"])
        let request = try #require(rig.requests.first)
        #expect(rig.requests.count == 1)
        #expect(request.httpMethod == "GET")
        #expect(request.url?.absoluteString == "https://www.hyperwhisper.com/api/license/credits")
        #expect(request.value(forHTTPHeaderField: "Authorization") == "Bearer \(accountKey)")
        #expect(request.timeoutInterval == 4)
    }

    /// A website without the field, a wrong field, a refusal, a page that is not JSON.
    @Test(arguments: [
        (200, #"{"credits":5}"#),
        (200, #"{"account_ref":null}"#),
        (200, #"{"account_ref":42}"#),
        (200, #"{"account_ref":"HW-ABCD-EFGH-JKLM-NPQR"}"#),
        (200, "<html>Log in to Hotel WiFi</html>"),
        (200, ""),
        (400, #"{"error":"License key not found"}"#),
        (500, #"{"account_ref":"3f0e4c1a-0000-4000-8000-000000000042"}"#),
    ])
    func aReplyWithoutAReferenceOpensThePageForAnUnknownAccount(_ status: Int, _ body: String) async {
        let rig = Rig(storedKey: accountKey) { reply(status, body, $0) }

        await rig.click()

        #expect(rig.opened == ["\(page)?account=unknown"])
    }

    @Test func aFailedRequestOpensThePageForAnUnknownAccount() async {
        let rig = Rig(storedKey: accountKey) { _ in throw URLError(.timedOut) }

        await rig.click()

        #expect(rig.opened == ["\(page)?account=unknown"])
    }

    @Test func textThatCannotBeAKeySendsNothing() async {
        let rig = Rig(storedKey: "bad\r\nX-Other: 1") { _ in throw URLError(.badURL) }

        await rig.click()

        #expect(rig.requests.isEmpty)
        #expect(rig.opened == ["\(page)?account=unknown"])
    }

    @Test func aDoubleClickOpensOnePageAndALaterClickOpensAnother() async {
        let rig = Rig(storedKey: accountKey) { reply(200, #"{"account_ref":"\#(accountReference)"}"#, $0) }

        let first = rig.manager.openCreditsPurchasePage()
        #expect(rig.manager.openCreditsPurchasePage() == nil)
        await first?.value
        #expect(rig.opened.count == 1)
        #expect(rig.requests.count == 1)

        await rig.click()
        #expect(rig.opened.count == 2)
    }

    @Test func aGuestClickOpensTheDevicePageAtOnceAndSendsNothing() {
        let rig = Rig(storedKey: nil) { _ in throw URLError(.badURL) }
        let deviceID = rig.manager.getTranscriptionIdentifier().identifier

        #expect(rig.manager.openCreditsPurchasePage() == nil)

        #expect(rig.opened == [CreditsPage.guestURL(deviceID: deviceID)?.absoluteString])
        #expect(rig.requests.isEmpty)
    }

    // MARK: - Helpers

    /// A licence manager with a stored key (or none), a scripted website and a recorded browser.
    @MainActor
    private final class Rig {
        private(set) var manager: LicenseManager!
        private(set) var requests: [URLRequest] = []
        private(set) var opened: [String?] = []

        init(storedKey: String?, answer: @escaping (URLRequest) throws -> (Data, URLResponse)) {
            manager = LicenseManager(
                networkService: StubLicenseNetwork(storedKey: storedKey),
                loadStoredLicenseOnInit: false,
                notificationCenter: NotificationCenter(),
                creditsPageTransport: { [unowned self] request in
                    try await self.send(request, answer: answer)
                },
                openURL: { [unowned self] url in
                    #expect(!url.absoluteString.contains("HW-"))
                    self.opened.append(url.absoluteString)
                }
            )
            manager.licenseStatus = storedKey == nil ? .trial : .active
        }

        /// One click, until its work is done.
        func click() async {
            _ = await manager.openCreditsPurchasePage()?.value
        }

        private func send(
            _ request: URLRequest,
            answer: (URLRequest) throws -> (Data, URLResponse)
        ) throws -> (Data, URLResponse) {
            requests.append(request)
            return try answer(request)
        }
    }
}
