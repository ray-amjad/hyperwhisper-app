//
//  TerminationSignalHandler.swift
//  hyperwhisper
//
//  Turns a SIGTERM into a normal quit (#1699). By default the signal ends the
//  process at once, so `applicationWillTerminate` never runs and
//  `local-api.json` keeps naming the dead process.
//

import Darwin
import Foundation

/// Calls `quit` for the first `signalNumber` the process gets, then puts the
/// default action back, so a second one still ends an app whose quit is stuck.
final class TerminationSignalHandler {
    private let source: DispatchSourceSignal

    /// - Parameter quit: runs off the main thread, so a busy main thread cannot
    ///   delay putting the default action back.
    init(signalNumber: Int32 = SIGTERM, quit: @escaping @Sendable () -> Void) {
        source = DispatchSource.makeSignalSource(signal: signalNumber, queue: .global(qos: .userInitiated))
        source.setRegistrationHandler {
            // The source only observes; this stops the default action. An empty
            // handler, not SIG_IGN: child processes (llama-server) would inherit
            // an ignored signal, and a caught one goes back to default in them.
            signal(signalNumber) { _ in }
        }
        source.setEventHandler {
            signal(signalNumber, SIG_DFL)
            quit()
        }
        source.resume()
    }

    deinit {
        source.cancel()
    }
}
