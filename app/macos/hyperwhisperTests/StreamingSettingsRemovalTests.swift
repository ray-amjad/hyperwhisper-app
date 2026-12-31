//
//  StreamingSettingsRemovalTests.swift
//  hyperwhisperTests
//
//  Live streaming was removed from macOS. A user who had it set up keeps their
//  modes, models and History; the launch cleanup drops only the streaming
//  settings and the `startStreaming` hotkey entry, once.
//

import Foundation
import Testing
@testable import HyperWhisper

struct StreamingSettingsRemovalTests {

    private func scratchDefaults() throws -> (String, UserDefaults) {
        let name = "StreamingSettingsRemovalTests.\(UUID().uuidString)"
        return (name, try #require(UserDefaults(suiteName: name)))
    }

    @Test func removesEveryStreamingKeyAndLeavesTheRestAlone() throws {
        let (name, defaults) = try scratchDefaults()
        defer { defaults.removePersistentDomain(forName: name) }

        defaults.set(true, forKey: "streamingEnabled")
        defaults.set("de", forKey: "streamingLanguage")
        defaults.set("deepgram", forKey: "streamingProvider")
        defaults.set("geminiTranscribe", forKey: "streamingCloudTier")
        defaults.set("nova-3-medical", forKey: "streamingDeepgramModel")
        defaults.set(false, forKey: "streamingFastFormatting")
        defaults.set("parakeet-tdt-0.6b-v2", forKey: "streamingLocalParakeetVersion")
        defaults.set("nemotron-asr-3.5-latin", forKey: "streamingLocalNemotronVariant")
        defaults.set(Data([1, 2, 3]), forKey: "KeyboardShortcuts_startStreaming")
        defaults.set(Data([4, 5, 6]), forKey: "KeyboardShortcuts_toggleRecordingWithTranscription")
        defaults.set("mode-id", forKey: "currentModeId")

        let removed = PersistenceController.removeStreamingSettingsIfNeeded(defaults: defaults)

        #expect(removed == PersistenceController.removedStreamingDefaultsKeys.count)
        for key in PersistenceController.removedStreamingDefaultsKeys {
            #expect(defaults.object(forKey: key) == nil, "\(key) was left behind")
        }
        #expect(defaults.data(forKey: "KeyboardShortcuts_toggleRecordingWithTranscription") == Data([4, 5, 6]))
        #expect(defaults.string(forKey: "currentModeId") == "mode-id")
        #expect(defaults.bool(forKey: PersistenceController.removedStreamingSettingsMigrationDefaultsKey))
    }

    @Test func runsOnlyOnce() throws {
        let (name, defaults) = try scratchDefaults()
        defer { defaults.removePersistentDomain(forName: name) }

        #expect(PersistenceController.removeStreamingSettingsIfNeeded(defaults: defaults) == 0)
        #expect(defaults.bool(forKey: PersistenceController.removedStreamingSettingsMigrationDefaultsKey))

        // Nothing writes these keys any more; if something did, the cleanup
        // that already ran must not run again.
        defaults.set(true, forKey: "streamingEnabled")
        #expect(PersistenceController.removeStreamingSettingsIfNeeded(defaults: defaults) == 0)
        #expect(defaults.bool(forKey: "streamingEnabled"))
    }

    @Test func coversTheKeysTheSettingsPageStoredAndTheHotkey() {
        #expect(Set(PersistenceController.removedStreamingDefaultsKeys) == [
            "streamingEnabled", "streamingLanguage", "streamingProvider", "streamingCloudTier",
            "streamingDeepgramModel", "streamingFastFormatting", "streamingLocalParakeetVersion",
            "streamingLocalNemotronVariant", "KeyboardShortcuts_startStreaming",
        ])
    }

    /// The hotkey is gone from the app, so a new backup does not write it and
    /// an old backup's `startStreaming` entry is skipped on restore.
    @Test func theStreamingHotkeyIsNoLongerRegisteredOrRestored() {
        #expect(!BackupKeyboardShortcuts.registeredNames.contains("startStreaming"))
        let imported: [String: BackupShortcutBinding] = [
            "startStreaming": .combo(carbonKeyCode: 49, carbonModifiers: 2560),
            "changeMode": .unassigned,
        ]
        let writes = BackupKeyboardShortcuts.assignments(
            from: imported, knownNames: BackupKeyboardShortcuts.registeredNames
        )
        #expect(writes.map(\.name) == ["changeMode"])
    }
}
