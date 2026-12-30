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

    // Both errors can contain paths. The runtime launch message also reaches the inline toast.
    @Test(arguments: [
        "Transcription/Models/NemotronModelManager.swift",
        "Transcription/Coordinators/TranscriptionModelManager.swift",
        "LlamaServerController.swift",
        "AudioRecording/RecordingFlow/InlineErrorToastManager.swift"
    ])
    func errorMessagesStayOutOfPublicLogs(file: String) throws {
        let code = try ProductionSource.code(of: "app/macos/hyperwhisper/Managers/" + file)
        let publicMessage = #"\\\(\s*message\s*,\s*privacy\s*:\s*\.public\b"#
        #expect(code.range(of: publicMessage, options: .regularExpression) == nil)
    }

    @Test func customEndpointLogsOmitNamesURLsAndResponseText() throws {
        for file in ["CustomPostProcessingManager", "Transcription/PostProcessing/AIPostProcessor"] {
            let code = try ProductionSource.code(of: "app/macos/hyperwhisper/Managers/\(file).swift")
            for line in code.components(separatedBy: "\n") where line.contains("privacy: .public") {
                #expect(!line.contains("endpoint.displayURL") && !line.contains("endpoint.name"))
                #expect(!line.contains("endpoint.modelName") && !line.contains("verdict.model"))
                if file == "CustomPostProcessingManager" {
                    #expect(!line.contains("errorBody") && !line.contains("preview"))
                    #expect(!line.contains(".name,") && !line.contains(#"\(name,"#))
                }
            }
        }
    }

    @Test func allPromptPathsLogOnlyThePresenceOfTitles() throws {
        let root = "app/macos/hyperwhisper/"
        let summary = try ProductionSource.slice(
            of: root + "Utilities/ApplicationContextGatherer.swift",
            from: "func logSummary(", to: "=== END CONTEXT ==="
        )
        for field in ["Context source:", "Description:", "Context Quality:", "Focused Element Role:"] {
            #expect(summary.contains(field))
        }
        for field in ["browserTabTitle", "focusedElement.title"] {
            #expect(summary.contains("\(field) != nil"))
            #expect(summary.components(separatedBy: field).count == 2)
        }
        #expect(!summary.contains("focusedElement.value"))
        #expect(!summary.contains("screenOCRText"))

        let transcription = root + "Managers/Transcription/"
        let ai = try ProductionSource.code(of: transcription + "PostProcessing/AIPostProcessor.swift")
        let cloud = try ProductionSource.code(of: transcription + "Providers/Cloud/HyperWhisperCloudProvider.swift")
        #expect(ai.components(separatedBy: "appContext.logSummary(").count == 3)
        #expect(cloud.contains("appContext.logSummary("))
        #expect(!ai.contains("=== APPLICATION CONTEXT") && !cloud.contains("=== APPLICATION CONTEXT"))
    }

    @Test func micBoostFailureOmitsDeviceNames() throws {
        let boost = try ProductionSource.slice(
            of: "app/macos/hyperwhisper/Managers/AudioRecording/Recording/RecordingLifecycle.swift",
            from: "func startMicBoost(", to: "static func boostedMicVolume("
        )
        #expect(boost.contains(#"data: ["deviceType": deviceType]"#))
        #expect(!boost.contains("deviceName"))
    }

    @Test func runtimeHealthLogsOnlyStatus() throws {
        let code = try ProductionSource.code(of: "app/macos/hyperwhisper/Managers/LlamaServerController.swift")
        #expect(!code.contains("lastHealthResponseSnippet"))
        #expect(!code.contains("snippet, privacy: .public"))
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
    }

    @Test func updateLogsAndBreadcrumbsOmitFilePaths() throws {
        for file in [
            "AppDelegate.swift",
            "Utilities/UpdateLogger.swift",
            "Managers/Settings/StorageSettingsManager.swift",
            "Managers/AudioRecording/Recording/CrashRecoveryManager.swift"
        ] {
            let code = try ProductionSource.code(of: "app/macos/hyperwhisper/" + file)
            let pathField = #""(?:path|appPath|logPath|rawPath|finalPath|\w*URL)"\s*(?::|\]\s*=)"#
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
