//
//  BackupKeyProtectionTests.swift
//  hyperwhisperTests
//
//  The API keys and the license key of a backup are protected with a password:
//  the seal itself, the files an export writes, and what an import does with and
//  without the password. Every key here is made up.
//

import Foundation
import Testing
@testable import HyperWhisper

private let password = "Café-example-2027"

/// The keys inside `shared-backup/examples/protected-keys.hwbackup.json`.
private let vectorKeys = BackupKeys(
    apiKeys: ["groq": "example-groq-not-a-secret", "openai": "example-openai-not-a-secret"],
    licenseKey: "EXAMPLE-LICENSE-NOT-A-SECRET"
)

private func exampleURL(_ name: String) -> URL {
    URL(fileURLWithPath: #filePath)
        .deletingLastPathComponent()
        .deletingLastPathComponent()
        .deletingLastPathComponent()
        .deletingLastPathComponent()
        .appendingPathComponent("shared-backup/examples/\(name)")
}

private func topLevel(_ data: Data) throws -> [String: Any] {
    try #require(try JSONSerialization.jsonObject(with: data) as? [String: Any])
}

private func vector() throws -> BackupProtectedKeys {
    let file = try topLevel(Data(contentsOf: exampleURL("protected-keys.hwbackup.json")))
    return try #require(BackupProtectedKeys.read(fromFile: file))
}

// MARK: - The seal

struct BackupKeyProtectionTests {

    @Test func sealedKeysOpenWithTheSamePassword() throws {
        let sealed = try BackupKeyProtection.seal(vectorKeys, password: password)

        #expect(sealed.contents == [.apiKeys, .licenseKey])
        #expect(sealed.iterations == 600_000)
        #expect(try BackupKeyProtection.open(sealed, password: password) == vectorKeys)
    }

    @Test func everySealUsesAFreshSaltAndNonce() throws {
        let first = try BackupKeyProtection.seal(vectorKeys, password: password)
        let second = try BackupKeyProtection.seal(vectorKeys, password: password)

        #expect(first.salt != second.salt)
        #expect(first.nonce != second.nonce)
        #expect(first.ciphertext != second.ciphertext)
    }

    /// The shared example was made outside the app, so this pins the format.
    @Test func theSharedExampleOpensAndSealsToTheSameBytes() throws {
        let example = try vector()

        #expect(try BackupKeyProtection.open(example, password: password) == vectorKeys)
        // The same password typed with a separate accent.
        #expect(try BackupKeyProtection.open(example, password: "Cafe\u{301}-example-2027") == vectorKeys)

        let salt = try #require(Data(base64Encoded: example.salt))
        let nonce = try #require(Data(base64Encoded: example.nonce))
        #expect(try BackupKeyProtection.seal(vectorKeys, password: password, salt: salt, nonce: nonce) == example)
    }

    @Test func anotherPasswordDoesNotOpen() throws {
        let example = try vector()
        for wrong in ["cafe-example-2027", "Café-example-2027 ", ""] {
            #expect(throws: BackupKeyProtectionError.wrongPassword) {
                try BackupKeyProtection.open(example, password: wrong)
            }
        }
    }

    @Test func aChangedHeaderNonceOrCiphertextDoesNotOpen() throws {
        let example = try vector()

        func flipped(_ base64: String, at index: Int) throws -> String {
            var bytes = try #require(Data(base64Encoded: base64))
            bytes[index] ^= 1
            return bytes.base64EncodedString()
        }

        var contents = example
        contents.contents = [.apiKeys]
        var iterations = example
        iterations.iterations = 600_001
        var salt = example
        salt.salt = try flipped(example.salt, at: 0)
        var nonce = example
        nonce.nonce = try flipped(example.nonce, at: 0)
        var ciphertext = example
        ciphertext.ciphertext = try flipped(example.ciphertext, at: 0)
        var tag = example
        let length = try #require(Data(base64Encoded: example.ciphertext)).count
        tag.ciphertext = try flipped(example.ciphertext, at: length - 1)

        for changed in [contents, iterations, salt, nonce, ciphertext, tag] {
            #expect(throws: BackupKeyProtectionError.wrongPassword) {
                try BackupKeyProtection.open(changed, password: password)
            }
        }
    }

    @Test func anObjectOutsideTheFormatIsUnreadable() throws {
        let example = try vector()
        var changed: [BackupProtectedKeys] = []
        for count in [-1, 0, 99_999, 5_000_001, Int.max] {
            var object = example
            object.iterations = count
            changed.append(object)
        }
        var version = example
        version.formatVersion = 2
        var kdf = example
        kdf.kdf = "scrypt"
        var cipher = example
        cipher.cipher = "AES-128-GCM"
        var salt = example
        salt.salt = ""
        var nonce = example
        nonce.nonce = "not base64"
        var ciphertext = example
        ciphertext.ciphertext = "AAAA"
        changed += [version, kdf, cipher, salt, nonce, ciphertext]

        for object in changed {
            #expect(throws: BackupKeyProtectionError.unreadable) {
                try BackupKeyProtection.open(object, password: password)
            }
        }
    }

    @Test func passwordRules() {
        #expect(BackupKeyProtection.problem(password: "", repeated: "") == .tooShort)
        #expect(BackupKeyProtection.problem(password: "1234567", repeated: "1234567") == .tooShort)
        #expect(BackupKeyProtection.problem(password: "12345678", repeated: "12345679") == .mismatch)
        #expect(BackupKeyProtection.problem(password: "12345678", repeated: "12345678") == nil)
        #expect(throws: BackupKeyProtectionError.passwordTooShort) {
            try BackupKeyProtection.seal(vectorKeys, password: "1234567")
        }
    }
}

// MARK: - Export and import

@MainActor
@Suite(.serialized)
struct BackupProtectedKeysFileTests {

    /// Keeps what a restore writes, in memory.
    private final class KeyWriter: BackupAPIKeyWriting {
        private(set) var saved: [KeychainManager.APIKeyType: String] = [:]
        func saveAPIKey(_ key: String, for type: KeychainManager.APIKeyType) throws { saved[type] = key }
    }

    /// The license record, in memory.
    private final class CredentialStore: LicenseCredentialStore {
        private var storage: [LicenseCredentialDescriptor: Data] = [:]
        func read(item: LicenseCredentialDescriptor) throws -> Data? { storage[item] }
        func write(_ data: Data, item: LicenseCredentialDescriptor) throws { storage[item] = data }
        func delete(item: LicenseCredentialDescriptor) throws { storage.removeValue(forKey: item) }
    }

    /// A license manager that holds the made-up license key. `BackupManager` keeps it weakly, so
    /// the caller must hold it.
    private static func licenseManager() throws -> LicenseManager {
        let keychain = LicenseKeychainStore(credentialStore: CredentialStore())
        try keychain.replaceRecord(with: LicenseKeychainRecord(key: vectorKeys.licenseKey))
        let defaults = try #require(UserDefaults(suiteName: "BackupProtectedKeysFileTests.\(UUID().uuidString)"))
        let store = RustLicenseStore(defaults: defaults, licenseStore: keychain, seedUsage: false)
        return LicenseManager(
            networkService: LicenseNetworkService(store: store),
            loadStoredLicenseOnInit: false,
            notificationCenter: NotificationCenter()
        )
    }

    /// Fails the test when an import reads or writes the settings.
    @MainActor
    private final class UntouchedSettings: BackupImportSettingsStore {
        var defaultModelByMode: [String: String] = [:] { didSet { Issue.record("default models were written") } }
        var foreignTopLevelExtensions: String? { didSet { Issue.record("extensions were written") } }
        func current() async -> BackupSettings {
            Issue.record("the settings were read")
            return BackupManager.liveBackupSettings()
        }
        func apply(_ settings: BackupSettings) async { Issue.record("the settings were applied") }
        func restore(_ settings: BackupSettings) async { Issue.record("the settings were restored") }
    }

    private static func exportOptions(settings: Bool = false, apiKeys: Bool = true, license: Bool = false) -> ExportOptions {
        ExportOptions(
            includeSettings: settings,
            includeModes: false,
            includeVocabulary: false,
            includeAPIKeys: apiKeys,
            includeLicenseKey: license
        )
    }

    /// An instance (never `.shared`, see `BackupManager.init`) that holds the two made-up API keys.
    private static func exporter() -> BackupManager {
        let backup = BackupManager()
        backup.apiKeyReader = { type in
            switch type {
            case .groq: return vectorKeys.apiKeys?["groq"]
            case .openAI: return vectorKeys.apiKeys?["openai"]
            default: return ""
            }
        }
        return backup
    }

    private static func write(_ data: Data) throws -> URL {
        let url = FileManager.default.temporaryDirectory
            .appendingPathComponent("hw-protected-\(UUID().uuidString).json")
        try data.write(to: url)
        return url
    }

    @Test(arguments: [false, true])
    func anExportHoldsTheKeysOnlyInTheProtectedPart(universalV2: Bool) async throws {
        let license = try Self.licenseManager()
        let backup = Self.exporter()
        backup.licenseManager = license
        let encoded = await backup.encodeBackup(
            options: Self.exportOptions(license: true),
            password: password,
            universalV2: universalV2
        )
        withExtendedLifetime(license) {}
        let file = try #require(encoded)

        let text = String(decoding: file.data, as: UTF8.self)
        #expect(!text.contains("example-groq-not-a-secret"))
        #expect(!text.contains("example-openai-not-a-secret"))
        #expect(!text.contains("EXAMPLE-LICENSE-NOT-A-SECRET"))
        let members = Set(try topLevel(file.data).keys)
        #expect(members.contains(BackupProtectedKeys.memberName))
        #expect(!members.contains("apiKeys"))
        #expect(!members.contains("licenseKey"))
        #expect(members.contains("schemaVersion") == universalV2)

        // What it wrote comes back with the password.
        let url = try Self.write(file.data)
        defer { try? FileManager.default.removeItem(at: url) }
        let importer = BackupManager()
        let writer = KeyWriter()
        importer.apiKeyWriter = writer
        let contents = try #require(importer.inspectBackupFile(at: url))
        #expect(contents.hasAPIKeys && contents.apiKeysNeedPassword)
        #expect(contents.hasLicense && contents.licenseNeedsPassword)

        let keys = try await importer.unlockKeys(at: url, password: password)
        #expect(keys.keys == vectorKeys)
        let result = await importer.importSettings(
            from: url,
            options: ImportOptions(importSettings: false, importModes: false, importVocabulary: false),
            unlockedKeys: keys
        )
        #expect(result.success)
        #expect(result.apiKeysImported)
        #expect(writer.saved == [.groq: "example-groq-not-a-secret", .openAI: "example-openai-not-a-secret"])
    }

    @Test func anExportWithKeysAndNoUsablePasswordGivesNoFile() async {
        let unusablePasswords: [String?] = [nil, "", "1234567"]
        for unusable in unusablePasswords {
            let backup = Self.exporter()
            let file = await backup.encodeBackup(options: Self.exportOptions(), password: unusable, universalV2: false)
            #expect(file?.filename == nil)
            #expect(backup.lastError != nil)
        }
    }

    @Test func anExportWithoutKeysNeedsNoPassword() async throws {
        let encoded = await Self.exporter().encodeBackup(
            options: Self.exportOptions(settings: true, apiKeys: false),
            password: nil,
            universalV2: false
        )
        let members = Set(try topLevel(try #require(encoded).data).keys)
        #expect(members.contains("settings"))
        #expect(!members.contains(BackupProtectedKeys.memberName))
    }

    /// The example carries settings, vocabulary and both keys.
    @Test func aWrongPasswordChangesNothing() async throws {
        let url = exampleURL("protected-keys.hwbackup.json")
        let persistence = PersistenceController(inMemory: true)
        let writer = KeyWriter()
        let backup = BackupManager()
        backup.importPersistence = persistence
        backup.settingsStore = UntouchedSettings()
        backup.apiKeyWriter = writer
        let words = persistence.fetchAllVocabularyItems().count

        let contents = try #require(backup.inspectBackupFile(at: url))
        #expect(contents.apiKeysNeedPassword && contents.licenseNeedsPassword)
        #expect(contents.hasVocabulary)

        await #expect(throws: BackupKeyProtectionError.wrongPassword) {
            try await backup.unlockKeys(at: url, password: "another password")
        }
        // Asked to restore the keys all the same, the import stops before every section.
        let result = await backup.importSettings(from: url, options: ImportOptions(importLicenseKey: true))

        #expect(!result.success)
        #expect(!result.partialSuccess)
        #expect(result.errorMessage != nil)
        #expect(writer.saved.isEmpty)
        #expect(persistence.fetchAllVocabularyItems().count == words)
    }

    @Test func aFileReplacedAfterUnlockingChangesNothing() async throws {
        let url = try Self.write(Data(contentsOf: exampleURL("protected-keys.hwbackup.json")))
        defer { try? FileManager.default.removeItem(at: url) }
        let persistence = PersistenceController(inMemory: true)
        let words = persistence.fetchAllVocabularyItems().count
        let writer = KeyWriter()
        let backup = BackupManager()
        backup.importPersistence = persistence
        backup.apiKeyWriter = writer

        let unlocked = try await backup.unlockKeys(at: url, password: password)
        try Data(#"{"schemaVersion": 2, "vocabulary": [{"word": "Other"}]}"#.utf8).write(to: url)
        let result = await backup.importSettings(
            from: url,
            options: ImportOptions(importSettings: false, importModes: false),
            unlockedKeys: unlocked
        )

        #expect(!result.success)
        #expect(writer.saved.isEmpty)
        #expect(persistence.fetchAllVocabularyItems().count == words)
    }

    @Test func theRestImportsWithoutThePassword() async throws {
        let persistence = PersistenceController(inMemory: true)
        let writer = KeyWriter()
        let backup = BackupManager()
        backup.importPersistence = persistence
        backup.apiKeyWriter = writer

        let result = await backup.importSettings(
            from: exampleURL("protected-keys.hwbackup.json"),
            options: ImportOptions(importSettings: false, importModes: false, importAPIKeys: false)
        )

        #expect(result.success)
        #expect(result.vocabularyImported == 1)
        #expect(writer.saved.isEmpty)
    }

    /// A protected part this version cannot read is still offered, and never stops the rest.
    @Test func anUnreadableProtectedPartIsOfferedAndRefused() async throws {
        let url = try Self.write(Data("""
        {"version": 1, "exportDate": "2027-01-02T00:00:00Z", "appVersion": "1.0",
         "vocabulary": [], "protectedKeys": {"formatVersion": "later"}}
        """.utf8))
        defer { try? FileManager.default.removeItem(at: url) }
        let backup = BackupManager()
        backup.importPersistence = PersistenceController(inMemory: true)

        let contents = try #require(backup.inspectBackupFile(at: url))
        #expect(contents.apiKeysNeedPassword && contents.licenseNeedsPassword)
        await #expect(throws: BackupKeyProtectionError.unreadable) {
            try await backup.unlockKeys(at: url, password: password)
        }
        let result = await backup.importSettings(
            from: url,
            options: ImportOptions(importSettings: false, importModes: false, importAPIKeys: false)
        )
        #expect(result.success)
    }

    @Test func aPlainFileAsksForNoPassword() async throws {
        let url = try Self.write(Data("""
        {"version": 1, "exportDate": "2026-10-07T00:00:00Z", "appVersion": "1.0",
         "apiKeys": {"openai": "placeholder-one"}, "licenseKey": "placeholder-licence"}
        """.utf8))
        defer { try? FileManager.default.removeItem(at: url) }
        let writer = KeyWriter()
        let backup = BackupManager()
        backup.apiKeyWriter = writer

        let contents = try #require(backup.inspectBackupFile(at: url))
        #expect(contents.hasAPIKeys && contents.hasLicense)
        #expect(!contents.apiKeysNeedPassword && !contents.licenseNeedsPassword)
        let result = await backup.importSettings(
            from: url,
            options: ImportOptions(importSettings: false, importModes: false, importVocabulary: false)
        )
        #expect(result.success)
        #expect(writer.saved == [.openAI: "placeholder-one"])
    }
}
