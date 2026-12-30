//
//  TerminationSignalHandler.swift
//  hyperwhisper
//
//  Turns a SIGTERM into a normal quit (#1699). By default the signal ends the
//  process at once, so `applicationWillTerminate` never runs and
//  `local-api.json` keeps naming the dead process.
//

import Foundation

/// Calls `quit` for the first `signalNumber` the process gets, then puts the
/// default action back, so a second one still ends an app whose quit is stuck.
final class TerminationSignalHandler {
    private let source: DispatchSourceSignal

    /// - Parameter quit: runs off the main thread, so a busy main thread cannot
    ///   delay putting the default action back.
    init(signalNumber: Int32 = SIGTERM, quit: @escaping @Sendable () -> Void) {
        source = DispatchSource.makeSignalSource(signal: signalNumber, queue: .global(qos: .userInitiated))
        // Install before resume. Waiting for the registration callback leaves
        // the default exit action live. A caught signal resets on exec, so
        // children such as llama-server still get the default action.
        signal(signalNumber) { _ in }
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
