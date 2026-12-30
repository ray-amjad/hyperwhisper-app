//
//  TerminationSignalHandlerTests.swift
//  hyperwhisperTests
//
//  Issue #1699: a SIGTERM ended the app without its normal shutdown, so
//  `local-api.json` kept naming the dead process.
//

import Darwin
import Foundation
import Testing
@testable import HyperWhisper

@Suite(.serialized)
struct TerminationSignalHandlerTests {

    /// True while `signalNumber` has a handler of its own, so sending it does
    /// not end the process.
    private static func isCaught(_ signalNumber: Int32) -> Bool {
        var action = sigaction()
        sigaction(signalNumber, nil, &action)
        return action.__sigaction_u.__sa_handler != nil
    }

    private static func waitUntil(_ condition: () -> Bool) async throws -> Bool {
        for _ in 0..<3_000 {
            if condition() { return true }
            try await Task.sleep(nanoseconds: 10_000_000)
        }
        return false
    }

    /// Uses SIGUSR2 on this process, so the real SIGTERM handling is untouched.
    @Test func theFirstSignalQuitsOnceAndTheDefaultActionComesBack() async throws {
        let quits = Counter()
        let handler = TerminationSignalHandler(signalNumber: SIGUSR2) { quits.increment() }
        // Check synchronously. Waiting here hides a window where SIGUSR2
        // would still kill the host before the registration callback runs.
        try #require(Self.isCaught(SIGUSR2))

        kill(getpid(), SIGUSR2)

        let quit = try await Self.waitUntil { quits.value > 0 }
        #expect(quit)
        #expect(quits.value == 1)
        #expect(!Self.isCaught(SIGUSR2), "a second signal must end an app whose quit is stuck")
        withExtendedLifetime(handler) {}
    }

    /// The running app (this test host) catches SIGTERM.
    @Test func theAppCatchesSIGTERM() async throws {
        let caught = try await Self.waitUntil { Self.isCaught(SIGTERM) }
        #expect(caught)
    }

    /// Quitting the test host is not possible here, so read the wiring: the
    /// handler asks for the same `terminate` as Quit, and that stops the server.
    @Test func sigtermTakesTheSameQuitAsTheMenu() throws {
        let file = "app/macos/hyperwhisper/AppDelegate.swift"
        let install = try ProductionSource.slice(
            of: file, from: "TerminationSignalHandler {", to: "NSWindow.willCloseNotification")
        #expect(install.contains("#selector(NSApplication.terminate(_:))"))
        let quit = try ProductionSource.slice(
            of: file, from: "func applicationWillTerminate(", to: "func systemWillSleep(")
        #expect(quit.contains("LocalAPIServer.shared.stop()"))
    }
}

private final class Counter: @unchecked Sendable {
    private let lock = NSLock()
    private var count = 0

    var value: Int { lock.withLock { count } }

    func increment() { lock.withLock { count += 1 } }
}
