//
//  KeyboardShortcuts+Names.swift
//  hyperwhisper
//
//  Defines strongly-typed names for all keyboard shortcuts used in the app.
//  This allows for compile-time safety and easy refactoring.
//

import Foundation
import KeyboardShortcuts

extension KeyboardShortcuts.Name {
    // MARK: - Recording Shortcuts
    
    /// Toggle recording with transcription
    static let toggleRecordingWithTranscription = Self("toggleRecordingWithTranscription", default: .init(.space, modifiers: [.option]))

    // Keep the side-specific key in the existing shortcut store and backup map.
    // Carbon hotkeys don't deliver a bare modifier. The event tap handles it.
    @MainActor static var toggleUsesRightCommand: Bool {
        KeyboardShortcuts.getShortcut(for: .toggleRecordingWithTranscription) == KeyboardShortcuts.Shortcut(.rightCommand, modifiers: [])
    }

    @MainActor static var toggleShortcutDescription: String? {
        if toggleUsesRightCommand { return PushToTalkMode.rightCommand.localizedName }
        return KeyboardShortcuts.getShortcut(for: .toggleRecordingWithTranscription)?.description
    }

    /// Cancel recording
    static let cancelRecording = Self("cancelRecording", default: .init(.escape, modifiers: []))

    /// Push to Talk - hold to record, release to transcribe
    /// DEFAULT: Option+; (semicolon) - not reserved by macOS, distinctive hold gesture
    /// Note: Fn key is macOS system-reserved and documented as deprecated/unusable throughout the codebase
    static let pushToTalk = Self("pushToTalk", default: .init(.semicolon, modifiers: [.option]))

    // MARK: - Navigation Shortcuts
    
    /// Open the mode switcher
    static let changeMode = Self("changeMode", default: .init(.k, modifiers: [.control, .shift]))

}

/// Registration belongs to the combo, so it cannot tell us whether Cancel itself is active.
@MainActor
enum CancelRecordingShortcut {
    private(set) static var isActive = false

    static func setActive(_ active: Bool) {
        isActive = active
        if active {
            KeyboardShortcuts.enable(.cancelRecording)
        } else {
            KeyboardShortcuts.disable(.cancelRecording)
        }
    }
}

// MARK: - CaseIterable Conformance

extension KeyboardShortcuts.Name: CaseIterable {
    public static let allCases: [Self] = [
        .toggleRecordingWithTranscription,
        .cancelRecording,
        .pushToTalk,
        .changeMode,
    ]
}
