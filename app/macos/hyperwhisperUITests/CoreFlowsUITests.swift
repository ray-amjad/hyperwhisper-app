//
//  CoreFlowsUITests.swift
//  hyperwhisperUITests
//
//  End-to-end checks of the most common flows that do not need a microphone,
//  an Accessibility grant, a network account or a downloaded model:
//
//    1. First launch shows onboarding, and Set Up Later lands in the app.
//    2. Every main page opens from the sidebar.
//    3. History is empty on a fresh profile.
//    4. The licence key field refuses text that cannot be a key, offline.
//    5. The recording shortcut row is shown in Settings.
//
//  Recording with the hotkey and pasting into the front app need a real
//  microphone and an Accessibility grant, so they are not covered here.
//

import XCTest

final class CoreFlowsUITests: HyperWhisperUITestCase {

    // 1. First launch and permissions onboarding
    @MainActor
    func testFirstLaunchShowsOnboardingAndSetUpLaterOpensTheApp() throws {
        launchApp(firstRun: true)

        waitFor("onboarding.step.welcome", timeout: launchTimeout)
        XCTAssertTrue(app.staticTexts["Write at the speed of thought"].exists)

        // Get started moves to the permissions step, which asks for both grants.
        waitFor("onboarding.primary").click()
        let permissions = waitFor("onboarding.step.permissions")
        XCTAssertTrue(permissions.staticTexts["Microphone"].exists)
        XCTAssertTrue(permissions.staticTexts["Accessibility"].exists)

        // Back returns to welcome; Set Up Later closes onboarding.
        waitFor("onboarding.back").click()
        waitFor("onboarding.step.welcome")
        waitFor("onboarding.setUpLater").click()
        waitForGone(element("onboarding.step.welcome"))

        waitFor("sidebar.home")
        waitFor("page.home")
    }

    // 2. Main window navigation (Home, Modes, Vocabulary, Model Library, History, Settings)
    @MainActor
    func testEveryMainPageOpensFromTheSidebar() throws {
        launchApp(firstRun: false)
        waitFor("sidebar.home", timeout: launchTimeout)
        XCTAssertFalse(element("onboarding.step.welcome").exists,
                       "A returning user should not see onboarding")

        // Streaming is left out: it is the one page that talks to the network.
        for page in ["modes", "vocabulary", "modelLibrary", "history", "settings", "home"] {
            openPage(page)
        }
    }

    // 3. History
    @MainActor
    func testHistoryIsEmptyOnAFreshProfile() throws {
        launchApp(firstRun: false)
        waitFor("sidebar.home", timeout: launchTimeout)

        openPage("history")
        XCTAssertTrue(app.staticTexts["No recordings found"].waitForExistence(timeout: stepTimeout))
    }

    // 4. Licence entry (offline: no key is ever sent)
    @MainActor
    func testLicenceKeyFieldRefusesTextThatCannotBeAKey() throws {
        launchApp(firstRun: false)
        waitFor("sidebar.home", timeout: launchTimeout)

        openSettingsSection("license")
        let field = waitFor("settings.license.keyField")
        let activate = waitFor("settings.license.activate")
        XCTAssertFalse(activate.isEnabled, "Activate must be off while the field is empty")

        field.click()
        field.typeText("not a key")
        waitFor("settings.license.formatHint")
        XCTAssertFalse(activate.isEnabled, "Activate must stay off for text that cannot be a key")
    }

    // 5. Settings: the recording hotkey
    @MainActor
    func testRecordingShortcutIsShownInSettings() throws {
        launchApp(firstRun: false)
        waitFor("sidebar.home", timeout: launchTimeout)

        openSettingsSection("shortcuts")
        XCTAssertTrue(app.staticTexts["Toggle Recording"].waitForExistence(timeout: stepTimeout))
    }
}
