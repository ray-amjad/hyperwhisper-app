import Combine
import Foundation
import Testing
@testable import HyperWhisper

@MainActor
struct LaunchServicesTests {
    @Test func firstDrawAndWindowlessFallbackStartServicesOnlyOnceAfterBootstrap() {
        typealias Event = HyperWhisperApp.DeferredServices.Event
        let sequences: [[Event]] = [
            [.bootstrap, .firstDraw, .windowlessFallback],
            [.firstDraw, .bootstrap, .firstDraw],
            [.bootstrap, .windowlessFallback, .firstDraw],
            [.bootstrap, .windowlessLaunch, .firstDraw],
        ]
        for sequence in sequences {
            var launch = HyperWhisperApp.DeferredServices()
            let starts = sequence.map { launch.shouldStart(on: $0) }
            #expect(starts == [false, true, false])
        }
    }

    @Test func minimizedLegacyInstallStartsWithoutWaitingForTheFallback() {
        typealias Services = HyperWhisperApp.DeferredServices
        var launch = Services()
        let bootstrapped = launch.shouldStart(on: .bootstrap)
        #expect(!bootstrapped)
        func windowless(minimized: Bool = true, hasWindow: Bool = false,
                        pending: Bool = false, seededModes: Bool = false) -> Bool {
            Services.isWindowlessLaunch(
                minimized: minimized, hasWindow: hasWindow, completed: false,
                pending: pending, seededModes: seededModes
            )
        }
        let immediate = windowless() && launch.shouldStart(on: .windowlessLaunch)
        #expect(immediate)
        #expect(!windowless(pending: true))
        #expect(!windowless(seededModes: true))
        #expect(!windowless(minimized: false))
        #expect(!windowless(hasWindow: true))
    }

    @Test func launchDefersModeRestorationAndProviderScans() throws {
        let app = "app/macos/hyperwhisper/hyperwhisperApp.swift"
        let source = try ProductionSource.code(of: app)
        #expect(source.contains("startDeferredServices(on: .firstDraw)"))
        #expect(source.contains("if Self.deferredServices.hasStarted {"))
        let bootstrap = try ProductionSource.slice(
            of: app, from: "private func bootstrapAppServices() {", to: "private func migrateAndRestoreLaunchMode()"
        )
        #expect(bootstrap.contains("appState.pendingLaunchModeRestoration = migrateAndRestoreLaunchMode"))
        for call in ["fetchAllModes()", "context.fetch(", "migrateAndRestoreLaunchMode()",
                     "initializeSelectedModeLightweight()"] {
            #expect(!bootstrap.contains(call))
        }
        #expect(bootstrap.contains("setupGlobalHotkeys()"))
        #expect(bootstrap.contains("cloudProviderHealthManager.configure("))
        #expect(bootstrap.contains("startDeferredServices(on: .bootstrap)"))
        #expect(bootstrap.contains("if DeferredServices.isWindowlessLaunch("))
        let windowless = try #require(bootstrap.range(of: "startDeferredServices(on: .windowlessLaunch)"))
        let fallback = try #require(bootstrap.range(of: "DispatchQueue.main.asyncAfter(deadline: .now() + 2)"))
        #expect(windowless.lowerBound < fallback.lowerBound)
        #expect(bootstrap.contains("startDeferredServices(on: .windowlessFallback)"))
        let deferred = try ProductionSource.slice(
            of: app, from: "guard Self.deferredServices.shouldStart(on: event) else { return }",
            to: "private func handleMainWindowAppear()"
        )
        for call in ["settingsManager.apiKeys.logConfigurationSummary()", "appState.restoreLaunchModeIfNeeded()",
                     "modelLibraryManager.configure(", "LocalAPIServer.shared.start()",
                     "cloudProviderHealthManager.refreshAll()", "cloudProviderHealthManager.refreshAllPostProcessing()"] {
            #expect(!bootstrap.contains(call))
            #expect(deferred.contains(call))
        }
    }

    @Test func migrationsPrecedeModeRestorationAndFileImports() throws {
        let app = "app/macos/hyperwhisper/hyperwhisperApp.swift"
        let restore = try ProductionSource.slice(
            of: app, from: "private func migrateAndRestoreLaunchMode()", to: "struct DeferredServices {"
        )
        var remaining = restore[...]
        for step in ["if !didShowGemmaMigrationAlert", "if !didMigrateQwenToLocalLLM",
                     "context.fetch(fetchRequest)", "if !didMigrateGemma12bIdCasing",
                     "initializeSelectedModeLightweight()", "OpenedFileRouter.shared.configure("] {
            let match = try #require(remaining.range(of: step))
            remaining = remaining[match.upperBound...]
        }

        // The menu bar may have already bootstrapped when the window first appears.
        let appearance = try ProductionSource.slice(
            of: app, from: "private func handleMainWindowAppear()", to: "private static var didResolveLaunchMinimizedHide"
        )
        #expect(appearance.contains("let isLaterAppearance = Self.deferredServices.hasStarted"))
        #expect(appearance.contains("if isLaterAppearance {"))
    }

    @Test func earlyDictationAndDeferredLaunchShareOneModeRestoration() {
        let state = AppState()
        var restores = 0
        state.pendingLaunchModeRestoration = { restores += 1 }
        #expect(restores == 0)
        state.beginTranscriptionSession()
        #expect(restores == 1)
        state.restoreLaunchModeIfNeeded()
        #expect(restores == 1)
    }

    private final class Store: APIKeyStoring {
        typealias Slot = KeychainManager.APIKeyType
        var migrated = false
        var reads: [Slot] = []
        var writes: [Slot] = []
        var rejectWrites = false

        func migrateFromUserDefaults() -> Bool {
            migrated = true
            return false
        }

        func getAPIKey(for type: Slot) -> String {
            reads.append(type)
            return type == .gemini ? "fixture" : ""
        }

        func saveAPIKey(_ key: String, for type: Slot) throws {
            if rejectWrites { throw KeychainManager.KeychainError.migrationFailed(provider: type.displayName) }
            writes.append(type)
        }

        func deleteAPIKey(for type: Slot) throws { writes.append(type) }
    }

    @Test func deferredSummaryChecksEachSlotOnceAndNeverWrites() {
        let store = Store()
        let keys = APIKeySettingsManager(keychain: store)
        #expect(store.reads.isEmpty)
        _ = keys.geminiAPIKey
        keys.logConfigurationSummary()
        #expect(Set(store.reads) == Set(Store.Slot.allCases))
        #expect(store.reads.count == Store.Slot.allCases.count)
        #expect(store.writes.isEmpty)
    }

    @Test func keyLookupsAreLazySilentAndSharedBySlot() {
        let store = Store()
        let keys = APIKeySettingsManager(keychain: store)
        #expect(store.migrated)
        #expect(store.reads.isEmpty)
        var changes = 0
        let subscription = keys.objectWillChange.sink { changes += 1 }
        defer { subscription.cancel() }

        #expect(keys.apiKey(for: .hyperwhisper).isEmpty)
        #expect(keys.geminiAPIKey == "fixture")
        #expect(keys.postProcessingAPIKey(for: .gemini) == "fixture")
        #expect(keys.apiKey(for: .geminiTranscribe).isEmpty)
        #expect(keys.geminiTranscribeAPIKey.isEmpty)
        #expect(store.reads == [.gemini, .geminiTranscribe])
        #expect(store.writes.isEmpty)
        #expect(changes == 0)

        keys.setPostProcessingAPIKey("edited", for: .groq)
        #expect(changes > 0)
        #expect(keys.apiKey(for: .groq) == "edited")
        #expect(store.writes == [.groq])
        #expect(store.reads == [.gemini, .geminiTranscribe])

        store.rejectWrites = true
        #expect(!keys.setAPIKey("rejected", for: .groq))
        #expect(keys.groqAPIKey == "edited")
        #expect(keys.validationError != nil)
    }
}
