//
//  TextDeliveryGate.swift
//  hyperwhisper
//
//  Single source of truth for whether transcribed text may be delivered into
//  another application right now.
//

import Atomics
import Foundation

/// Gate that every transcript-delivery sink consults before emitting text into
/// another application.
///
/// The accessibility paste path checks this gate before sending text.
/// Currently suppressed for the entire lifetime of the first-run onboarding sheet
/// (driven by `AppState.showOnboarding`), where transcripts are surfaced inline
/// only and must never reach another app — regardless of trigger (global
/// shortcut, or the in-onboarding "give it a try" button).
///
/// The atomic flag can be read from any thread.
enum TextDeliveryGate {
    private static let suppressed = ManagedAtomic<Bool>(false)

    /// True when delivery into other apps is blocked. Safe to read from any thread.
    static var isSuppressed: Bool { suppressed.load(ordering: .acquiring) }

    /// Update the suppression state. Driven by `AppState.showOnboarding`'s `didSet`.
    static func setSuppressed(_ value: Bool) {
        suppressed.store(value, ordering: .releasing)
    }
}
