//
//  TitlebarChromeTests.swift
//  hyperwhisperTests
//
//  Computer-use GUI fuzz (2026-12-19) found an opaque white strip across the
//  top of every detail page. HiddenTitleBarWindowStyle + the empty unified
//  toolbar reserved a band that VisualEffectBackground did not fill.
//
//  The chrome is SwiftUI modifiers, so this pins the wiring in source the
//  same way ModeEditorPageGuardTests pins menu-bar callers.
//

import Foundation
import Testing

@Suite("Detail titlebar is not an opaque white strip")
struct TitlebarChromeTests {

    private static let mainAppViewPath = "app/macos/hyperwhisper/Views/MainAppView.swift"

    @Test func theDetailToolbarBackgroundIsHidden() throws {
        let body = try ProductionSource.slice(
            of: Self.mainAppViewPath,
            from: "var body: some View {",
            to: ".onChange(of: audioManager.isRecording)"
        )
        #expect(body.contains(".toolbarBackground(.hidden, for: .windowToolbar)"))
        #expect(body.contains(".toolbarBackground(.hidden, for: .automatic)"))
        #expect(body.contains("VisualEffectBackground().ignoresSafeArea(edges: .top)"))
    }

    @Test func settingsUsesTheSameTitlebarBlur() throws {
        let body = try ProductionSource.slice(
            of: "app/macos/hyperwhisper/Views/SettingsView.swift",
            from: "var body: some View {",
            to: "private var sectionsList"
        )
        #expect(body.contains("VisualEffectBackground().ignoresSafeArea(edges: .top)"))
        #expect(!body.contains("NSColor.windowBackgroundColor"))
    }
}
