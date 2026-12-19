//
//  QuickCaptureRemovalTests.swift
//  hyperwhisperTests
//
//  Quick Capture was removed. A user who had it on keeps nothing behind:
//  its two settings and its stored key combo are cleared at launch.
//

import Foundation
import KeyboardShortcuts
import Testing

@testable import HyperWhisper

struct QuickCaptureRemovalTests {

    private static func scratchDefaults() throws -> (UserDefaults, String) {
        let suite = "QuickCaptureRemovalTests.\(UUID().uuidString)"
        let defaults = try #require(UserDefaults(suiteName: suite))
        return (defaults, suite)
    }

    @Test func theStoredSettingsAndComboAreCleared() throws {
        let (defaults, suite) = try Self.scratchDefaults()
        defer { defaults.removePersistentDomain(forName: suite) }
        defaults.set(true, forKey: "quickCaptureEnabled")
        defaults.set(UUID().uuidString, forKey: "quickCaptureModeId")
        defaults.set(#"{"carbonKeyCode":45,"carbonModifiers":2304}"#, forKey: "KeyboardShortcuts_quickCapture")
        defaults.set(true, forKey: "pasteResultText")

        #expect(QuickCaptureRemoval.cleanUpStoredSettings(in: defaults) == 3)

        #expect(defaults.object(forKey: "quickCaptureEnabled") == nil)
        #expect(defaults.object(forKey: "quickCaptureModeId") == nil)
        #expect(defaults.object(forKey: "KeyboardShortcuts_quickCapture") == nil)
        #expect(defaults.bool(forKey: "pasteResultText"), "an unrelated setting was touched")
    }

    @Test func aSecondLaunchHasNothingToDo() throws {
        let (defaults, suite) = try Self.scratchDefaults()
        defer { defaults.removePersistentDomain(forName: suite) }
        defaults.set(false, forKey: "quickCaptureEnabled")

        #expect(QuickCaptureRemoval.cleanUpStoredSettings(in: defaults) == 1)
        #expect(QuickCaptureRemoval.cleanUpStoredSettings(in: defaults) == 0)
    }

    @Test func theShortcutNameIsGone() {
        #expect(!KeyboardShortcuts.Name.allCases.map(\.rawValue).contains("quickCapture"))
    }
}
