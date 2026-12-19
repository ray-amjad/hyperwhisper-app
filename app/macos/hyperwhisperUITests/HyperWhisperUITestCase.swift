//
//  HyperWhisperUITestCase.swift
//  hyperwhisperUITests
//
//  Shared launch for the end-to-end UI tests. Every test gets a fresh, empty
//  home directory (CFFIXED_USER_HOME), so it runs on its own data store and
//  never opens the store of the person running the tests. The single-instance
//  guard is keyed on the store, so a copy you already have open is not touched.
//
//  Preferences the flow depends on are pinned through launch arguments
//  (the NSArgumentDomain), which wins over any value already on the machine.
//

import XCTest

class HyperWhisperUITestCase: XCTestCase {

    /// The app under test, set by `launchApp`.
    var app: XCUIApplication!

    private var homeDirectory: URL?

    /// Long enough for a cold launch on a hosted runner (Core Data open,
    /// default modes seeded, first window laid out).
    let launchTimeout: TimeInterval = 30
    let stepTimeout: TimeInterval = 10

    override func setUpWithError() throws {
        continueAfterFailure = false
        let home = FileManager.default.temporaryDirectory
            .appendingPathComponent("hw-uitest-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(
            at: home.appendingPathComponent("Library/Application Support", isDirectory: true),
            withIntermediateDirectories: true
        )
        homeDirectory = home
    }

    override func tearDownWithError() throws {
        // XCTest calls tearDown on the main thread.
        MainActor.assumeIsolated { app?.terminate() }
        if let homeDirectory {
            try? FileManager.default.removeItem(at: homeDirectory)
        }
    }

    /// Launch HyperWhisper on a fresh profile.
    /// - Parameter firstRun: true shows first-run onboarding; false launches
    ///   as a returning user straight into the main window.
    @MainActor
    func launchApp(firstRun: Bool) {
        let app = XCUIApplication()
        if let homeDirectory {
            app.launchEnvironment["CFFIXED_USER_HOME"] = homeDirectory.path
        }
        app.launchArguments += [
            // English UI, so the few text assertions are stable.
            "-AppleLanguages", "(en)",
            "-AppleLocale", "en_US",
            // Onboarding state.
            "-hasCompletedOnboarding", firstRun ? "NO" : "YES",
            "-onboardingPending", firstRun ? "YES" : "NO",
            // Keep the main window on screen and nothing else in the way.
            "-launchMinimized", "NO",
            "-showInDock", "YES",
            "-checkForUpdatesAutomatically", "NO",
            "-didShowGemmaMigrationAlert", "YES",
            "-ApplePersistenceIgnoreState", "YES",
        ]
        app.launch()
        self.app = app
    }

    /// Any element with this accessibility identifier.
    @MainActor
    func element(_ identifier: String) -> XCUIElement {
        app.descendants(matching: .any)[identifier].firstMatch
    }

    /// Wait for an element and fail with its identifier if it never shows.
    @MainActor
    @discardableResult
    func waitFor(_ identifier: String, timeout: TimeInterval? = nil,
                 file: StaticString = #filePath, line: UInt = #line) -> XCUIElement {
        let found = element(identifier)
        XCTAssertTrue(found.waitForExistence(timeout: timeout ?? stepTimeout),
                      "\(identifier) did not appear", file: file, line: line)
        return found
    }

    /// Wait for an element to go away.
    @MainActor
    func waitForGone(_ element: XCUIElement, timeout: TimeInterval? = nil) {
        let gone = expectation(for: NSPredicate(format: "exists == false"), evaluatedWith: element)
        wait(for: [gone], timeout: timeout ?? stepTimeout)
    }

    /// Click a main-window sidebar item and wait for its page.
    @MainActor
    func openPage(_ id: String, file: StaticString = #filePath, line: UInt = #line) {
        waitFor("sidebar.\(id)", file: file, line: line).click()
        waitFor("page.\(id)", file: file, line: line)
    }

    /// Open one section of the Settings page.
    @MainActor
    func openSettingsSection(_ tag: String, file: StaticString = #filePath, line: UInt = #line) {
        openPage("settings", file: file, line: line)
        waitFor("settings.section.\(tag)", file: file, line: line).click()
    }
}
