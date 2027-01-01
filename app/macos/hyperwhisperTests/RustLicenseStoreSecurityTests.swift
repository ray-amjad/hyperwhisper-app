//
//  RustLicenseStoreSecurityTests.swift
//  hyperwhisperTests
//

import Foundation
import Testing
@testable import HyperWhisper

private enum FakeCredentialStoreError: Error {
    case readFailed
    case writeFailed
    case deleteFailed
}

private final class NotificationCountBox: @unchecked Sendable {
    var value = 0
}

private final class BoolBox: @unchecked Sendable {
    var value = false
}

private final class FakeLicenseCredentialStore: LicenseCredentialStore {
    var storage: [LicenseCredentialDescriptor: Data] = [:]
    var reads: [LicenseCredentialDescriptor] = []
    var writes: [(LicenseCredentialDescriptor, Data)] = []
    var deletions: [LicenseCredentialDescriptor] = []
    var failWrites = false
    var failDeletes = false
    var failReads = false

    func read(item: LicenseCredentialDescriptor) throws -> Data? {
        reads.append(item)
        if failReads {
            throw FakeCredentialStoreError.readFailed
        }
        return storage[item]
    }

    func write(_ data: Data, item: LicenseCredentialDescriptor) throws {
        if failWrites {
            throw FakeCredentialStoreError.writeFailed
        }
        writes.append((item, data))
        storage[item] = data
    }

    func delete(item: LicenseCredentialDescriptor) throws {
        if failDeletes {
            throw FakeCredentialStoreError.deleteFailed
        }
        deletions.append(item)
        storage.removeValue(forKey: item)
    }
}

/// Records, for every write of the licence record, whether it ran on the main
/// thread. A real `SecItemUpdate` there blocks the whole app (#1408).
private final class ThreadRecordingCredentialStore: LicenseCredentialStore, @unchecked Sendable {
    private let lock = NSLock()
    private var storage: [LicenseCredentialDescriptor: Data] = [:]
    private var licenseStateWriteOnMainThread: [Bool] = []

    /// One entry per licence-record write: `true` when it ran on the main thread.
    var licenseStateWritesOnMainThread: [Bool] {
        lock.withLock { licenseStateWriteOnMainThread }
    }

    func read(item: LicenseCredentialDescriptor) throws -> Data? {
        lock.withLock { storage[item] }
    }

    func write(_ data: Data, item: LicenseCredentialDescriptor) throws {
        let isMainThread = Thread.isMainThread
        lock.withLock {
            if item == LicenseKeychainStore.licenseStateItem {
                licenseStateWriteOnMainThread.append(isMainThread)
            }
            storage[item] = data
        }
    }

    func delete(item: LicenseCredentialDescriptor) throws {
        _ = lock.withLock { storage.removeValue(forKey: item) }
    }
}

/// Holds every licence-record write until the test releases it, standing in
/// for a slow `SecItemUpdate` (#1424). The wait is bounded so a regression
/// that blocks the main thread on the write fails the test instead of hanging.
private final class PersistenceResultBox: @unchecked Sendable {
    private let lock = NSLock()
    private var stored: LicenseNetworkService.ValidationPersistenceResult?

    var value: LicenseNetworkService.ValidationPersistenceResult? {
        get { lock.withLock { stored } }
        set { lock.withLock { stored = newValue } }
    }
}

private final class BlockingWriteCredentialStore: LicenseCredentialStore, @unchecked Sendable {
    private let lock = NSLock()
    private var storage: [LicenseCredentialDescriptor: Data] = [:]
    private var blocksLicenseStateWrites = false
    private var writeInFlight = false
    private let writeRelease = DispatchSemaphore(value: 0)
    /// How long a held write waits for `releaseBlockedWrite()` before it lands
    /// anyway. Long, so the in-flight window outlasts a loaded runner holding
    /// the main actor; it only bounds a regression that blocks a read on the
    /// write, which then fails instead of hanging.
    static let writeHoldSafetyBound: Double = 600
    /// Signalled when a held write starts.
    let writeStarted = DispatchSemaphore(value: 0)

    /// True while a licence-record write is held inside `write`.
    var isWriteInFlight: Bool {
        lock.withLock { writeInFlight }
    }

    func blockLicenseStateWrites() {
        lock.withLock { blocksLicenseStateWrites = true }
    }

    func releaseBlockedWrite() {
        writeRelease.signal()
    }

    func read(item: LicenseCredentialDescriptor) throws -> Data? {
        lock.withLock { storage[item] }
    }

    func write(_ data: Data, item: LicenseCredentialDescriptor) throws {
        let blocks = lock.withLock {
            item == LicenseKeychainStore.licenseStateItem && blocksLicenseStateWrites
        }
        if blocks {
            lock.withLock { writeInFlight = true }
            writeStarted.signal()
            _ = writeRelease.wait(timeout: .now() + Self.writeHoldSafetyBound)
            lock.withLock { writeInFlight = false }
        }
        lock.withLock { storage[item] = data }
    }

    func delete(item: LicenseCredentialDescriptor) throws {
        _ = lock.withLock { storage.removeValue(forKey: item) }
    }
}

/// Answers every request with HTTP 200 and an Active verdict, so a test can
/// drive `LicenseNetworkService`'s real stateful validation and commit path
/// without reaching the licence server.
private final class ActiveVerdictURLProtocol: URLProtocol {
    static func makeSession() -> URLSession {
        let config = URLSessionConfiguration.ephemeral
        config.protocolClasses = [ActiveVerdictURLProtocol.self]
        return URLSession(configuration: config)
    }

    override class func canInit(with request: URLRequest) -> Bool { true }

    override class func canonicalRequest(for request: URLRequest) -> URLRequest { request }

    override func startLoading() {
        guard let url = request.url,
              let response = HTTPURLResponse(
                url: url,
                statusCode: 200,
                httpVersion: "HTTP/1.1",
                headerFields: ["Content-Type": "application/json"]
              ) else {
            client?.urlProtocol(self, didFailWithError: URLError(.badURL))
            return
        }
        client?.urlProtocol(self, didReceive: response, cacheStoragePolicy: .notAllowed)
        client?.urlProtocol(self, didLoad: Data(#"{"status":"active"}"#.utf8))
        client?.urlProtocolDidFinishLoading(self)
    }

    override func stopLoading() {}
}

struct RustLicenseStoreSecurityTests {
    @Test func recordEncodingReadUpdateAndDeletion() throws {
        let credentials = FakeLicenseCredentialStore()
        let store = LicenseKeychainStore(credentialStore: credentials)
        let initial = LicenseKeychainRecord(
            key: "license-key",
            customerId: "customer",
            lastValidation: "12345",
            cachedStatus: "Active"
        )

        try store.replaceRecord(with: initial)

        let data = try #require(credentials.storage[LicenseKeychainStore.licenseStateItem])
        #expect(
            String(decoding: data, as: UTF8.self)
                == #"{"cachedStatus":"Active","customerId":"customer","key":"license-key","lastValidation":"12345"}"#
        )
        #expect(try store.readRecord() == initial)

        try store.mutateRecord { record in
            record?.cachedStatus = "Expired"
        }
        #expect(try store.readRecord()?.cachedStatus == "Expired")
        #expect(credentials.writes.count == 2)

        try store.replaceRecord(with: nil)
        #expect(try store.readRecord() == nil)
        #expect(credentials.deletions == [LicenseKeychainStore.licenseStateItem])
    }

    @Test func recordAndMarkerUseRequiredKeychainAttributes() {
        for item in [LicenseKeychainStore.licenseStateItem, LicenseKeychainStore.migrationMarkerItem] {
            #expect(item.itemClass == .genericPassword)
            #expect(item.service == "com.hyperwhisper.app.license")
            #expect(item.accessibility == .whenUnlockedThisDeviceOnly)
            #expect(item.synchronizable == false)
            #expect(item.usesDataProtectionKeychain)
        }
        #expect(LicenseKeychainStore.licenseStateItem.account == "license-state-v1")
        #expect(LicenseKeychainStore.migrationMarkerItem.account == "userdefaults-migration-v1")
    }

    @Test func migrationMarkerStorageIsIndependent() throws {
        let credentials = FakeLicenseCredentialStore()
        let store = LicenseKeychainStore(credentialStore: credentials)

        #expect(try !store.hasMigrationMarker())
        try store.writeMigrationMarker()
        #expect(try store.hasMigrationMarker())
        #expect(credentials.storage[LicenseKeychainStore.licenseStateItem] == nil)

        try store.deleteMigrationMarker()
        #expect(try !store.hasMigrationMarker())
        #expect(credentials.deletions == [LicenseKeychainStore.migrationMarkerItem])
    }

    @Test func legacyKeychainItemsMoveToDataProtectionKeychain() throws {
        let credentials = FakeLicenseCredentialStore()
        let store = LicenseKeychainStore(credentialStore: credentials)
        let recordData = Data(#"{"key":"legacy-key"}"#.utf8)
        let markerData = Data("complete".utf8)
        credentials.storage[LicenseKeychainStore.legacyLicenseStateItem] = recordData
        credentials.storage[LicenseKeychainStore.legacyMigrationMarkerItem] = markerData

        try store.migrateLegacyKeychainItemsIfNeeded()

        #expect(credentials.storage[LicenseKeychainStore.licenseStateItem] == recordData)
        #expect(credentials.storage[LicenseKeychainStore.migrationMarkerItem] == markerData)
        #expect(credentials.storage[LicenseKeychainStore.legacyLicenseStateItem] == nil)
        #expect(credentials.storage[LicenseKeychainStore.legacyMigrationMarkerItem] == nil)
    }

    @Test func failedProtectedKeychainWriteKeepsLegacyItemForRetry() throws {
        let credentials = FakeLicenseCredentialStore()
        let store = LicenseKeychainStore(credentialStore: credentials)
        let recordData = Data(#"{"key":"legacy-key"}"#.utf8)
        credentials.storage[LicenseKeychainStore.legacyLicenseStateItem] = recordData
        credentials.failWrites = true

        #expect(throws: FakeCredentialStoreError.self) {
            try store.migrateLegacyKeychainItemsIfNeeded()
        }

        #expect(credentials.storage[LicenseKeychainStore.legacyLicenseStateItem] == recordData)
        #expect(credentials.storage[LicenseKeychainStore.licenseStateItem] == nil)
    }

    @Test func concurrentMutationsAreSerialized() throws {
        let credentials = FakeLicenseCredentialStore()
        let store = LicenseKeychainStore(credentialStore: credentials)
        try store.replaceRecord(with: LicenseKeychainRecord(customerId: "0"))

        DispatchQueue.concurrentPerform(iterations: 100) { _ in
            try! store.mutateRecord { record in
                let current = Int(record?.customerId ?? "0") ?? 0
                record?.customerId = String(current + 1)
            }
        }

        #expect(try store.readRecord()?.customerId == "100")
    }

    @Test func failedAtomicReplacementKeepsPriorRecordAndThrows() throws {
        let credentials = FakeLicenseCredentialStore()
        let store = LicenseKeychainStore(credentialStore: credentials)
        let prior = LicenseKeychainRecord(
            key: "prior-key",
            customerId: "prior-customer",
            lastValidation: "100",
            cachedStatus: "Active"
        )
        try store.replaceRecord(with: prior)
        credentials.failWrites = true

        var visibleError: Error?
        do {
            try store.replaceRecord(with: LicenseKeychainRecord(key: "replacement-key"))
        } catch {
            visibleError = error
        }

        #expect(visibleError is FakeCredentialStoreError)
        #expect(try store.readRecord() == prior)
    }

    @Test func explicitReplacementAndDeletionRecoverMalformedRecord() throws {
        let credentials = FakeLicenseCredentialStore()
        let store = LicenseKeychainStore(credentialStore: credentials)
        credentials.storage[LicenseKeychainStore.licenseStateItem] = Data("future-format".utf8)

        #expect(throws: DecodingError.self) {
            _ = try store.readRecord()
        }

        try store.replaceRecord(with: LicenseKeychainRecord(key: "replacement"))
        #expect(try store.readRecord()?.key == "replacement")

        credentials.storage[LicenseKeychainStore.licenseStateItem] = Data("malformed".utf8)
        try store.replaceRecord(with: nil)
        #expect(try store.readRecord() == nil)
    }

    @Test func explicitServiceClearRecoversMalformedRecord() throws {
        let defaults = makeDefaults()
        let credentials = FakeLicenseCredentialStore()
        let keychain = LicenseKeychainStore(credentialStore: credentials)
        try keychain.writeMigrationMarker()
        credentials.storage[LicenseKeychainStore.licenseStateItem] = Data("future-format".utf8)
        let store = RustLicenseStore(defaults: defaults, licenseStore: keychain, seedUsage: false)

        #expect(LicenseNetworkService(store: store).clearStoredLicense())
        #expect(try keychain.readRecord() == nil)
    }

    @Test func successfulRecordReadIsCachedAcrossCoreFieldAccesses() throws {
        let defaults = makeDefaults()
        let credentials = FakeLicenseCredentialStore()
        let keychain = LicenseKeychainStore(credentialStore: credentials)
        try keychain.writeMigrationMarker()
        try keychain.replaceRecord(with: LicenseKeychainRecord(
            key: "key",
            customerId: "customer",
            lastValidation: "100",
            cachedStatus: "Active"
        ))
        credentials.reads.removeAll()
        let store = RustLicenseStore(defaults: defaults, licenseStore: keychain, seedUsage: false)
        credentials.reads.removeAll()

        #expect(store.get(key: RustLicenseStore.kLicenseKey) == "key")
        #expect(store.get(key: RustLicenseStore.kLicenseCustomerId) == "customer")
        #expect(store.get(key: RustLicenseStore.kLicenseLastValidation) == "100")
        #expect(store.get(key: RustLicenseStore.kLicenseCachedStatus) == "Active")
        #expect(credentials.reads == [LicenseKeychainStore.licenseStateItem])
    }

    @Test func failedReadIsDistinctAndCanRecoverInSession() throws {
        let defaults = makeDefaults()
        let credentials = FakeLicenseCredentialStore()
        let keychain = LicenseKeychainStore(credentialStore: credentials)
        try keychain.writeMigrationMarker()
        try keychain.replaceRecord(with: LicenseKeychainRecord(key: "secure-key"))
        let store = RustLicenseStore(defaults: defaults, licenseStore: keychain, seedUsage: false)

        credentials.failReads = true
        #expect(store.readStoredLicenseKey() == .unavailable)
        credentials.failReads = false
        #expect(store.readStoredLicenseKey(retryAfterFailure: true) == .present("secure-key"))
    }

    /// #1490 Deactivate: the cached read cannot see a record written past this
    /// session's cache. The secure-store read does, refreshes the cache, and a
    /// failed one answers `.unavailable` without touching the cache.
    @Test func secureStoreReadBypassesCachedRecord() throws {
        let defaults = makeDefaults()
        let credentials = FakeLicenseCredentialStore()
        let keychain = LicenseKeychainStore(credentialStore: credentials)
        try keychain.writeMigrationMarker()
        let store = RustLicenseStore(defaults: defaults, licenseStore: keychain, seedUsage: false)
        #expect(store.readStoredLicenseKey() == .missing)

        try keychain.replaceRecord(with: LicenseKeychainRecord(key: "  restored-key "))

        #expect(store.readStoredLicenseKey(retryAfterFailure: true) == .missing)
        #expect(store.readStoredLicenseKeyFromSecureStore() == .present("restored-key"))
        #expect(store.readStoredLicenseKey() == .present("restored-key"))

        credentials.failReads = true
        #expect(store.readStoredLicenseKeyFromSecureStore() == .unavailable)
        #expect(store.readStoredLicenseKey() == .present("restored-key"))
    }

    @Test func migratesOnlyTrimmedLegacyKeyAndDeletesAllPlaintextFields() throws {
        let defaults = makeDefaults()
        let credentials = FakeLicenseCredentialStore()
        let keychain = LicenseKeychainStore(credentialStore: credentials)
        defaults.set("  legacy-key  ", forKey: RustLicenseStore.kLicenseKey)
        defaults.set("forged-customer", forKey: RustLicenseStore.kLicenseCustomerId)
        defaults.set("999999", forKey: RustLicenseStore.kLicenseLastValidation)
        defaults.set("Active", forKey: RustLicenseStore.kLicenseCachedStatus)

        let store = RustLicenseStore(
            defaults: defaults,
            licenseStore: keychain,
            seedUsage: false
        )

        #expect(store.get(key: RustLicenseStore.kLicenseKey) == "legacy-key")
        #expect(store.get(key: RustLicenseStore.kLicenseCustomerId) == nil)
        #expect(store.get(key: RustLicenseStore.kLicenseLastValidation) == nil)
        #expect(store.get(key: RustLicenseStore.kLicenseCachedStatus) == nil)
        #expect(try keychain.readRecord() == LicenseKeychainRecord(key: "legacy-key"))
        #expect(try keychain.hasMigrationMarker())
        #expect(defaults.object(forKey: RustLicenseStore.kLicenseKey) == nil)
        #expect(defaults.object(forKey: RustLicenseStore.kLicenseCustomerId) == nil)
        #expect(defaults.object(forKey: RustLicenseStore.kLicenseLastValidation) == nil)
        #expect(defaults.object(forKey: RustLicenseStore.kLicenseCachedStatus) == nil)
    }

    @Test func forgedLegacyVerdictCannotCreateCachedEntitlement() throws {
        let defaults = makeDefaults()
        let keychain = LicenseKeychainStore(credentialStore: FakeLicenseCredentialStore())
        defaults.set("Active", forKey: RustLicenseStore.kLicenseCachedStatus)
        defaults.set("9999999999", forKey: RustLicenseStore.kLicenseLastValidation)
        let store = RustLicenseStore(defaults: defaults, licenseStore: keychain, seedUsage: false)

        #expect(licenseCachedStatusWithinGrace(store: store, nowUnixSecs: 1) == nil)
        #expect(licenseShouldRevalidate(store: store, nowUnixSecs: 1))
    }

    @Test func secureRecordTakesPrecedenceAndMarkerBlocksLaterDefaults() throws {
        let defaults = makeDefaults()
        let credentials = FakeLicenseCredentialStore()
        let keychain = LicenseKeychainStore(credentialStore: credentials)
        try keychain.replaceRecord(with: LicenseKeychainRecord(key: "secure-key"))
        defaults.set("forged-key", forKey: RustLicenseStore.kLicenseKey)

        let first = RustLicenseStore(defaults: defaults, licenseStore: keychain, seedUsage: false)
        #expect(first.get(key: RustLicenseStore.kLicenseKey) == "secure-key")
        #expect(try keychain.hasMigrationMarker())

        try keychain.replaceRecord(with: nil)
        defaults.set("later-forged-key", forKey: RustLicenseStore.kLicenseKey)
        let second = RustLicenseStore(defaults: defaults, licenseStore: keychain, seedUsage: false)
        #expect(second.get(key: RustLicenseStore.kLicenseKey) == nil)
        #expect(defaults.object(forKey: RustLicenseStore.kLicenseKey) == nil)
    }

    @Test func failedMigrationKeepsLegacyKeyAndRetriesWithoutPlaintextFallback() throws {
        let defaults = makeDefaults()
        let credentials = FakeLicenseCredentialStore()
        let keychain = LicenseKeychainStore(credentialStore: credentials)
        defaults.set("legacy-key", forKey: RustLicenseStore.kLicenseKey)
        credentials.failWrites = true

        let failed = RustLicenseStore(defaults: defaults, licenseStore: keychain, seedUsage: false)
        #expect(failed.get(key: RustLicenseStore.kLicenseKey) == nil)
        #expect(defaults.string(forKey: RustLicenseStore.kLicenseKey) == "legacy-key")

        credentials.failWrites = false
        let retried = RustLicenseStore(defaults: defaults, licenseStore: keychain, seedUsage: false)
        #expect(retried.get(key: RustLicenseStore.kLicenseKey) == "legacy-key")
        #expect(defaults.object(forKey: RustLicenseStore.kLicenseKey) == nil)
    }

    @MainActor
    @Test func rustVerdictCommitsAtomicallyAndClearPreservesNonLicenseState() throws {
        let defaults = makeDefaults()
        let credentials = FakeLicenseCredentialStore()
        let keychain = LicenseKeychainStore(credentialStore: credentials)
        try keychain.writeMigrationMarker()
        let store = RustLicenseStore(defaults: defaults, licenseStore: keychain, seedUsage: false)
        defaults.set("42", forKey: "com.hyperwhisper.usage.dailySeconds")
        defaults.set("3600", forKey: "com.hyperwhisper.config.trialDailyLimitSeconds")

        let persisted = LicenseNetworkService.persistValidationVerdictIfCurrent(
            store: store,
            status: .active,
            attemptedKey: "secure-key",
            expectedStoredLicenseKey: nil,
            nowUnixSecs: 123,
            isCancelled: false
        )

        #expect(persisted == .persisted)
        #expect(
            try keychain.readRecord()
                == LicenseKeychainRecord(
                    key: "secure-key",
                    customerId: nil,
                    lastValidation: "123",
                    cachedStatus: "Active"
                )
        )

        let service = LicenseNetworkService(store: store)
        #expect(service.clearStoredLicense())
        #expect(try keychain.readRecord() == nil)
        #expect(defaults.string(forKey: "com.hyperwhisper.usage.dailySeconds") == "42")
        #expect(defaults.string(forKey: "com.hyperwhisper.config.trialDailyLimitSeconds") == "3600")
    }

    @MainActor
    @Test func failedVerdictCommitAndFailedClearKeepPriorRecord() throws {
        let defaults = makeDefaults()
        let credentials = FakeLicenseCredentialStore()
        let keychain = LicenseKeychainStore(credentialStore: credentials)
        try keychain.writeMigrationMarker()
        try keychain.replaceRecord(with: LicenseKeychainRecord(
            key: "prior-key",
            lastValidation: "100",
            cachedStatus: "Active"
        ))
        let store = RustLicenseStore(defaults: defaults, licenseStore: keychain, seedUsage: false)
        credentials.failWrites = true

        let result = LicenseNetworkService.persistValidationVerdictIfCurrent(
            store: store,
            status: .active,
            attemptedKey: "replacement-key",
            expectedStoredLicenseKey: nil,
            nowUnixSecs: 200,
            isCancelled: false
        )
        #expect(result == .storageFailed)
        #expect(try keychain.readRecord()?.key == "prior-key")

        credentials.failWrites = false
        credentials.failDeletes = true
        let service = LicenseNetworkService(store: store)
        #expect(!service.clearStoredLicense())
        #expect(try keychain.readRecord()?.key == "prior-key")
    }

    /// #1408 (HYPERWHISPER-10B): the stateful validation commit used to hop to
    /// the main actor, so its blocking Keychain write froze the app while
    /// securityd was slow. Called from the main actor, as LicenseManager calls
    /// it, the commit must still write the licence record off the main thread.
    @MainActor
    @Test func statefulValidationCommitWritesKeychainOffMainThread() async throws {
        let defaults = makeDefaults()
        let credentials = ThreadRecordingCredentialStore()
        let keychain = LicenseKeychainStore(credentialStore: credentials)
        try keychain.writeMigrationMarker()
        let store = RustLicenseStore(defaults: defaults, licenseStore: keychain, seedUsage: false)
        let service = LicenseNetworkService(
            store: store,
            session: ActiveVerdictURLProtocol.makeSession()
        )
        #expect(credentials.licenseStateWritesOnMainThread.isEmpty)

        let result = await service.activateLicense("off-main-key")

        #expect(result.isValid)
        #expect(!result.storagePersistenceFailed)
        #expect(try keychain.readRecord()?.key == "off-main-key")
        // Exactly one commit, and it did not run on the main thread.
        #expect(credentials.licenseStateWritesOnMainThread == [false])
    }

    /// #1424: a stateful commit holds the transaction lock across its blocking
    /// Keychain write. A main-actor licence read must not wait on it; it sees
    /// the last committed record until the write lands.
    @MainActor
    @Test func mainActorLicenceReadDoesNotWaitOnInFlightKeychainWrite() async throws {
        let defaults = makeDefaults()
        let credentials = BlockingWriteCredentialStore()
        let keychain = LicenseKeychainStore(credentialStore: credentials)
        try keychain.writeMigrationMarker()
        try keychain.replaceRecord(with: LicenseKeychainRecord(
            key: "current-key",
            lastValidation: "100",
            cachedStatus: "Active"
        ))
        let store = RustLicenseStore(defaults: defaults, licenseStore: keychain, seedUsage: false)
        let service = LicenseNetworkService(store: store)
        let manager = LicenseManager(
            networkService: service,
            loadStoredLicenseOnInit: false,
            notificationCenter: NotificationCenter()
        )
        manager.licenseStatus = .active
        // Load the committed snapshot, as the launch read does.
        #expect(manager.storedLicenseKeyReadForSeeding() == .present("current-key"))
        credentials.blockLicenseStateWrites()

        // The held write blocks its thread, so it runs on a thread of its own,
        // not the Swift concurrency pool (see SemaphoreWait.swift).
        let commitResult = PersistenceResultBox()
        let commitDone = DispatchSemaphore(value: 0)
        Thread.detachNewThread {
            commitResult.value = LicenseNetworkService.persistValidationVerdictIfCurrent(
                store: store,
                status: .active,
                attemptedKey: "current-key",
                expectedStoredLicenseKey: "current-key",
                nowUnixSecs: 200,
                isCancelled: false
            )
            commitDone.signal()
        }
        // Generous bounds: on a loaded runner the main actor can resume late.
        // The held write cannot land meanwhile; only the release below lets it.
        #expect(await waitOffThePool(for: credentials.writeStarted, seconds: 300))

        let identifier = manager.getTranscriptionIdentifier()
        let seeding = manager.storedLicenseKeyReadForSeeding()
        let stored = service.getStoredLicenseKey()
        let lastValidation = store.get(key: RustLicenseStore.kLicenseLastValidation)
        // Every read above returned while the write was still held. A read that
        // waited on the write returns only once the safety bound lets it land,
        // so this fails rather than hangs.
        #expect(credentials.isWriteInFlight)
        #expect(identifier.identifier == "current-key")
        #expect(identifier.isLicensed)
        #expect(seeding == .present("current-key"))
        #expect(stored == "current-key")
        // The staged verdict is not visible before its Keychain write lands.
        #expect(lastValidation == "100")

        credentials.releaseBlockedWrite()
        #expect(await waitOffThePool(for: commitDone, seconds: 300))
        #expect(commitResult.value == .persisted)
        #expect(store.get(key: RustLicenseStore.kLicenseLastValidation) == "200")
        #expect(try keychain.readRecord()?.lastValidation == "200")
    }

    @Test func noOpLicenseTransactionSkipsKeychainWrite() throws {
        let defaults = makeDefaults()
        let credentials = FakeLicenseCredentialStore()
        let keychain = LicenseKeychainStore(credentialStore: credentials)
        try keychain.writeMigrationMarker()
        try keychain.replaceRecord(with: LicenseKeychainRecord(key: "current-key"))
        let store = RustLicenseStore(defaults: defaults, licenseStore: keychain, seedUsage: false)
        credentials.writes.removeAll()
        credentials.failWrites = true

        #expect(store.performLicenseTransaction {})
        #expect(credentials.writes.isEmpty)
        #expect(try keychain.readRecord()?.key == "current-key")
    }

    @Test func importedReplacementClearsOldKeyBoundVerdictBeforeValidation() throws {
        let defaults = makeDefaults()
        let credentials = FakeLicenseCredentialStore()
        let keychain = LicenseKeychainStore(credentialStore: credentials)
        try keychain.writeMigrationMarker()
        try keychain.replaceRecord(with: LicenseKeychainRecord(
            key: "old-key",
            customerId: "old-customer",
            lastValidation: "100",
            cachedStatus: "Active"
        ))
        let store = RustLicenseStore(defaults: defaults, licenseStore: keychain, seedUsage: false)

        #expect(store.replaceLicenseKeyForImport(" new-key "))
        #expect(try keychain.readRecord() == LicenseKeychainRecord(key: "new-key"))

        credentials.failWrites = true
        #expect(!store.replaceLicenseKeyForImport("another-key"))
        #expect(try keychain.readRecord() == LicenseKeychainRecord(key: "new-key"))
    }

    private func makeDefaults() -> UserDefaults {
        let suiteName = "RustLicenseStoreSecurityTests.\(UUID().uuidString)"
        let defaults = UserDefaults(suiteName: suiteName)!
        defaults.removePersistentDomain(forName: suiteName)
        return defaults
    }
}

@MainActor
@Suite(.serialized)
struct BackupLicenseStorageTests {
    @Test func partialImportFailurePreservesEarlierSectionResults() {
        let result = ImportResult.partialFailure(
            "license failed",
            modesImported: 2,
            modesSkipped: 1,
            vocabularyImported: 3,
            vocabularySkipped: 4,
            apiKeysImported: true
        )

        #expect(!result.success)
        #expect(result.partialSuccess)
        #expect(result.modesImported == 2)
        #expect(result.modesSkipped == 1)
        #expect(result.vocabularyImported == 3)
        #expect(result.vocabularySkipped == 4)
        #expect(result.apiKeysImported)
        #expect(!result.licenseKeyImported)
    }

    @Test func exportReadsSharedSecureStoreInsteadOfForgedDefaults() throws {
        let suiteName = "BackupLicenseStorageTests.\(UUID().uuidString)"
        let defaults = UserDefaults(suiteName: suiteName)!
        defaults.set("forged-key", forKey: RustLicenseStore.kLicenseKey)
        let credentials = FakeLicenseCredentialStore()
        let keychain = LicenseKeychainStore(credentialStore: credentials)
        try keychain.replaceRecord(with: LicenseKeychainRecord(key: "secure-key"))
        let store = RustLicenseStore(defaults: defaults, licenseStore: keychain, seedUsage: false)
        let manager = LicenseManager(
            networkService: LicenseNetworkService(store: store),
            loadStoredLicenseOnInit: false,
            notificationCenter: NotificationCenter()
        )
        let backup = BackupManager()
        backup.licenseManager = manager

        #expect(backup.licenseKeyForExport() == "secure-key")
    }

    @Test func exportReportsSecureReadFailureInsteadOfOmittingSelectedLicense() throws {
        let suiteName = "BackupLicenseStorageTests.\(UUID().uuidString)"
        let defaults = UserDefaults(suiteName: suiteName)!
        let credentials = FakeLicenseCredentialStore()
        let keychain = LicenseKeychainStore(credentialStore: credentials)
        try keychain.writeMigrationMarker()
        let store = RustLicenseStore(defaults: defaults, licenseStore: keychain, seedUsage: false)
        credentials.failReads = true
        let manager = LicenseManager(
            networkService: LicenseNetworkService(store: store),
            loadStoredLicenseOnInit: false,
            notificationCenter: NotificationCenter()
        )
        let backup = BackupManager()
        backup.licenseManager = manager
        backup.lastError = nil

        #expect(backup.licenseKeyForExport() == nil)
        #expect(backup.lastError == "Failed to securely read the license key")
    }

    @Test func fullExportPreservesSpecificSecureReadFailure() async throws {
        let suiteName = "BackupLicenseStorageTests.\(UUID().uuidString)"
        let defaults = UserDefaults(suiteName: suiteName)!
        let credentials = FakeLicenseCredentialStore()
        let keychain = LicenseKeychainStore(credentialStore: credentials)
        try keychain.writeMigrationMarker()
        let store = RustLicenseStore(defaults: defaults, licenseStore: keychain, seedUsage: false)
        credentials.failReads = true
        let manager = LicenseManager(
            networkService: LicenseNetworkService(store: store),
            loadStoredLicenseOnInit: false,
            notificationCenter: NotificationCenter()
        )
        let backup = BackupManager()
        backup.licenseManager = manager
        backup.lastError = nil
        var options = ExportOptions()
        options.includeSettings = false
        options.includeModes = false
        options.includeVocabulary = false
        options.includeLicenseKey = true

        let exported = await backup.exportWithDialog(options: options)
        #expect(!exported)
        #expect(backup.lastError == "Failed to securely read the license key")
    }

    @Test func emptySelectedSectionsDoNotCountAsPartialSuccess() {
        #expect(!BackupManager.earlierBackupSectionsWereApplied(
            settingsApplied: false,
            modesImported: 0,
            vocabularyImported: 0,
            apiKeysImported: false
        ))
        #expect(BackupManager.earlierBackupSectionsWereApplied(
            settingsApplied: false,
            modesImported: 1,
            vocabularyImported: 0,
            apiKeysImported: false
        ))
    }

    @Test func importRequestsRevalidationOnlyAfterSecureReplacement() async {
        let service = BackupLicenseNetworkSpy()
        let manager = LicenseManager(networkService: service, loadStoredLicenseOnInit: false, notificationCenter: NotificationCenter())
        let backup = BackupManager()
        backup.licenseManager = manager

        #expect(await backup.importLicenseKeySecurely("replacement-key"))

        #expect(service.actions == ["replace", "validate"])
        #expect(service.expectedKeys == ["replacement-key"])
    }

    @Test func importedValidationPublishesCompletedResult() async {
        let service = BackupLicenseNetworkSpy()
        #expect(service.replaceStoredLicenseKeyForImport("replacement-key"))
        let manager = LicenseManager(networkService: service, loadStoredLicenseOnInit: false, notificationCenter: NotificationCenter())

        await manager.validateImportedLicenseKey("replacement-key")

        #expect(manager.licenseStatus == .active)
    }

    @Test func importWaitsForCompletedValidationBeforeReportingSuccess() async {
        let service = ControlledBackupLicenseNetworkSpy()
        let manager = LicenseManager(networkService: service, loadStoredLicenseOnInit: false, notificationCenter: NotificationCenter())
        manager.licenseStatus = .active
        let backup = BackupManager()
        backup.licenseManager = manager
        let finished = BoolBox()

        let importTask = Task {
            let result = await backup.importLicenseKeySecurely("replacement-key")
            finished.value = true
            return result
        }
        guard await service.waitForValidationCount(1) else {
            Issue.record("import validation did not start")
            return
        }

        #expect(!finished.value)
        #expect(manager.licenseStatus == .trial)
        service.completeValidation(for: "replacement-key", status: .active)

        #expect(await importTask.value)
        #expect(finished.value)
        #expect(manager.licenseStatus == .active)
    }

    @Test func launchValidationBindsVerdictToStoredKey() async {
        let service = BackupLicenseNetworkSpy()
        #expect(service.replaceStoredLicenseKeyForImport("stored-key"))
        service.actions.removeAll()
        service.requiresRevalidation = true
        let manager = LicenseManager(networkService: service, loadStoredLicenseOnInit: false, notificationCenter: NotificationCenter())

        await manager.loadStoredLicense()

        #expect(service.expectedKeys == ["stored-key"])
    }

    /// Runs overlapping imports through Tasks this test owns, so each verdict
    /// can be completed in the order needed to exercise stale-result guards.
    @Test func lateImportedValidationCannotOverrideNewerImportState() async {
        let service = ControlledBackupLicenseNetworkSpy()
        let manager = LicenseManager(networkService: service, loadStoredLicenseOnInit: false, notificationCenter: NotificationCenter())

        #expect(manager.replaceStoredLicenseKeyFromBackup("older-key"))
        let olderValidation = Task { await manager.validateImportedLicenseKey("older-key") }
        guard await service.waitForValidationCount(1) else {
            Issue.record("older validation did not start")
            return
        }
        #expect(manager.replaceStoredLicenseKeyFromBackup("newer-key"))
        let newerValidation = Task { await manager.validateImportedLicenseKey("newer-key") }
        guard await service.waitForValidationCount(2) else {
            Issue.record("newer validation did not start")
            return
        }

        service.completeValidation(for: "newer-key", status: .active)
        await newerValidation.value
        #expect(manager.licenseStatus == .active)

        service.completeValidation(for: "older-key", status: .invalid)
        await olderValidation.value
        #expect(manager.licenseStatus == .active)
        #expect(service.expectedKeys == ["older-key", "newer-key"])
    }

    @Test func lateImportedValidationCannotOverrideDeactivation() async {
        let service = ControlledBackupLicenseNetworkSpy()
        let manager = LicenseManager(networkService: service, loadStoredLicenseOnInit: false, notificationCenter: NotificationCenter())

        #expect(manager.replaceStoredLicenseKeyFromBackup("imported-key"))
        let importedValidation = Task { await manager.validateImportedLicenseKey("imported-key") }
        guard await service.waitForValidationCount(1) else {
            Issue.record("import validation did not start")
            return
        }
        #expect(await manager.deactivateLicense())
        service.completeValidation(for: "imported-key", status: .active)
        await importedValidation.value

        #expect(manager.licenseStatus == .trial)
        #expect(service.getStoredLicenseKey() == nil)
    }

    @Test func failedSecureReplacementSkipsValidation() async {
        let service = BackupLicenseNetworkSpy()
        service.replaceSucceeds = false
        let manager = LicenseManager(networkService: service, loadStoredLicenseOnInit: false, notificationCenter: NotificationCenter())
        let backup = BackupManager()
        backup.licenseManager = manager

        #expect(!(await backup.importLicenseKeySecurely("replacement-key")))
        #expect(service.actions == ["replace"])
    }

    @Test func failedClearDoesNotPublishTrialState() {
        let service = BackupLicenseNetworkSpy()
        service.clearSucceeds = false
        let manager = LicenseManager(networkService: service, loadStoredLicenseOnInit: false, notificationCenter: NotificationCenter())
        manager.licenseStatus = .active

        #expect(!manager.clearLicense())
        #expect(manager.licenseStatus == .active)
        #expect(manager.lastError != nil)
    }

    @Test func persistenceFailureKeepsPublishedActiveStateForUnchangedPriorRecord() async {
        let service = BackupLicenseNetworkSpy()
        service.validationResultOverride = LicenseValidationResult(
            isValid: false,
            status: .active,
            customerId: nil,
            customerEmail: nil,
            customerName: nil,
            errorMessage: "Could not securely save the license",
            storagePersistenceFailed: true
        )
        let manager = LicenseManager(networkService: service, loadStoredLicenseOnInit: false, notificationCenter: NotificationCenter())
        manager.licenseStatus = .active
        manager.customerEmail = "existing@example.com"

        _ = await manager.activateLicense("replacement-key")

        #expect(manager.licenseStatus == .active)
        #expect(manager.customerEmail == "existing@example.com")
        #expect(manager.lastError == "Could not securely save the license")
    }

    @Test func rejectedVerdictRevokesPublishedActiveStateWhenPersistenceFails() async {
        let service = BackupLicenseNetworkSpy()
        service.validationResultOverride = LicenseValidationResult(
            isValid: false,
            status: .invalid,
            customerId: nil,
            customerEmail: nil,
            customerName: nil,
            errorMessage: "Could not securely save the license",
            storagePersistenceFailed: true
        )
        let manager = LicenseManager(networkService: service, loadStoredLicenseOnInit: false, notificationCenter: NotificationCenter())
        manager.licenseStatus = .active
        manager.customerEmail = "existing@example.com"

        _ = await manager.activateLicense("revoked-key")

        #expect(manager.licenseStatus == .invalid)
        #expect(manager.customerEmail == nil)
        #expect(manager.lastError == "Could not securely save the license")
    }

    @Test func persistenceFailureWithoutPriorActiveStatePublishesInvalid() async {
        let service = BackupLicenseNetworkSpy()
        service.validationResultOverride = LicenseValidationResult(
            isValid: false,
            status: .invalid,
            customerId: nil,
            customerEmail: nil,
            customerName: nil,
            errorMessage: "Could not securely save the license",
            storagePersistenceFailed: true
        )
        let manager = LicenseManager(networkService: service, loadStoredLicenseOnInit: false, notificationCenter: NotificationCenter())
        manager.licenseStatus = .trial

        _ = await manager.activateLicense("new-key")

        #expect(manager.licenseStatus == .invalid)
        #expect(manager.lastError == "Could not securely save the license")
    }

    /// The service's answer when the server says Active but the key and cache
    /// did not commit (`LicenseNetworkService`, `.storageFailed`).
    private static var unsavedActiveVerdict: LicenseValidationResult {
        LicenseValidationResult(
            isValid: false,
            status: .active,
            customerId: nil,
            customerEmail: "server@example.com",
            customerName: nil,
            errorMessage: "Could not securely save the license",
            storagePersistenceFailed: true
        )
    }

    /// #1490: an Active verdict whose save failed is not an activation when
    /// the store holds no key, or a different key, for it. From any unlicensed
    /// state the published status, customer and badge stay put.
    @Test func unsavedActiveVerdictForUnstoredKeyDoesNotActivate() async {
        for storedKey in [String?.none, "other-key"] {
            for priorStatus in [LicenseStatus.trial, .invalid, .expired] {
                let service = BackupLicenseNetworkSpy()
                if let storedKey {
                    #expect(service.replaceStoredLicenseKeyForImport(storedKey))
                }
                service.validationResultOverride = Self.unsavedActiveVerdict
                let center = NotificationCenter()
                let manager = LicenseManager(
                    networkService: service,
                    loadStoredLicenseOnInit: false,
                    notificationCenter: center
                )
                manager.licenseStatus = priorStatus
                let notificationCount = NotificationCountBox()
                let observer = center.addObserver(
                    forName: .licenseStatusChanged,
                    object: nil,
                    queue: nil
                ) { _ in
                    notificationCount.value += 1
                }

                let result = await manager.activateLicense("new-key")
                center.removeObserver(observer)

                #expect(!result.isValid)
                #expect(manager.licenseStatus == priorStatus)
                #expect(manager.customerEmail == nil)
                #expect(manager.lastError == "Could not securely save the license")
                #expect(notificationCount.value == 0)
                #expect(!manager.getTranscriptionIdentifier().isLicensed)
            }
        }
    }

    /// An unsaved Active verdict for the key that IS stored (only the verdict
    /// cache failed to commit) publishes Active, and the identifier is that key.
    /// Launch revalidation starts from no cache, a cached Expired or a cached
    /// Invalid verdict (a renewal since the last check).
    @Test func unsavedActiveVerdictAtLaunchActivatesStoredKey() async {
        for cachedStatus in [LicenseStatus?.none, .expired, .invalid] {
            let service = BackupLicenseNetworkSpy()
            #expect(service.replaceStoredLicenseKeyForImport("stored-key"))
            service.requiresRevalidation = true
            service.cachedStatus = cachedStatus
            service.validationResultOverride = Self.unsavedActiveVerdict
            let manager = LicenseManager(networkService: service, loadStoredLicenseOnInit: false, notificationCenter: NotificationCenter())

            await manager.loadStoredLicense()

            #expect(manager.licenseStatus == .active)
            #expect(manager.getTranscriptionIdentifier().identifier == "stored-key")
            #expect(manager.getTranscriptionIdentifier().isLicensed)
            #expect(manager.lastError == "Could not securely save the license")
        }
    }

    /// A backup import commits the key before it validates, so an unsaved
    /// Active verdict for it is backed by the stored key.
    @Test func unsavedActiveVerdictForImportedKeyActivatesStoredKey() async {
        let service = BackupLicenseNetworkSpy()
        #expect(service.replaceStoredLicenseKeyForImport("imported-key"))
        service.validationResultOverride = Self.unsavedActiveVerdict
        let manager = LicenseManager(networkService: service, loadStoredLicenseOnInit: false, notificationCenter: NotificationCenter())

        await manager.validateImportedLicenseKey("imported-key")

        #expect(manager.licenseStatus == .active)
        #expect(manager.getTranscriptionIdentifier().identifier == "imported-key")
        #expect(manager.getTranscriptionIdentifier().isLicensed)
        #expect(manager.lastError == "Could not securely save the license")
    }

    /// Re-entering the stored key (with stray whitespace) after an Expired
    /// verdict activates it even when the new verdict could not be cached.
    @Test func unsavedActiveVerdictForReenteredStoredKeyActivates() async {
        let service = BackupLicenseNetworkSpy()
        #expect(service.replaceStoredLicenseKeyForImport("stored-key"))
        service.validationResultOverride = Self.unsavedActiveVerdict
        let manager = LicenseManager(networkService: service, loadStoredLicenseOnInit: false, notificationCenter: NotificationCenter())
        manager.licenseStatus = .expired

        _ = await manager.activateLicense("  stored-key\n")

        #expect(manager.licenseStatus == .active)
        #expect(manager.getTranscriptionIdentifier().identifier == "stored-key")
        #expect(manager.getTranscriptionIdentifier().isLicensed)
        #expect(manager.lastError == "Could not securely save the license")
    }

    /// #1490: when the secure delete fails but a fresh Keychain read finds no
    /// record, there is nothing to deactivate, so the published Active state
    /// must not stick.
    @Test func deactivateClearsPublishedStateWhenNoRecordIsStored() async {
        let service = BackupLicenseNetworkSpy()
        service.clearSucceeds = false
        service.queuedSecureStoreReads = [.missing]
        let manager = LicenseManager(networkService: service, loadStoredLicenseOnInit: false, notificationCenter: NotificationCenter())
        manager.licenseStatus = .active
        manager.customerEmail = "stale@example.com"

        #expect(await manager.deactivateLicense())

        #expect(manager.licenseStatus == .trial)
        #expect(manager.customerEmail == nil)
        #expect(manager.lastError == nil)
    }

    /// A failed delete of a record that the Keychain still holds, or that it
    /// cannot read, stays a failure: clearing the UI would hide a key the next
    /// launch restores. The session cache says `.missing` here (no stored key
    /// in the spy), so the decision must come from the secure-store read.
    @Test func failedDeactivateKeepsActiveStateWhileRecordMayRemain() async {
        for read in [RustLicenseStore.StoredLicenseKeyRead.present("stored-key"), .unavailable] {
            let service = BackupLicenseNetworkSpy()
            service.clearSucceeds = false
            service.queuedSecureStoreReads = [read]
            let manager = LicenseManager(networkService: service, loadStoredLicenseOnInit: false, notificationCenter: NotificationCenter())
            manager.licenseStatus = .active

            #expect(!(await manager.deactivateLicense()))

            #expect(manager.licenseStatus == .active)
            #expect(manager.lastError == "Could not securely remove the license")
            #expect(service.secureStoreReadCount == 1)
            #expect(service.storedReadCount == 0)
        }
    }

    /// The same decision through the real store: the delete fails and the
    /// Keychain still holds a record this session's cache never saw.
    @Test func failedDeactivateWithRealStoreKeepsKeyTheCacheMissed() async throws {
        let suiteName = "BackupLicenseStorageTests.\(UUID().uuidString)"
        let defaults = UserDefaults(suiteName: suiteName)!
        let credentials = FakeLicenseCredentialStore()
        let keychain = LicenseKeychainStore(credentialStore: credentials)
        try keychain.writeMigrationMarker()
        let store = RustLicenseStore(defaults: defaults, licenseStore: keychain, seedUsage: false)
        let manager = LicenseManager(
            networkService: LicenseNetworkService(store: store),
            loadStoredLicenseOnInit: false,
            notificationCenter: NotificationCenter()
        )
        #expect(manager.storedLicenseKeyReadForSeeding() == .missing)
        try keychain.replaceRecord(with: LicenseKeychainRecord(key: "stored-key"))
        credentials.failDeletes = true
        manager.licenseStatus = .active

        #expect(!(await manager.deactivateLicense()))

        #expect(manager.licenseStatus == .active)
        #expect(manager.lastError == "Could not securely remove the license")
        #expect(try keychain.readRecord()?.key == "stored-key")
    }

    /// The delete fails, but the Keychain holds no record: the published
    /// Active state is cleared, and the next launch agrees.
    @Test func failedDeactivateWithRealStoreClearsWhenKeychainIsEmpty() async throws {
        let suiteName = "BackupLicenseStorageTests.\(UUID().uuidString)"
        let defaults = UserDefaults(suiteName: suiteName)!
        let credentials = FakeLicenseCredentialStore()
        let keychain = LicenseKeychainStore(credentialStore: credentials)
        try keychain.writeMigrationMarker()
        let store = RustLicenseStore(defaults: defaults, licenseStore: keychain, seedUsage: false)
        let manager = LicenseManager(
            networkService: LicenseNetworkService(store: store),
            loadStoredLicenseOnInit: false,
            notificationCenter: NotificationCenter()
        )
        credentials.failDeletes = true
        manager.licenseStatus = .active
        manager.customerEmail = "stale@example.com"

        #expect(await manager.deactivateLicense())

        #expect(manager.licenseStatus == .trial)
        #expect(manager.customerEmail == nil)
        #expect(manager.lastError == nil)
    }

    @Test func missingSecureRecordClearsCustomerStateAndNotifiesObservers() async {
        let service = BackupLicenseNetworkSpy()
        let center = NotificationCenter()
        let manager = LicenseManager(
            networkService: service,
            loadStoredLicenseOnInit: false,
            notificationCenter: center
        )
        manager.licenseStatus = .active
        manager.customerEmail = "stale@example.com"
        manager.customerName = "Stale Customer"
        let notificationCount = NotificationCountBox()
        let observer = center.addObserver(
            forName: .licenseStatusChanged,
            object: nil,
            queue: nil
        ) { _ in
            notificationCount.value += 1
        }
        defer { center.removeObserver(observer) }

        await manager.loadStoredLicense()

        #expect(manager.licenseStatus == .trial)
        #expect(manager.customerEmail == nil)
        #expect(manager.customerName == nil)
        #expect(notificationCount.value == 1)
    }

    @Test func userActivationCancelsPendingSecureStorageRetry() async {
        let service = BackupLicenseNetworkSpy()
        service.queuedStoredReads = [.unavailable, .missing]
        let manager = LicenseManager(
            networkService: service,
            loadStoredLicenseOnInit: false,
            notificationCenter: NotificationCenter()
        )

        await manager.loadStoredLicense()
        _ = await manager.activateLicense("new-key")
        try? await Task.sleep(nanoseconds: 1_100_000_000)

        #expect(service.storedReadCount == 1)
        #expect(manager.licenseStatus == .active)
    }
}

private final class BackupLicenseNetworkSpy: LicenseNetworkServing {
    var actions: [String] = []
    var replaceSucceeds = true
    var clearSucceeds = true
    var expectedKeys: [String?] = []
    var validationResultOverride: LicenseValidationResult?
    var requiresRevalidation = false
    var cachedStatus: LicenseStatus?
    var queuedStoredReads: [RustLicenseStore.StoredLicenseKeyRead] = []
    var queuedSecureStoreReads: [RustLicenseStore.StoredLicenseKeyRead] = []
    private(set) var storedReadCount = 0
    private(set) var secureStoreReadCount = 0
    private var storedKey: String?
    private var validationWaiters: [CheckedContinuation<Void, Never>] = []

    func activateLicense(_ licenseKey: String) async -> LicenseValidationResult {
        validationResult
    }

    func deactivateLicense() async -> (success: Bool, error: String?) {
        guard clearSucceeds else { return (false, "Could not securely remove the license") }
        return (true, nil)
    }

    func validateLicense(
        _ licenseKey: String,
        isLaunchValidation: Bool,
        expectedStoredLicenseKey: String?
    ) async -> LicenseValidationResult {
        actions.append("validate")
        expectedKeys.append(expectedStoredLicenseKey)
        let waiters = validationWaiters
        validationWaiters.removeAll()
        waiters.forEach { $0.resume() }
        return validationResult
    }

    func waitForValidation() async {
        if actions.contains("validate") { return }
        await withCheckedContinuation { continuation in
            validationWaiters.append(continuation)
        }
    }

    func probeLicense(_ licenseKey: String) async -> LicenseValidationResult { validationResult }
    func shouldRevalidateLicense() -> Bool { requiresRevalidation }
    func getCachedLicenseStatus() -> LicenseStatus? { cachedStatus }
    func getStoredLicenseKey() -> String? { storedKey }
    func readStoredLicenseKey(retryAfterFailure: Bool) -> RustLicenseStore.StoredLicenseKeyRead {
        storedReadCount += 1
        if !queuedStoredReads.isEmpty {
            return queuedStoredReads.removeFirst()
        }
        return storedKey.map(RustLicenseStore.StoredLicenseKeyRead.present) ?? .missing
    }
    func readStoredLicenseKeyFromSecureStore() async -> RustLicenseStore.StoredLicenseKeyRead {
        secureStoreReadCount += 1
        if !queuedSecureStoreReads.isEmpty {
            return queuedSecureStoreReads.removeFirst()
        }
        return storedKey.map(RustLicenseStore.StoredLicenseKeyRead.present) ?? .missing
    }
    func clearStoredLicense() -> Bool { clearSucceeds }

    func replaceStoredLicenseKeyForImport(_ licenseKey: String) -> Bool {
        actions.append("replace")
        guard replaceSucceeds else { return false }
        storedKey = licenseKey
        return true
    }

    private var validationResult: LicenseValidationResult {
        if let validationResultOverride { return validationResultOverride }
        return LicenseValidationResult(
            isValid: true,
            status: .active,
            customerId: nil,
            customerEmail: nil,
            customerName: nil,
            errorMessage: nil
        )
    }
}

private final class ControlledBackupLicenseNetworkSpy: LicenseNetworkServing {
    private struct PendingValidation {
        let key: String
        let continuation: CheckedContinuation<LicenseValidationResult, Never>
    }

    private var storedKey: String?
    private var pending: [PendingValidation] = []
    var expectedKeys: [String?] = []

    func activateLicense(_ licenseKey: String) async -> LicenseValidationResult {
        result(status: .active)
    }

    func deactivateLicense() async -> (success: Bool, error: String?) {
        storedKey = nil
        return (true, nil)
    }

    func validateLicense(
        _ licenseKey: String,
        isLaunchValidation: Bool,
        expectedStoredLicenseKey: String?
    ) async -> LicenseValidationResult {
        expectedKeys.append(expectedStoredLicenseKey)
        return await withCheckedContinuation { continuation in
            pending.append(PendingValidation(key: licenseKey, continuation: continuation))
        }
    }

    /// Waits up to 300 s until `count` validations are in flight. On timeout, resume
    /// every pending continuation before returning false so a failed precondition
    /// cannot leave an unstructured validation Task hanging in the test host.
    ///
    /// The bound is wall-clock, not a yield count: 100 `Task.yield()` calls ran
    /// out whenever another suite held the cooperative pool, and the test failed
    /// with "validation did not start" (#1034 and #1201 CI). It is a safety
    /// timeout, not a latency budget: a loaded macOS runner took longer than the
    /// old 2 s to schedule the validation Task (#2515). The wait returns as soon
    /// as the validations start, so a passing run is no slower.
    func waitForValidationCount(_ count: Int) async -> Bool {
        let deadline = ContinuousClock.now + .seconds(300)
        while ContinuousClock.now < deadline {
            if pending.count >= count { return true }
            try? await Task.sleep(for: .milliseconds(1))
        }
        guard pending.count < count else { return true }

        let timedOut = pending
        pending.removeAll()
        for validation in timedOut {
            validation.continuation.resume(returning: result(status: .invalid))
        }
        return false
    }

    func completeValidation(for key: String, status: LicenseStatus) {
        guard let index = pending.firstIndex(where: { $0.key == key }) else { return }
        let validation = pending.remove(at: index)
        validation.continuation.resume(returning: result(status: status))
    }

    func probeLicense(_ licenseKey: String) async -> LicenseValidationResult {
        result(status: .active)
    }
    func shouldRevalidateLicense() -> Bool { false }
    func getCachedLicenseStatus() -> LicenseStatus? { nil }
    func getStoredLicenseKey() -> String? { storedKey }
    func readStoredLicenseKey(retryAfterFailure: Bool) -> RustLicenseStore.StoredLicenseKeyRead {
        storedKey.map(RustLicenseStore.StoredLicenseKeyRead.present) ?? .missing
    }
    func readStoredLicenseKeyFromSecureStore() async -> RustLicenseStore.StoredLicenseKeyRead {
        storedKey.map(RustLicenseStore.StoredLicenseKeyRead.present) ?? .missing
    }
    func clearStoredLicense() -> Bool {
        storedKey = nil
        return true
    }
    func replaceStoredLicenseKeyForImport(_ licenseKey: String) -> Bool {
        storedKey = licenseKey
        return true
    }

    private func result(status: LicenseStatus) -> LicenseValidationResult {
        LicenseValidationResult(
            isValid: status == .active,
            status: status,
            customerId: nil,
            customerEmail: nil,
            customerName: nil,
            errorMessage: status == .active ? nil : "invalid"
        )
    }
}
