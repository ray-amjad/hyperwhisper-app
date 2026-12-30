//
//  AccessibilityHelper+Frontmost.swift
//  hyperwhisper
//
//  Created by Assistant on 16/08/2025.
//

import Foundation
import AppKit
import ApplicationServices

extension AccessibilityHelper {

    // MARK: - Frontmost App Helpers

    /// Returns the PID of the frontmost application, if available
    func frontmostPID() -> pid_t? {
        return Self.effectivePID(of: NSWorkspace.shared.frontmostApplication)
    }

    /// True when macOS names a frontmost app and it is not the paste target.
    /// `NSRunningApplication.activate` reports no refusal, so the paste asks this
    /// after it (#2716).
    func isAnotherAppFrontmost(targetPID: pid_t, targetBundleID: String?) -> Bool {
        #if DEBUG
        if let override = frontmostAppOverrideForTesting {
            let front = override()
            return Self.isAnotherApp(targetPID: targetPID, targetBundleID: targetBundleID,
                                     frontmostPID: front.pid, frontmostBundleID: front.bundleID)
        }
        #endif
        let front = NSWorkspace.shared.frontmostApplication
        return Self.isAnotherApp(targetPID: targetPID, targetBundleID: targetBundleID,
                                 frontmostPID: Self.effectivePID(of: front),
                                 frontmostBundleID: front?.bundleIdentifier)
    }

    /// Pure core of `isAnotherAppFrontmost`. Only a positive mismatch counts: an
    /// app with several processes is matched by bundle ID, and a frontmost app
    /// that macOS cannot name (or none at all) is not "another app".
    nonisolated static func isAnotherApp(targetPID: pid_t,
                                         targetBundleID: String?,
                                         frontmostPID: pid_t?,
                                         frontmostBundleID: String?) -> Bool {
        if frontmostPID == targetPID { return false }
        if let targetBundleID, let frontmostBundleID { return frontmostBundleID != targetBundleID }
        return frontmostPID != nil
    }

    // MARK: - PID Repair

    /// The real PID of `app`, or nil when none can be found.
    ///
    /// `NSRunningApplication.processIdentifier` is -1 when the app's
    /// LaunchServices record carries no PID. A self-updating app that relaunched
    /// itself from another path (Discord does) can be left running in that state.
    /// A -1 PID resolves to no process, so the paste flow used to treat a live
    /// target as lost and refuse to paste. The window server still knows who
    /// owns the app's windows, so ask it.
    nonisolated static func effectivePID(of app: NSRunningApplication?) -> pid_t? {
        guard let app else { return nil }
        return effectivePID(reportedPID: app.processIdentifier,
                            bundleID: app.bundleIdentifier,
                            windowOwnerPIDs: onScreenWindowOwnerPIDs,
                            bundleIDForPID: { NSRunningApplication(processIdentifier: $0)?.bundleIdentifier })
    }

    /// Pure core of `effectivePID(of:)`, with its two lookups injected for tests.
    ///
    /// A valid reported PID is returned as is and the lookups never run. For a
    /// missing one, the first window owner (front to back) whose bundle ID equals
    /// `bundleID` wins. No bundle ID or no matching owner gives nil, never -1, so
    /// callers fall into their existing "no captured target" handling.
    nonisolated static func effectivePID(reportedPID: pid_t,
                                         bundleID: String?,
                                         windowOwnerPIDs: () -> [pid_t],
                                         bundleIDForPID: (pid_t) -> String?) -> pid_t? {
        if reportedPID > 0 { return reportedPID }
        guard let bundleID else { return nil }
        for pid in windowOwnerPIDs() where pid > 0 && bundleIDForPID(pid) == bundleID {
            return pid
        }
        return nil
    }

    /// Owner PIDs of the normal on-screen windows, front to back, without repeats.
    /// Reads owner PIDs only, which needs no Screen Recording permission.
    nonisolated static func onScreenWindowOwnerPIDs() -> [pid_t] {
        let options: CGWindowListOption = [.optionOnScreenOnly, .excludeDesktopElements]
        guard let windows = CGWindowListCopyWindowInfo(options, kCGNullWindowID) as? [[String: Any]] else {
            return []
        }
        var seen = Set<pid_t>()
        var owners: [pid_t] = []
        for window in windows {
            guard (window[kCGWindowLayer as String] as? Int) == 0,
                  let owner = window[kCGWindowOwnerPID as String] as? Int else { continue }
            let pid = pid_t(owner)
            if seen.insert(pid).inserted { owners.append(pid) }
        }
        return owners
    }

    /// Returns the bundle identifier of the frontmost application, if available
    func frontmostBundleId() -> String? {
        return NSWorkspace.shared.frontmostApplication?.bundleIdentifier
    }

    /// Basic browser detection by bundle identifier
    func isBrowserBundleId(_ bundleId: String) -> Bool {
        let browsers: Set<String> = [
            "com.apple.Safari",
            "com.apple.SafariTechnologyPreview",
            "com.google.Chrome",
            "com.google.Chrome.canary",
            "com.brave.Browser",
            "com.microsoft.edgemac",
            "org.mozilla.firefox",
            "company.thebrowser.Arc",
            "com.operasoftware.Opera",              // Opera
            "com.vivaldi.Vivaldi",                  // Vivaldi
            "com.kagi.kagimacOS",                   // Orion by Kagi
            "app.zen-browser.zen",                  // Zen Browser
            "ru.yandex.desktop.yandex-browser"      // Yandex
        ]
        return browsers.contains(bundleId)
    }

    /// Terminal detection by bundle identifier.
    /// Streaming text injection should prefer whole-segment paste in terminals
    /// because HID Unicode typing is less reliable there than in standard AppKit
    /// text fields, especially for spaces during fast incremental dictation.
    func isTerminalBundleId(_ bundleId: String) -> Bool {
        let terminals: Set<String> = [
            "com.apple.Terminal",
            "com.googlecode.iterm2",
            "com.cmuxterm.app",
            "com.github.wez.wezterm",
            "com.mitchellh.ghostty",
            "dev.warp.Warp-Stable",
            "dev.warp.WarpPreview",
            "io.alacritty",
            "net.kovidgoyal.kitty"
        ]
        return terminals.contains(bundleId)
    }

    /// Remote desktop app detection by bundle identifier
    /// These apps render a remote desktop as a single view surface and don't expose
    /// remote text fields through the local Accessibility API. They also use clipboard
    /// forwarding that may skip concealed pasteboard items.
    func isRemoteDesktopBundleId(_ bundleId: String) -> Bool {
        #if DEBUG
        if bundleId == remoteDesktopBundleIDForTesting { return true }
        #endif
        let remoteDesktopApps: Set<String> = [
            "com.apple.ScreenSharing",
            "com.apple.RemoteDesktop",
        ]
        return remoteDesktopApps.contains(bundleId)
    }
}
