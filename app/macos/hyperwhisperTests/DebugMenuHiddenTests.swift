//
//  DebugMenuHiddenTests.swift
//  hyperwhisperTests
//
//  Regression cover for issue #3196.
//
//  Released builds showed a top-level "Debug" menu in the menu bar, holding
//  Export Update Logs… and Export Diagnostics…. The menu is gone; both exports
//  now sit at the bottom of the Help menu, where the support docs point. Which
//  menu an item lands in is SwiftUI `Commands` wiring, so it is pinned by
//  reading the source, as `MainWindowCommandsTests` does.
//

import Foundation
import Testing

@testable import HyperWhisper

@Suite("No Debug menu; log exports live in Help (#3196)")
struct DebugMenuHiddenTests {

    private static let appPath = "app/macos/hyperwhisper/hyperwhisperApp.swift"

    @Test func theAppHasNoDebugMenu() throws {
        let commands = try ProductionSource.slice(
            of: Self.appPath,
            from: ".commands {",
            to: "MenuBarExtra {"
        )
        #expect(!commands.contains("CommandMenu("))
        #expect(!commands.contains("menu.debug.title"))
    }

    @Test func theHelpMenuOffersBothLogExports() throws {
        let help = try ProductionSource.slice(
            of: Self.appPath,
            from: "CommandGroup(replacing: .help) {",
            to: "MenuBarExtra {"
        )
        #expect(help.contains("Button(\"menu.command.export.logs\".localized)"))
        #expect(help.contains("exportUpdateLogs()"))
        #expect(help.contains("Button(\"menu.command.export.diagnostics\".localized)"))
        #expect(help.contains("exportAllDiagnostics()"))
    }
}
