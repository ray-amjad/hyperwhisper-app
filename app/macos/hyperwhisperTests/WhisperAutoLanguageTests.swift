//
//  WhisperAutoLanguageTests.swift
//  hyperwhisperTests
//
//  Issue #3125: with language Auto, local Whisper asked whisper.cpp to detect
//  the language only. The first call returned no text, and the empty-result
//  fallback then transcribed in a second one, on every dictation.
//

import AVFoundation
import Foundation
import Testing
@testable import HyperWhisper

struct WhisperAutoLanguageTests {

    /// A multilingual model already downloaded on this Mac, smallest first.
    @MainActor private static func installedModel() -> URL? {
        ["tiny", "base", "small", "large-v3-turbo"]
            .map { WhisperModelManager.modelsDirectory.appendingPathComponent("ggml-\($0).bin") }
            .first { FileManager.default.fileExists(atPath: $0.path) }
    }

    /// The parameters are built inside `fullTranscribe`, which needs a loaded
    /// model, so this reads the source. It runs on every Mac.
    @Test func autoNeverAsksForADetectOnlyPass() throws {
        let body = try ProductionSource.slice(
            of: "app/macos/hyperwhisper/Whisper/LibWhisper.swift",
            from: "func fullTranscribe(",
            to: "func getTranscription()"
        )
        #expect(body.contains("params.detect_language = false"))
        #expect(!body.contains("params.detect_language = true"))
        #expect(body.contains("params.language = nil"))
    }

    /// A dictation with no text still gets its second try.
    @Test func theEmptyResultRetryIsStillThere() throws {
        let retry = try ProductionSource.slice(
            of: "app/macos/hyperwhisper/Managers/Transcription/Providers/Local/LibWhisperProvider.swift",
            from: "var text = await readKeptText()",
            to: "Whisper output remained empty after retries"
        )
        #expect(retry.contains("await context.getDetectedLanguage()"))
        #expect(retry.contains("await context.setLanguage(detected)"))
        #expect(retry.contains("await decode(translate: true)"))
    }

    /// The real engine: one Auto pass returns the text and the language.
    @Test(.enabled("no multilingual Whisper model is downloaded on this Mac", {
        await MainActor.run { WhisperAutoLanguageTests.installedModel() != nil }
    }))
    func oneAutoPassReturnsTextAndLanguage() async throws {
        let model = try #require(await Self.installedModel())
        let samples = try Self.spokenEnglish()
        let context = try await WhisperContext.createContext(path: model.path, model: "test")

        await context.setLanguage(nil)
        let succeeded = await context.fullTranscribe(samples: samples)
        let text = await context.getTranscription()
        let language = await context.getDetectedLanguage()
        await context.releaseResources()

        #expect(succeeded)
        #expect(text.lowercased().contains("meeting"), "the Auto pass returned '\(text)'")
        #expect(language == "en")
    }

    /// 16 kHz mono speech from the system voice.
    private static func spokenEnglish() throws -> [Float] {
        let file = FileManager.default.temporaryDirectory.appendingPathComponent("whisper-auto-\(UUID().uuidString).wav")
        defer { try? FileManager.default.removeItem(at: file) }
        let say = Process()
        say.executableURL = URL(fileURLWithPath: "/usr/bin/say")
        say.arguments = ["-v", "Samantha", "-o", file.path, "--data-format=LEI16@16000",
                         "The meeting starts at ten in the morning."]
        try say.run()
        say.waitUntilExit()
        let audio = try AVAudioFile(forReading: file)
        let buffer = try #require(AVAudioPCMBuffer(
            pcmFormat: audio.processingFormat, frameCapacity: AVAudioFrameCount(audio.length)))
        try audio.read(into: buffer)
        let channel = try #require(buffer.floatChannelData?[0])
        return Array(UnsafeBufferPointer(start: channel, count: Int(buffer.frameLength)))
    }
}
