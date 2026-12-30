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

    /// Settings lets the record shortcut reuse the combo while push-to-talk is off.
    @Test func turningPushToTalkOffKeepsAComboTheRecordShortcutUses() {
        withShortcuts(toggle: Self.comboA, pushToTalk: Self.comboA) { manager, settings in
            settings.pushToTalkMode = .disabled
            manager.setupPushToTalk()
            #expect(KeyboardShortcuts.isEnabled(for: .toggleRecordingWithTranscription))
        }
    }
}
