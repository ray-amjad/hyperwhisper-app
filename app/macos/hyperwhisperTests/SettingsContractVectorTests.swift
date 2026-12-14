//
//  SettingsContractVectorTests.swift
//  hyperwhisperTests
//
//  The shared settings contract (hw-settings, Rust-unification piece 4) on
//  macOS. Checks `shared-conformance/settings-contract-vectors.json` against
//  the registry the Rust core carries (through the binding), then the
//  registry's macOS rows against this app's REAL defaults: the values
//  `registerHyperWhisperDefaults()` registers, the KeyboardShortcuts defaults,
//  and the raw values of the enums the settings store. The .NET heads and Rust
//  run the same file.
//

import Foundation
import KeyboardShortcuts
import Testing
@testable import HyperWhisper

@MainActor
struct SettingsContractVectorTests {

    private let document: [String: Any]
    private let registry: [HwSettingSpec]

    init() throws {
        let url = URL(fileURLWithPath: #filePath)
            .deletingLastPathComponent()
            .deletingLastPathComponent()
            .deletingLastPathComponent()
            .deletingLastPathComponent()
            .appendingPathComponent("shared-conformance/settings-contract-vectors.json")
        let object = try JSONSerialization.jsonObject(with: Data(contentsOf: url))
        document = try #require(object as? [String: Any])
        registry = settingsRegistry()
    }

    private func spec(_ key: String) throws -> HwSettingSpec {
        try #require(registry.first { $0.key == key }, "no registry row \(key)")
    }

    /// A vector value (plain JSON) and a binding value hold the same thing.
    private func same(_ json: Any?, _ value: HwSettingValue?) -> Bool {
        switch value {
        case .none, .some(.null):
            return json == nil || json is NSNull
        case .some(.bool(let v)):
            return (json as? NSNumber).map { CFGetTypeID($0) == CFBooleanGetTypeID() && $0.boolValue == v } ?? false
        case .some(.int(let v)):
            guard let n = json as? NSNumber, CFGetTypeID(n) != CFBooleanGetTypeID() else { return false }
            return n.int64Value == v
        case .some(.float(let v)):
            guard let n = json as? NSNumber, CFGetTypeID(n) != CFBooleanGetTypeID() else { return false }
            return n.doubleValue == v
        case .some(.text(let v)):
            return (json as? String) == v
        }
    }

    private static func name(_ p: HwSettingPlatform) -> String {
        switch p {
        case .macos: return "macos"
        case .windows: return "windows"
        case .linux: return "linux"
        }
    }

    private static func json(_ v: HwSettingValue?) -> Any {
        switch v {
        case .none, .some(.null): return NSNull()
        case .some(.bool(let b)): return b
        case .some(.int(let i)): return NSNumber(value: i)
        case .some(.float(let f)): return NSNumber(value: f)
        case .some(.text(let t)): return t
        }
    }

    private static func orNull(_ value: Any?) -> Any {
        value ?? NSNull()
    }

    /// A binding row in the vector file's shape, without the derived `decision`.
    private static func rowJSON(_ s: HwSettingSpec) -> NSDictionary {
        let kind: String
        switch s.kind {
        case .bool: kind = "bool"
        case .int: kind = "int"
        case .float: kind = "float"
        case .enum: kind = "enum"
        case .string: kind = "string"
        case .list: kind = "list"
        }
        let access: String
        switch s.access {
        case .setting: access = "setting"
        case .secret: access = "secret"
        case .osPermission: access = "osPermission"
        case .notSettable: access = "notSettable"
        }
        var nativeKeys: [String: Any] = [:]
        var defaults: [String: Any] = [:]
        for (p, key, value) in [(HwSettingPlatform.macos, s.macosKey, s.macosDefault),
                                (HwSettingPlatform.windows, s.windowsKey, s.windowsDefault),
                                (HwSettingPlatform.linux, s.linuxKey, s.linuxDefault)] {
            guard let key else { continue }
            nativeKeys[name(p)] = key
            defaults[name(p)] = json(value)
        }
        let row: [String: Any] = [
            "key": s.key,
            "group": s.group,
            "type": kind,
            "access": access,
            "nullable": s.nullable,
            "min": orNull(s.min.map { NSNumber(value: $0) }),
            "max": orNull(s.max.map { NSNumber(value: $0) }),
            "allowed": s.allowed.map { a -> [String: Any] in
                ["canonical": a.canonical,
                 "macos": orNull(a.macos),
                 "windows": orNull(a.windows),
                 "linux": orNull(a.linux)]
            },
            "intEnumPlatforms": s.intEnumPlatforms.map(name),
            "caseInsensitiveRead": s.caseInsensitiveReadPlatforms.map(name),
            "trimmedRead": s.trimmedReadPlatforms.map(name),
            "readAliases": s.readAliases.map { r -> [String: Any] in
                ["platform": name(r.platform), "stored": r.stored, "canonical": r.canonical]
            },
            "nullAsFalse": s.nullAsFalsePlatforms.map(name),
            "nativeKeys": nativeKeys,
            "defaults": defaults,
            "backup": orNull(s.backupCategory.flatMap { c in s.backupKey.map { "\(c).\($0)" } }),
            "defaultDrift": s.defaultDrift,
            "spellingDrift": s.spellingDrift,
            "note": s.note,
        ]
        return row as NSDictionary
    }

    // MARK: - The vectors pin the registry the core carries

    @Test func registryMatchesTheVectors() throws {
        let rows = try #require(document["settings"] as? [[String: Any]])
        #expect(rows.count == registry.count)
        for (row, spec) in zip(rows, registry) {
            #expect(row["key"] as? String == spec.key)
            let nativeKeys = row["nativeKeys"] as? [String: Any] ?? [:]
            #expect(nativeKeys["macos"] as? String == spec.macosKey, "\(spec.key) macOS key")
            let defaults = row["defaults"] as? [String: Any] ?? [:]
            #expect((defaults.keys.contains("macos")) == (spec.macosKey != nil), "\(spec.key) macOS presence")
            if spec.macosKey != nil {
                #expect(same(defaults["macos"], spec.macosDefault), "\(spec.key) macOS default")
            }
            // The whole row: type, range, values, read rules, access, backup, ...
            var pinned = row
            pinned.removeValue(forKey: "decision")
            #expect((pinned as NSDictionary).isEqual(Self.rowJSON(spec)), "\(spec.key): row differs from the binding")
        }
    }

    // MARK: - macOS's real defaults

    /// Every registered default that is a registry row carries the registry's
    /// macOS default, read back from the registration domain itself.
    @Test func registeredDefaultsMatchTheRegistry() throws {
        UserDefaults.registerHyperWhisperDefaults()
        let registered = UserDefaults.standard.volatileDomain(forName: UserDefaults.registrationDomain)
        var checked = 0
        for spec in registry {
            guard let key = spec.macosKey, let value = registered[key] else { continue }
            #expect(same(value, spec.macosDefault), "\(spec.key): registered \(value), registry \(String(describing: spec.macosDefault))")
            checked += 1
        }
        #expect(checked >= 20, "only \(checked) registered defaults are registry rows")
    }

    /// Reads `key`'s value the way the app does with nothing stored, then puts
    /// back whatever was stored.
    private func readUnset<T>(_ key: String, _ read: () -> T) -> T {
        let defaults = UserDefaults.standard
        let saved = defaults.object(forKey: key)
        defaults.removeObject(forKey: key)
        defer { if let saved { defaults.set(saved, forKey: key) } }
        return read()
    }

    /// The `@AppStorage` initial values of rows that are not in the
    /// registration dictionary, read from the real properties with the key unset.
    /// `currentModeId` is left out: the mode store writes the default mode's id
    /// there as soon as modes load, so "unset" is not observable in a test run.
    @Test func appStorageDefaultsMatchTheRegistry() throws {
        let settings = SettingsManager.shared
        let audio = AudioSettingsManager()
        let storage = StorageSettingsManager()
        let autoDelete = AutoDeleteSettingsManager()
        let reads: [(String, () -> Any)] = [
            ("streamingEnabled", { settings.streamingEnabled }),
            ("streamingProvider", { settings.streamingProvider }),
            ("streamingLanguage", { settings.streamingLanguage }),
            ("streamingDeepgramModel", { settings.streamingDeepgramModel }),
            ("streamingCloudTier", { settings.streamingCloudTier }),
            ("streamingFastFormatting", { settings.streamingFastFormatting }),
            ("selectedMicrophoneId", { audio.selectedMicrophoneId }),
            ("mediaControlMode", { audio.mediaControlMode.rawValue }),
            ("storeAsM4A", { storage.storeAsM4A }),
            (AutoDeleteDefaultsKey.enabled, { autoDelete.autoDeleteEnabled }),
            // LocalAPIServer reads these with bool(forKey:) / integer(forKey:).
            (LocalAPIServerEnabledKey, { UserDefaults.standard.bool(forKey: LocalAPIServerEnabledKey) }),
            (LocalAPIServerPersistedPortKey, { UserDefaults.standard.integer(forKey: LocalAPIServerPersistedPortKey) }),
        ]
        for (key, read) in reads {
            let row = try #require(registry.first { $0.macosKey == key }, "no registry row for macOS key \(key)")
            let value = readUnset(key, read)
            #expect(same(value, row.macosDefault), "\(row.key): app default \(value), registry \(String(describing: row.macosDefault))")
        }
    }

    @Test func shortcutDefaultsMatchTheRegistry() throws {
        let names: [KeyboardShortcuts.Name] = [
            .toggleRecordingWithTranscription, .cancelRecording, .changeMode, .startStreaming,
        ]
        for name in names {
            let key = "KeyboardShortcuts_\(name.rawValue)"
            let row = try #require(registry.first { $0.macosKey == key }, "no registry row for \(key)")
            let shortcut = try #require(name.defaultShortcut)
            guard case .text(let json) = row.macosDefault else {
                Issue.record("\(row.key): macOS default is not text")
                continue
            }
            let pinned = try #require(
                try JSONSerialization.jsonObject(with: Data(json.utf8)) as? [String: Int])
            #expect(pinned["carbonKeyCode"] == shortcut.carbonKeyCode, "\(row.key) key code")
            #expect(pinned["carbonModifiers"] == shortcut.carbonModifiers, "\(row.key) modifiers")
        }
    }

    /// The values the app stores for its enum settings are the registry's
    /// macOS spellings, no more and no fewer.
    @Test func enumRawValuesMatchTheRegistry() throws {
        func macosSpellings(_ key: String) throws -> Set<String> {
            Set(try spec(key).allowed.compactMap(\.macos))
        }
        #expect(try macosSpellings("streaming.provider") == Set(StreamingTranscriptionProvider.allCases.map(\.rawValue)))
        #expect(try macosSpellings("sound.mediaWhileRecording") == Set(MediaControlMode.allCases.map(\.rawValue)))
        #expect(try macosSpellings("shortcuts.pushToTalkMode") == Set(PushToTalkMode.allCases.map(\.rawValue)))
    }

    // MARK: - Validation and spelling cases through the binding

    private func caseValue(_ any: Any?) throws -> HwSettingValue {
        guard let object = any as? [String: Any], let first = object.first else { return .null }
        let inner = first.value
        switch first.key {
        case "bool": return .bool(v: try #require(inner as? Bool))
        case "int": return .int(v: try #require((inner as? NSNumber)?.int64Value))
        case "float": return .float(v: try #require((inner as? NSNumber)?.doubleValue))
        case "text": return .text(v: try #require(inner as? String))
        default: throw CocoaError(.coderInvalidValue)
        }
    }

    private func errorCode(_ error: Error) -> String {
        switch error as? HwSettingError {
        case .UnknownKey: return "unknownKey"
        case .NotOnPlatform: return "notOnPlatform"
        case .WrongType: return "wrongType"
        case .OutOfRange: return "outOfRange"
        case .NotAllowed: return "notAllowed"
        case .NullNotAllowed: return "nullNotAllowed"
        case .none: return "unexpected: \(error)"
        }
    }

    private func check(_ expect: Any?, _ run: () throws -> HwSettingValue, _ label: String) throws {
        let expected = try #require(expect as? [String: Any], "\(label)")
        do {
            let got = try run()
            #expect(expected["error"] == nil, "\(label): expected \(expected), got \(got)")
            if expected.keys.contains("ok") {
                #expect(try caseValue(expected["ok"]) == got, "\(label)")
            }
        } catch {
            #expect(expected["error"] as? String == errorCode(error), "\(label): \(error)")
            switch error as? HwSettingError {
            case .NotAllowed(_, let allowed):
                #expect(expected["allowed"] as? [String] == allowed, "\(label): allowed \(allowed)")
            case .OutOfRange(_, let min, let max):
                #expect(same(expected["min"], min.map { .float(v: $0) }), "\(label): min \(String(describing: min))")
                #expect(same(expected["max"], max.map { .float(v: $0) }), "\(label): max \(String(describing: max))")
            default:
                break
            }
        }
    }

    private func platform(_ name: String) throws -> HwSettingPlatform {
        switch name {
        case "macos": return .macos
        case "windows": return .windows
        case "linux": return .linux
        default: throw CocoaError(.coderInvalidValue)
        }
    }

    @Test func validationAndSpellingCases() throws {
        var cases = 0
        for c in try #require(document["validate"] as? [[String: Any]]) {
            let key = try #require(c["key"] as? String)
            let value = try caseValue(c["value"])
            try check(c["expect"], { try settingsValidate(key: key, value: value) }, "validate \(key)")
            cases += 1
        }
        for c in try #require(document["toNative"] as? [[String: Any]]) {
            let key = try #require(c["key"] as? String)
            let p = try platform(try #require(c["platform"] as? String))
            let value = try caseValue(c["value"])
            try check(c["expect"], { try settingsToNative(platform: p, key: key, value: value) }, "toNative \(key)")
            cases += 1
        }
        for c in try #require(document["toCanonical"] as? [[String: Any]]) {
            let key = try #require(c["key"] as? String)
            let p = try platform(try #require(c["platform"] as? String))
            let value = try caseValue(c["value"])
            try check(c["expect"], { try settingsToCanonical(platform: p, key: key, value: value) }, "toCanonical \(key)")
            cases += 1
        }
        #expect(cases >= 40)
    }

    /// Settings storage (hw_settings::document, Rust-unification piece 5): macOS
    /// keeps its UserDefaults store, so this only replays the load cases of
    /// `shared-conformance/settings-storage-vectors.json` through the binding,
    /// the same file the .NET heads and Rust run.
    @Test func settingsStorageVectorsReplay() throws {
        let url = URL(fileURLWithPath: #filePath)
            .deletingLastPathComponent()
            .deletingLastPathComponent()
            .deletingLastPathComponent()
            .deletingLastPathComponent()
            .appendingPathComponent("shared-conformance/settings-storage-vectors.json")
        let object = try JSONSerialization.jsonObject(with: Data(contentsOf: url))
        let vectors = try #require(object as? [String: Any])
        func json(_ text: String) throws -> NSDictionary {
            try #require(JSONSerialization.jsonObject(with: Data(text.utf8)) as? NSDictionary)
        }
        func sourceName(_ s: HwSettingsLoadSource) -> String {
            switch s {
            case .fresh: return "fresh"
            case .canonical: return "canonical"
            case .legacyMigrated: return "legacyMigrated"
            case .legacyChanged: return "legacyChanged"
            case .legacyBackup: return "legacyBackup"
            case .legacySalvaged: return "legacySalvaged"
            case .unreadable: return "unreadable"
            }
        }
        var cases = 0
        for c in try #require(vectors["load"] as? [[String: Any]]) {
            let name = c["name"] as? String ?? "?"
            let expect = try #require(c["expect"] as? [String: Any])
            let out = settingsStorageLoad(
                platform: try platform(try #require(c["platform"] as? String)),
                canonicalText: c["canonicalText"] as? String,
                legacyText: c["legacyText"] as? String,
                legacyBackupText: c["legacyBackupText"] as? String)
            #expect(sourceName(out.source) == expect["source"] as? String, "load \(name): source")
            #expect(out.writeCanonical == expect["writeCanonical"] as? Bool, "load \(name): writeCanonical")
            #expect(out.rewriteLegacy == expect["rewriteLegacy"] as? Bool, "load \(name): rewriteLegacy")
            let expectedDocument = try #require(expect["document"] as? NSDictionary)
            let document = try #require(expectedDocument.mutableCopy() as? NSMutableDictionary)
            let native = try #require(expect["native"] as? NSDictionary)
            let actual = try #require(try json(out.documentJson).mutableCopy() as? NSMutableDictionary)
            if name.contains("BOM") {
                // Foundation drops a leading BOM from a JSON string value, so the text the
                // core fingerprinted here is not the vector's text. The rest must still match.
                document.removeObject(forKey: "legacyFingerprint")
                actual.removeObject(forKey: "legacyFingerprint")
            }
            #expect(actual.isEqual(document), "load \(name): document")
            #expect(try json(out.nativeJson).isEqual(native), "load \(name): native")
            cases += 1
        }
        #expect(cases >= 20)
    }
}
