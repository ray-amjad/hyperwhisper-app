//
//  PushToTalkCustomShortcutTests.swift
//  hyperwhisperTests
//
//  Issue #3235: the custom push-to-talk combo stayed registered system-wide
//  after push-to-talk was turned off or moved to another key, so it could
//  still start a recording and no other app could use it.
//

import Foundation
import KeyboardShortcuts
import Testing
@testable import HyperWhisper

@MainActor
@Suite("The custom push-to-talk combo is registered only in custom mode (#3235)", .serialized)
struct PushToTalkCustomShortcutTests {

    /// Runs `body` on the live shortcut store with test combos, then puts the
    /// user's own shortcuts and push-to-talk mode back.
    private func withShortcuts(
        toggle: KeyboardShortcuts.Shortcut,
        pushToTalk: KeyboardShortcuts.Shortcut,
        _ body: (AudioRecordingManager, SettingsManager) -> Void
    ) {
        let settings = SettingsManager.shared
        let mode = settings.pushToTalkMode
        let saved = [KeyboardShortcuts.Name.toggleRecordingWithTranscription, .pushToTalk].map {
            ($0, KeyboardShortcuts.getShortcut(for: $0))
        }
        let manager = AudioRecordingManager()
        manager.settingsManager = settings
        defer {
            for (name, shortcut) in saved { KeyboardShortcuts.setShortcut(shortcut, for: name) }
            settings.pushToTalkMode = mode
            if mode != .custom { KeyboardShortcuts.disable(.pushToTalk) }
            KeyboardShortcuts.enable(.toggleRecordingWithTranscription)
        }
        KeyboardShortcuts.setShortcut(toggle, for: .toggleRecordingWithTranscription)
        KeyboardShortcuts.setShortcut(pushToTalk, for: .pushToTalk)
        body(manager, settings)
    }

    private static let comboA = KeyboardShortcuts.Shortcut(.f17, modifiers: [.control, .option, .shift])
    private static let comboB = KeyboardShortcuts.Shortcut(.f18, modifiers: [.control, .option, .shift])

    @Test func turningPushToTalkOffFreesTheComboAndCustomModeTakesItBack() {
        withShortcuts(toggle: Self.comboA, pushToTalk: Self.comboB) { manager, settings in
            settings.pushToTalkMode = .custom
            manager.setupPushToTalk()
            #expect(KeyboardShortcuts.isEnabled(for: .pushToTalk))

            settings.pushToTalkMode = .disabled
            manager.setupPushToTalk()
            #expect(!KeyboardShortcuts.isEnabled(for: .pushToTalk))
            #expect(KeyboardShortcuts.isEnabled(for: .toggleRecordingWithTranscription))

            settings.pushToTalkMode = .custom
            manager.setupPushToTalk()
            #expect(KeyboardShortcuts.isEnabled(for: .pushToTalk))
        }
    }

    /// The switch brings back the key it turned off (#3307).
    @Test func turningPushToTalkOffAndOnKeepsTheChosenKey() {
        let settings = SettingsManager.shared
        let defaults = UserDefaults.standard
        let mode = settings.pushToTalkMode
        let lastModeKey = "pushToTalkLastMode"
        let lastMode = defaults.object(forKey: lastModeKey)
        defer {
            settings.pushToTalkMode = mode
            defaults.set(lastMode, forKey: lastModeKey)
        }

        // Never chosen: FN, as before.
        defaults.removeObject(forKey: lastModeKey)
        settings.pushToTalkMode = .disabled
        settings.setPushToTalkEnabled(true)
        #expect(settings.pushToTalkMode == .fn)

        for chosen in PushToTalkMode.allCases where chosen != .disabled {
            settings.pushToTalkMode = chosen
            settings.setPushToTalkEnabled(false)
            #expect(settings.pushToTalkMode == .disabled)
            // A second "off" must not forget it.
            settings.setPushToTalkEnabled(false)
            settings.setPushToTalkEnabled(true)
            #expect(settings.pushToTalkMode == chosen)
        }
    }

    /// Settings lets the record shortcut reuse the combo while push-to-talk is off.
    @Test func turningPushToTalkOffKeepsAComboTheRecordShortcutUses() {
        withShortcuts(toggle: Self.comboA, pushToTalk: Self.comboA) { manager, settings in
            settings.pushToTalkMode = .disabled
            manager.setupPushToTalk()
            #expect(KeyboardShortcuts.isEnabled(for: .toggleRecordingWithTranscription))
        }
    }
}
