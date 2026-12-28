//
//  QuickCaptureRemoval.swift
//  hyperwhisper
//
//  Quick Capture (a hotkey that sent the transcript to Apple Notes) was
//  removed. A user who had it on still has its settings and its key combo in
//  UserDefaults; this clears them at launch. Removing an absent key is a no-op,
//  so the cleanup does its work on the first launch of this version and nothing
//  after that.
//

import Foundation

enum QuickCaptureRemoval {

    /// Every UserDefaults key Quick Capture wrote: its two settings and the
    /// KeyboardShortcuts package's entry for the `quickCapture` name.
    static let removedDefaultsKeys = [
        "quickCaptureEnabled",
        "quickCaptureModeId",
        "KeyboardShortcuts_quickCapture",
    ]

    /// Removes the keys that are present. Returns how many were removed.
    @discardableResult
    static func cleanUpStoredSettings(in defaults: UserDefaults = .standard) -> Int {
        var removed = 0
        for key in removedDefaultsKeys where defaults.object(forKey: key) != nil {
            defaults.removeObject(forKey: key)
            removed += 1
        }
        if removed > 0 {
            AppLogger.ui.info("Removed stored Quick Capture settings · keys=\(removed, privacy: .public)")
        }
        return removed
    }
}
