//
//  PushToTalkCustomShortcutTests.swift
//  hyperwhisperTests
//
//  Issue #3235: the custom push-to-talk combo stayed registered system-wide
//  after push-to-talk was turned off or moved to another key, so it could
//  still start a recording and no other app could use it.
//

import CoreGraphics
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

    @Test func rightCommandIsSelectableAndUsesTheExistingShortcutStore() {
        let right = KeyboardShortcuts.Shortcut(.rightCommand, modifiers: [])
        withShortcuts(toggle: right, pushToTalk: Self.comboB) { _, _ in
            #expect(KeyboardShortcuts.Name.toggleUsesRightCommand)
            #expect(KeyboardShortcuts.Name.toggleShortcutDescription == PushToTalkMode.rightCommand.localizedName)
            #expect(PushToTalkMode(rawValue: "rightCommand") == .rightCommand)
            #expect(PushToTalkMode.allCases.contains(.rightCommand))
            KeyboardShortcuts.setShortcut(Self.comboA, for: .toggleRecordingWithTranscription)
            #expect(!KeyboardShortcuts.Name.toggleUsesRightCommand)
        }
    }

    @Test func rightCommandIsWiredForBothRecordingActions() throws {
        let setup = try ProductionSource.slice(
            of: "app/macos/hyperwhisper/Managers/AudioRecording/AudioRecordingManager.swift",
            from: "public func setupPushToTalk()",
            to: "private func waitForAccessibilityPermissionIfNeeded()"
        )
        #expect(setup.contains("case .rightCommand: BareModifierKeyMonitor.shared.start(mode: .rightCommand)"))
        #expect(setup.contains("BareModifierKeyMonitor.shared.onRightCommandTap ="))
        #expect(setup.contains("self?.toggleRecordingFromShortcut()"))
        let monitor = try ProductionSource.code(of: "app/macos/hyperwhisper/Utilities/BareModifierKeyMonitor.swift")
        #expect(monitor.contains("eventsOfInterest: Self.eventMask(mode: mode, rightCommandToggle: onRightCommandTap != nil)"))
        #expect(monitor.contains("case .leftMouseDown, .rightMouseDown, .otherMouseDown:"))
        #expect(monitor.contains("tapEvent = .mouseDown"))
        let view = try ProductionSource.code(of: "app/macos/hyperwhisper/Views/Settings/ShortcutsSettingsSection.swift")
        #expect(view.contains(".disabled(settingsManager.pushToTalkMode == .rightCommand)"))
        #expect(view.contains(".disabled(mode == .rightCommand && toggleUsesRightCommand)"))
    }

    @Test func rightCommandTogglesOnlyOnBareRelease() {
        typealias Tap = BareModifierKeyMonitor.RightCommandTap
        let right = CGEventFlags.maskCommand.union(CGEventFlags(rawValue: 0x10))
        let left = CGEventFlags.maskCommand.union(CGEventFlags(rawValue: 0x08))
        #expect(Tap.isDown(right))
        #expect(!Tap.isDown(left))
        #expect(!Tap.isDown(.maskCommand))
        #expect(!Tap.hasOtherModifiers(right))
        #expect(Tap.hasOtherModifiers(right.union(left)))

        var tap = Tap()
        func change(_ flags: CGEventFlags, rightCommandEvent: Bool) -> Bool {
            tap.flagsChanged(flags, rightCommandEvent: rightCommandEvent)
        }
        #expect(!change(left, rightCommandEvent: false))
        #expect(!change([], rightCommandEvent: false))
        #expect(!change(right, rightCommandEvent: true))
        #expect(change([], rightCommandEvent: true))
        #expect(!change([], rightCommandEvent: true))

        // Command+C and a modifier chord in either order must not toggle.
        #expect(!change(right, rightCommandEvent: true))
        tap.cancel()
        #expect(!change([], rightCommandEvent: true))
        #expect(!change(right, rightCommandEvent: true))
        #expect(!change(right.union(.maskShift), rightCommandEvent: false))
        #expect(!change(right, rightCommandEvent: false))
        #expect(!change([], rightCommandEvent: true))
        #expect(!change(right.union(.maskControl), rightCommandEvent: true))
        #expect(!change([], rightCommandEvent: true))
    }

    @Test func commandClicksCancelOnlyRightCommandShortcuts() {
        typealias Monitor = BareModifierKeyMonitor
        let toggle = Monitor.eventMask(mode: nil, rightCommandToggle: true)
        let ptt = Monitor.eventMask(mode: .rightCommand, rightCommandToggle: false)
        let other = Monitor.eventMask(mode: .control, rightCommandToggle: false)
        for button in [CGEventType.leftMouseDown, .rightMouseDown, .otherMouseDown] {
            let bit: CGEventMask = 1 << button.rawValue
            #expect(toggle & bit != 0)
            #expect(ptt & bit != 0)
            #expect(other & bit == 0)
        }

        var tap = Monitor.RightCommandTap()
        let right = CGEventFlags.maskCommand.union(CGEventFlags(rawValue: 0x10))
        _ = tap.flagsChanged(right, rightCommandEvent: true)
        let interfered = tap.mouseDown(pttMode: .control, isModifierPressed: true)
        let toggled = tap.flagsChanged([], rightCommandEvent: true)
        #expect(!interfered)
        #expect(!toggled)

        let held = tap.mouseDown(pttMode: .rightCommand, isModifierPressed: true)
        let released = tap.mouseDown(pttMode: .rightCommand, isModifierPressed: false)
        #expect(held)
        #expect(!released)
    }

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

    @Test func restoringDisabledPushToTalkKeepsTheLastKey() throws {
        let settings = SettingsManager.shared
        let mode = settings.pushToTalkMode
        let last = UserDefaults.standard.object(forKey: "pushToTalkLastMode")
        defer {
            settings.pushToTalkMode = mode
            UserDefaults.standard.set(last, forKey: "pushToTalkLastMode")
        }
        settings.pushToTalkMode = .rightCommand
        settings.setPushToTalkEnabled(false)
        let data = try JSONEncoder().encode(BackupManager.liveBackupSettings().shortcuts)
        settings.pushToTalkLastMode = .fn
        BackupManager.applyPushToTalkModes(try JSONDecoder().decode(BackupShortcutSettings.self, from: data))
        #expect(settings.pushToTalkMode == .disabled)
        settings.setPushToTalkEnabled(true)
        #expect(settings.pushToTalkMode == .rightCommand)
    }

    /// The switch brings back the key it turned off (#3307).
    @Test func turningPushToTalkOffAndOnKeepsTheChosenKey() {
        let defaults = UserDefaults.standard
        let lastModeKey = "pushToTalkLastMode"
        let lastMode = defaults.object(forKey: lastModeKey)

        // Create the @AppStorage wrapper with no saved key. The singleton
        // can still hold the previous test's selection after a defaults edit.
        defaults.removeObject(forKey: lastModeKey)
        let settings = SettingsManager()
        let mode = settings.pushToTalkMode
        defer {
            settings.pushToTalkMode = mode
            defaults.set(lastMode, forKey: lastModeKey)
        }

        // Never chosen: FN, as before.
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

    @Test(arguments: [(false, false), (true, false), (true, true)])
    func onlyActiveCancelKeepsThePushToTalkCombo(transcribing: Bool, cancelActive: Bool) {
        let saved = KeyboardShortcuts.getShortcut(for: .cancelRecording)
        let active = CancelRecordingShortcut.isActive
        defer {
            KeyboardShortcuts.setShortcut(saved, for: .cancelRecording)
            CancelRecordingShortcut.setActive(active)
        }
        KeyboardShortcuts.setShortcut(Self.comboB, for: .cancelRecording)
        CancelRecordingShortcut.setActive(cancelActive)
        withShortcuts(toggle: Self.comboA, pushToTalk: Self.comboB) { manager, settings in
            let state = AppState()
            defer { withExtendedLifetime(state) {} }
            state.recordingState = transcribing ? .transcribing : .idle
            manager.appState = state
            settings.pushToTalkMode = .custom
            manager.setupPushToTalk()
            #expect(KeyboardShortcuts.isEnabled(for: .pushToTalk))
            settings.pushToTalkMode = .disabled
            manager.setupPushToTalk()
            if cancelActive {
                #expect(KeyboardShortcuts.isEnabled(for: .cancelRecording))
            } else {
                #expect(!KeyboardShortcuts.isEnabled(for: .pushToTalk))
            }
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
