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
        ]
        for sequence in sequences {
            var launch = HyperWhisperApp.DeferredServices()
            let starts = sequence.map { launch.shouldStart(on: $0) }
            #expect(starts == [false, true, false])
        }
    }

    @Test func onlyDeferredLaunchWorkScansAllProviders() throws {
        let app = "app/macos/hyperwhisper/hyperwhisperApp.swift"
        let source = try ProductionSource.code(of: app)
        #expect(source.contains("startDeferredServices(on: .firstDraw)"))
        #expect(source.contains("if Self.deferredServices.hasStarted {"))
        let bootstrap = try ProductionSource.slice(
            of: app, from: "private func bootstrapAppServices() {", to: "struct DeferredServices {"
        )
        #expect(bootstrap.contains("setupGlobalHotkeys()"))
        #expect(bootstrap.contains("cloudProviderHealthManager.configure("))
        #expect(bootstrap.contains("startDeferredServices(on: .bootstrap)"))
        #expect(bootstrap.contains("startDeferredServices(on: .windowlessFallback)"))
        let deferred = try ProductionSource.slice(
            of: app, from: "guard Self.deferredServices.shouldStart(on: event) else { return }",
            to: "private func handleMainWindowAppear()"
        )
        for call in ["modelLibraryManager.configure(", "cloudProviderHealthManager.refreshAll()",
                     "cloudProviderHealthManager.refreshAllPostProcessing()"] {
            #expect(!bootstrap.contains(call))
            #expect(deferred.contains(call))
        }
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
