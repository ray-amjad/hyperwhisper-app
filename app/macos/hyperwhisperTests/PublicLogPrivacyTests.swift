//
//  PublicLogPrivacyTests.swift
//  hyperwhisperTests
//

import Foundation
import Testing
@testable import HyperWhisper

struct PublicLogPrivacyTests {
    @Test func errorSummaryKeepsOnlyTypeAndCode() {
        let error = NSError(domain: "untrusted-domain", code: 42, userInfo: [
            NSLocalizedDescriptionKey: "untrusted-description",
            NSFilePathErrorKey: "untrusted-filename"
        ])
        #expect(AppLogger.errorSummary(error) == "errorType=NSError errorCode=42")
        #expect(AppLogger.errorSummary(nil) == "none")
    }

    @Test func noPublicErrorDescriptionsOrRawErrors() throws {
        let offenders = try publicInterpolations(
            matching: #"\b(?:localizedDescription|localizedFailureReason|errorDesc|errorDescription|failureDescription)|\\\(\s*(?:error|String\(\s*describing:\s*(?:error|\w+Error)\s*\))"#
        )
        #expect(offenders.isEmpty)
    }

    @Test func noPublicFilePaths() throws {
        let offenders = try publicInterpolations(
            matching: #"\b(?:path(?:\(\))?|absoluteString|\w+Path|filePathToRemove|recordingsFolder)"#
        )
        #expect(offenders.isEmpty)

        // The runtime's arguments and output can both repeat the model path.
        let controller = try ProductionSource.code(of: "app/macos/hyperwhisper/Managers/LlamaServerController.swift")
        #expect(!controller.contains("arguments.joined("))
        #expect(!controller.contains("recentRuntimeLines.joined("))
        #expect(!controller.contains(#"\(message, privacy: .public)"#))
    }

    @Test func updateLogsAndBreadcrumbsOmitFilePaths() throws {
        for file in [
            "AppDelegate.swift",
            "Utilities/UpdateLogger.swift",
            "Managers/Settings/StorageSettingsManager.swift",
            "Managers/AudioRecording/Recording/CrashRecoveryManager.swift"
        ] {
            let code = try ProductionSource.code(of: "app/macos/hyperwhisper/" + file)
            let pathField = #""(?:path|appPath|logPath|rawPath|finalPath)"\s*:"#
            #expect(code.range(of: pathField, options: .regularExpression) == nil, "\(file) includes a path field")
        }
        let updates = try ProductionSource.code(of: "app/macos/hyperwhisper/Utilities/UpdateLogger.swift")
        #expect(!updates.contains("error.localizedDescription"))
        #expect(!updates.contains("error.userInfo.compactMapValues"))
    }

    /// The privacy annotation belongs to the interpolation, independent of the logger or log level.
    private func publicInterpolations(matching expression: String) throws -> [String] {
        let files = try ProductionSource.swiftFiles(under: ProductionSource.url("app/macos/hyperwhisper"))
        try #require(!files.isEmpty)
        let pattern = "(?:" + expression + #")(?:\s*\?\?\s*"[^"\n]*")?\s*,\s*privacy\s*:\s*\.public\b"#
        let regex = try NSRegularExpression(pattern: pattern)
        var offenders: [String] = []
        for file in files {
            var code = try ProductionSource.text(of: file)
            // Backup validation reports a JSON pointer, independent of the backup file's location.
            if ["BackupManager+Export.swift", "BackupManager+ImportV2.swift"].contains(file.lastPathComponent) {
                code = code.replacingOccurrences(of: #"\(first.path,"#, with: "")
            }
            if regex.firstMatch(in: code, range: NSRange(code.startIndex..., in: code)) != nil {
                offenders.append(file.lastPathComponent)
            }
        }
        return offenders
    }
}
