//
//  BackupKeyProtection.swift
//  hyperwhisper
//
//  Seals the API keys and the license key of a backup with a password, and opens
//  them again. No UI, no files, no stored state: a password and the keys come in as
//  arguments and are never logged or kept.
//
//  The sealed object is the backup's top-level `protectedKeys`, the same in the v1
//  and the universal v2 file. `shared-backup/CLAUDE.md` describes every byte of it,
//  and `shared-backup/examples/protected-keys.hwbackup.json` is the fixed vector.
//

import CommonCrypto
import CryptoKit
import Foundation
import Security

/// The keys a backup can carry, in the clear. This is the JSON that gets sealed.
struct BackupKeys: Codable, Equatable, Sendable {
    /// Flat lowercase provider names, as in the universal `apiKeys` object.
    var apiKeys: [String: String]?
    var licenseKey: String?

    var isEmpty: Bool { (apiKeys ?? [:]).isEmpty && (licenseKey ?? "").isEmpty }
}

/// A backup's `protectedKeys` object. Every field but `ciphertext` is the header,
/// which the seal also covers: a changed header does not open.
struct BackupProtectedKeys: Codable, Equatable, Sendable {
    enum Content: String, Codable, Sendable {
        case apiKeys
        case licenseKey
    }

    var formatVersion: Int
    /// Which keys are inside, so the import can offer them before it has the password.
    var contents: [Content]
    var kdf: String
    var iterations: Int
    /// Base64, 16 bytes.
    var salt: String
    var cipher: String
    /// Base64, 12 bytes.
    var nonce: String
    /// Base64: the encrypted keys followed by the 16-byte tag.
    var ciphertext: String

    /// The file member this object is stored under.
    static let memberName = "protectedKeys"

    /// Which protected keys a parsed backup file holds; empty when it has none. An
    /// object this version cannot read counts as both, so the import can say so.
    static func contents(inFile topLevel: [String: Any]) -> [Content] {
        guard topLevel[memberName] is [String: Any] else { return [] }
        return read(fromFile: topLevel)?.contents ?? [.apiKeys, .licenseKey]
    }

    /// The sealed object of a parsed backup file, nil when absent or not of this shape.
    static func read(fromFile topLevel: [String: Any]) -> BackupProtectedKeys? {
        guard let object = topLevel[memberName] as? [String: Any],
              let data = try? JSONSerialization.data(withJSONObject: object) else { return nil }
        return try? JSONDecoder().decode(BackupProtectedKeys.self, from: data)
    }
}

/// Opened keys, with the sealed object they came out of, so that an import can check
/// it still reads the same file.
struct UnlockedBackupKeys: Equatable, Sendable {
    let keys: BackupKeys
    let source: BackupProtectedKeys
}

enum BackupKeyProtectionError: Error, Equatable {
    /// Shorter than `BackupKeyProtection.minimumPasswordLength`.
    case passwordTooShort
    /// The object is damaged, or in a format this version does not know.
    case unreadable
    /// The password does not open it (or the sealed bytes or the header changed).
    case wrongPassword
    /// A system crypto call failed.
    case cryptoFailed
}

enum BackupKeyProtection {

    static let minimumPasswordLength = 8

    static let formatVersion = 1
    static let kdf = "PBKDF2-HMAC-SHA256"
    static let cipher = "AES-256-GCM"
    static let iterations = 600_000
    /// What `open` accepts from a file, so a bad number cannot keep the app busy.
    static let acceptedIterations = 100_000...5_000_000

    private static let saltLength = 16
    private static let nonceLength = 12
    private static let tagLength = 16
    private static let keyLength = 32

    // MARK: - Password rules

    enum PasswordProblem: Equatable {
        case tooShort
        case mismatch
    }

    /// What stops a newly typed password from being used, or nil.
    static func problem(password: String, repeated: String) -> PasswordProblem? {
        if password.count < minimumPasswordLength { return .tooShort }
        if password != repeated { return .mismatch }
        return nil
    }

    // MARK: - Seal and open

    /// Seals `keys` with a fresh random salt and nonce. Slow on purpose: call it off
    /// the main thread.
    static func seal(_ keys: BackupKeys, password: String) throws -> BackupProtectedKeys {
        try seal(keys, password: password, salt: randomBytes(saltLength), nonce: randomBytes(nonceLength))
    }

    /// `seal` with a given salt and nonce. Only a test calls this directly.
    static func seal(
        _ keys: BackupKeys,
        password: String,
        salt: Data,
        nonce: Data
    ) throws -> BackupProtectedKeys {
        guard password.count >= minimumPasswordLength else { throw BackupKeyProtectionError.passwordTooShort }

        var contents: [BackupProtectedKeys.Content] = []
        if keys.apiKeys != nil { contents.append(.apiKeys) }
        if keys.licenseKey != nil { contents.append(.licenseKey) }
        var sealed = BackupProtectedKeys(
            formatVersion: formatVersion,
            contents: contents,
            kdf: kdf,
            iterations: iterations,
            salt: salt.base64EncodedString(),
            cipher: cipher,
            nonce: nonce.base64EncodedString(),
            ciphertext: ""
        )

        let encoder = JSONEncoder()
        encoder.outputFormatting = [.sortedKeys]
        let plaintext = try encoder.encode(keys)
        let key = try deriveKey(password: password, salt: salt, iterations: iterations)
        let box = try AES.GCM.seal(
            plaintext,
            using: key,
            nonce: AES.GCM.Nonce(data: nonce),
            authenticating: header(of: sealed)
        )
        sealed.ciphertext = (box.ciphertext + box.tag).base64EncodedString()
        return sealed
    }

    /// Opens a sealed object. Slow on purpose: call it off the main thread.
    static func open(_ sealed: BackupProtectedKeys, password: String) throws -> BackupKeys {
        guard !password.isEmpty else { throw BackupKeyProtectionError.wrongPassword }
        guard sealed.formatVersion == formatVersion,
              sealed.kdf == kdf,
              sealed.cipher == cipher,
              acceptedIterations.contains(sealed.iterations),
              let salt = Data(base64Encoded: sealed.salt), salt.count == saltLength,
              let nonce = Data(base64Encoded: sealed.nonce), nonce.count == nonceLength,
              let bytes = Data(base64Encoded: sealed.ciphertext), bytes.count > tagLength
        else { throw BackupKeyProtectionError.unreadable }

        let key = try deriveKey(password: password, salt: salt, iterations: sealed.iterations)
        let plaintext: Data
        do {
            let box = try AES.GCM.SealedBox(
                nonce: AES.GCM.Nonce(data: nonce),
                ciphertext: bytes.dropLast(tagLength),
                tag: bytes.suffix(tagLength)
            )
            plaintext = try AES.GCM.open(box, using: key, authenticating: header(of: sealed))
        } catch {
            throw BackupKeyProtectionError.wrongPassword
        }
        guard let keys = try? JSONDecoder().decode(BackupKeys.self, from: plaintext) else {
            throw BackupKeyProtectionError.unreadable
        }
        return keys
    }

    // MARK: - Steps

    /// The additional authenticated data: the header fields as the file holds them,
    /// one per line, after a fixed first line.
    private static func header(of sealed: BackupProtectedKeys) -> Data {
        let lines: [String] = [
            "hyperwhisper-backup-protected-keys",
            String(sealed.formatVersion),
            sealed.contents.map(\.rawValue).joined(separator: ","),
            sealed.kdf,
            String(sealed.iterations),
            sealed.salt,
            sealed.cipher,
            sealed.nonce,
        ]
        return Data(lines.joined(separator: "\n").utf8)
    }

    /// PBKDF2 over the UTF-8 bytes of the password in Unicode NFC, so the same typed
    /// password gives the same key on every system.
    private static func deriveKey(password: String, salt: Data, iterations: Int) throws -> SymmetricKey {
        let passwordBytes = Array(password.precomposedStringWithCanonicalMapping.utf8)
        let saltBytes = [UInt8](salt)
        var derived = [UInt8](repeating: 0, count: keyLength)
        let status = passwordBytes.withUnsafeBytes { passwordBuffer in
            CCKeyDerivationPBKDF(
                CCPBKDFAlgorithm(kCCPBKDF2),
                passwordBuffer.bindMemory(to: CChar.self).baseAddress,
                passwordBytes.count,
                saltBytes,
                saltBytes.count,
                CCPseudoRandomAlgorithm(kCCPRFHmacAlgSHA256),
                UInt32(iterations),
                &derived,
                keyLength
            )
        }
        guard status == Int32(kCCSuccess) else { throw BackupKeyProtectionError.cryptoFailed }
        return SymmetricKey(data: derived)
    }

    private static func randomBytes(_ count: Int) throws -> Data {
        var bytes = [UInt8](repeating: 0, count: count)
        guard SecRandomCopyBytes(kSecRandomDefault, count, &bytes) == errSecSuccess else {
            throw BackupKeyProtectionError.cryptoFailed
        }
        return Data(bytes)
    }
}
