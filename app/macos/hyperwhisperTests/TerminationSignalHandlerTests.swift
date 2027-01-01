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
        // Never send the signal before it is caught: it would end the test host.
        let caught = try await Self.waitUntil { Self.isCaught(SIGUSR2) }
        try #require(caught)

        kill(getpid(), SIGUSR2)

        let quit = try await Self.waitUntil { quits.value > 0 }
        #expect(quit)
        #expect(quits.value == 1)
        // The event can come before the delivery that puts the default action back.
        let isDefaultAgain = try await Self.waitUntil { !Self.isCaught(SIGUSR2) }
        #expect(isDefaultAgain, "a second signal must end an app whose quit is stuck")
        withExtendedLifetime(handler) {}
    }

    /// The event can run before the signal is delivered. Putting the default action
    /// back there ended the process most of the time, which one run does not show, and
    /// macOS does not report SA_RESETHAND. So read the code.
    @Test func theKernelPutsTheDefaultActionBack() throws {
        let file = "app/macos/hyperwhisper/Utilities/TerminationSignalHandler.swift"
        let install = try ProductionSource.slice(
            of: file, from: "source.setRegistrationHandler {", to: "source.setEventHandler {")
        #expect(install.contains("action.sa_flags = Int32(SA_RESETHAND)"))
        let event = try ProductionSource.slice(of: file, from: "source.setEventHandler {", to: "source.resume()")
        #expect(!event.contains("SIG_DFL"))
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
