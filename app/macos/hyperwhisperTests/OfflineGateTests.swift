//
//  OfflineGateTests.swift
//  hyperwhisperTests
//

import CoreData
import Foundation
import os
import Testing
@testable import HyperWhisper

private final class OfflineKeyStore: APIKeyStoring {
    let value: String
    private(set) var reads = 0

    init(value: String = "") { self.value = value }

    func migrateFromUserDefaults() -> Bool { false }
    func getAPIKey(for type: KeychainManager.APIKeyType) -> String {
        reads += 1
        return value
    }
    func saveAPIKey(_ key: String, for type: KeychainManager.APIKeyType) throws { Issue.record("Unexpected write") }
    func deleteAPIKey(for type: KeychainManager.APIKeyType) throws { Issue.record("Unexpected deletion") }
}

/// Stop at model resolution so neither path needs installed weights or a running server.
@MainActor
private final class LocalLookup: LocalModelManager {
    var lookups = 0

    override func verifiedModels(preferred id: String) async -> [LocalModel] {
        lookups += 1
        return []
    }
}

@MainActor
private final class OfflineEndpointManager: CustomPostProcessingManager {
    let endpoint = CustomPostProcessingEndpoint(
        name: "Test", endpointURL: "https://example.invalid/v1/chat/completions", modelName: "llama3"
    )

    override func getEndpoint(id: UUID) -> CustomPostProcessingEndpoint? {
        id == endpoint.id ? endpoint : nil
    }

    override func getAPIKey(for id: UUID) -> String { "" }
}

/// Both response formats yield the same correction. Only sessions in this suite use the stub.
private final class CorrectionProtocol: URLProtocol {
    static let requests = OSAllocatedUnfairLock(initialState: 0)

    static func makeSession() -> URLSession {
        let config = URLSessionConfiguration.ephemeral
        config.protocolClasses = [CorrectionProtocol.self]
        return URLSession(configuration: config)
    }

    override class func canInit(with request: URLRequest) -> Bool { true }
    override class func canonicalRequest(for request: URLRequest) -> URLRequest { request }

    override func startLoading() {
        Self.requests.withLock { $0 += 1 }
        guard let url = request.url,
              let response = HTTPURLResponse(url: url, statusCode: 200, httpVersion: nil, headerFields: nil) else {
            client?.urlProtocol(self, didFailWithError: URLError(.badURL))
            return
        }
        let body = #"{"corrected":"Hello world.","choices":[{"message":{"content":"Hello world."},"finish_reason":"stop"}]}"#
        client?.urlProtocol(self, didReceive: response, cacheStoragePolicy: .notAllowed)
        client?.urlProtocol(self, didLoad: Data(body.utf8))
        client?.urlProtocolDidFinishLoading(self)
    }

    override func stopLoading() {}
}

@MainActor
@Suite(.serialized)
struct OfflineGateTests {
    private let persistence = PersistenceController(inMemory: true)

    private func mode(model: String = "base", processing: PostProcessingMode = .off) -> Mode {
        let mode = Mode(context: persistence.container.viewContext)
        mode.id = UUID()
        mode.preset = "hyper"
        mode.model = model
        mode.cloudProvider = CloudProvider.openai.rawValue
        mode.postProcessingMode = processing.rawValue
        mode.postProcessingProvider = PostProcessingProvider.openai.rawValue
        return mode
    }

    private func configuredSettings() -> SettingsManager {
        let settings = SettingsManager()
        settings.apiKeys = APIKeySettingsManager(keychain: OfflineKeyStore(value: "fixture"))
        return settings
    }

    @Test(arguments: [true, false])
    func bothRouterPathsRefuseCloudOnlyWhenOffline(localAPI: Bool) async throws {
        let settings = configuredSettings()
        defer { withExtendedLifetime(settings) {} } // The router holds settings weakly.
        let cloud = mode(model: "cloud")
        for online in [false, true] {
            let router = TranscriptionProviderRouter(isOnline: { online })
            router.settingsManager = settings
            do {
                let selection: TranscriptionProviderRouter.ProviderSelection
                if localAPI {
                    selection = try await router.resolveProvider(engine: "openai", model: nil, language: nil)
                } else {
                    selection = try await router.selectProvider(for: cloud, vocabulary: [])
                }
                #expect(online)
                #expect(selection.cloudProviderType == .openai)
            } catch TranscriptionError.transientNetwork {
                #expect(!online)
            }
        }
    }

    @Test(arguments: [true, false])
    func localProcessingStillResolvesTheModelOffline(streaming: Bool) async throws {
        let directory = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: directory) }
        let models = LocalLookup(directory: directory)
        let local = mode(processing: .local)
        for online in [false, true] {
            let processor = AIPostProcessor(settingsManager: configuredSettings(), isOnline: { online })
            processor.localModelManager = models
            let before = models.lookups
            if streaming {
                _ = try await processor.performAIPostProcessingStreaming(
                    text: "hello world", mode: local, applicationContext: ApplicationContext.none
                )
            } else {
                _ = try await processor.performAIPostProcessing(
                    text: "hello world", mode: local, applicationContext: ApplicationContext.none
                )
            }
            #expect(models.lookups == before + 1)
        }
    }

    @Test(arguments: [false, true], [false, true])
    func cloudProcessingKeepsTheRawTranscriptOffline(online: Bool, customEndpoint: Bool) async throws {
        let processor = AIPostProcessor(settingsManager: configuredSettings(), isOnline: { online })
        let cloud = mode(processing: .cloud)
        let manager = customEndpoint ? OfflineEndpointManager() : nil
        defer { withExtendedLifetime(manager) {} } // The processor holds the manager weakly.
        if let manager {
            processor.customPostProcessingManager = manager
            cloud.postProcessingProvider = manager.endpoint.providerString
        }
        let signal = MutationSignal()
        let before = CorrectionProtocol.requests.withLock { $0 }
        let result = try await processor.performAIPostProcessing(
            text: "hello world", mode: cloud, applicationContext: ApplicationContext.none,
            mutationSignal: signal, byokSession: CorrectionProtocol.makeSession()
        )
        #expect(CorrectionProtocol.requests.withLock { $0 } - before == (online ? 1 : 0))
        #expect(result == (online ? "Hello world." : "hello world"))
        #expect(processor.didMutateLastRun == online)
        #expect(signal.resolvedProvider == (online ? cloud.postProcessingProvider : nil))
    }

    @Test(arguments: [false, true])
    func offlineTakesPrecedenceOverMissingKeys(online: Bool) {
        let store = OfflineKeyStore()
        let keys = APIKeySettingsManager(keychain: store, isOnline: { online })
        let cloud = mode(model: "cloud")
        let expected = [MissingAPIKey(context: online ? .transcription(.openai) : .offline)]
        #expect(keys.getMissingAPIKeys(for: cloud) == expected)
        #expect(keys.getMissingAPIKeys(for: ModeSnapshot(cloud)) == expected)
        #expect(store.reads == (online ? 1 : 0))
    }

    @Test func offlineHidesCloudTranscriptionAndCloudProcessing() {
        let local = ModeSnapshot(mode())
        let cloud = ModeSnapshot(mode(model: "cloud"))
        let localAI = ModeSnapshot(mode(processing: .local))
        let cloudAI = ModeSnapshot(mode(processing: .cloud))
        let all = [local, cloud, localAI, cloudAI]
        var online = false
        let state = AppState(initialModes: all, isOnline: { online })
        #expect(state.getAvailableModes().map(\.id) == [local.id, localAI.id])
        online = true
        #expect(state.getAvailableModes().map(\.id) == all.map(\.id))
    }

    @Test(arguments: [false, true])
    func hostedProcessingSkipsTheRequestOffline(online: Bool) async throws {
        let processor = AIPostProcessor(settingsManager: configuredSettings(), isOnline: { online })
        let license = LicenseManager(
            networkService: StubLicenseNetwork(storedKey: UUID().uuidString),
            loadStoredLicenseOnInit: false,
            notificationCenter: NotificationCenter()
        )
        license.licenseStatus = .active
        processor.licenseManager = license
        let hosted = mode(processing: .cloud)
        hosted.postProcessingProvider = PostProcessingProvider.hyperwhisper.rawValue
        let before = CorrectionProtocol.requests.withLock { $0 }
        let result = try await processor.performHyperWhisperCloudPostProcessing(
            text: "hello world", mode: hosted,
            applicationContext: ApplicationContext.none, session: CorrectionProtocol.makeSession()
        )
        #expect(processor.licenseManager === license)
        #expect(CorrectionProtocol.requests.withLock { $0 } - before == (online ? 1 : 0))
        #expect(result == (online ? "Hello world." : "hello world"))
        #expect(processor.didMutateLastRun == online)
    }
}
