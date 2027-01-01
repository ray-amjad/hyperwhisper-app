//
//  RemovedHelperTests.swift
//  hyperwhisperTests
//

import Foundation
import Testing

struct RemovedHelperTests {
    // Include documentation so examples cannot point callers back to a removed entry point.
    @Test func unusedEntryPointsAndTheirExamplesStayRemoved() throws {
        let checks = [
            ("Utilities/AccessibilityHelper+Paste", #"\bsendTab\b"#),
            ("Utilities/AccessibilityHelper+Permissions", #"\bcancelAccessibilityPermissionPolling\b"#),
            ("Utilities/TextInputService", #"\bsendTab\b|\btypeTextAsync\b"#),
            ("Utilities/TextDeliveryGate", #"\btypeTextAsync\b"#),
            ("Managers/LocalAPI/LocalAPIOriginGuard", #"\bisAllowed\b"#),
            ("Managers/Transcription/Providers/Local/ParakeetProvider", #"\bisLoaded\b"#)
        ]
        for (file, pattern) in checks {
            let source = try ProductionSource.text(of: ProductionSource.url("app/macos/hyperwhisper/\(file).swift"))
            #expect(source.range(of: pattern, options: .regularExpression) == nil, "\(file) still references \(pattern)")
        }
    }
}
