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

/// Calls `quit` for the first `signalNumber` the process gets. The default action
/// is back after that one, so a second still ends an app whose quit is stuck.
final class TerminationSignalHandler {
    private let source: DispatchSourceSignal

    /// - Parameter quit: runs off the main thread, once for the signal.
    init(signalNumber: Int32 = SIGTERM, quit: @escaping @Sendable () -> Void) {
        source = DispatchSource.makeSignalSource(signal: signalNumber, queue: .global(qos: .userInitiated))
        source.setRegistrationHandler {
            // The source only observes; this stops the default action. An empty
            // handler, not SIG_IGN: child processes (llama-server) would inherit
            // an ignored signal, and a caught one goes back to default in them.
            //
            // SA_RESETHAND: the kernel puts the default action back when it
            // delivers the signal. The event handler must not do it: the event
            // can run before the delivery, and that signal then ended the
            // process without the quit.
            var action = sigaction()
            action.__sigaction_u.__sa_handler = { _ in }
            action.sa_flags = Int32(SA_RESETHAND)
            sigaction(signalNumber, &action, nil)
        }
        source.setEventHandler {
            quit()
        }
        source.resume()
    }

    deinit {
        source.cancel()
    }
}
