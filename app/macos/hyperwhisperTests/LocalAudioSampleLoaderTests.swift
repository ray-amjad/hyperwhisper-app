//
//  LocalAudioSampleLoaderTests.swift
//  hyperwhisperTests
//
//  Regression guard for issue #771: a read fault inside the AVAudioConverter
//  input block of the shared local-provider loader (Nemotron, Qwen3 ASR) must
//  throw, not end the stream and hand back a silently truncated sample array.
//
//  WHY THE READ FAULT IS INJECTED:
//  ===============================
//  A WAV file cut short on disk does not reliably make `AVAudioFile.read(into:)`
//  throw: the file can simply yield fewer frames, which the loader correctly
//  treats as the end of the recording. A test built on such a file could pass
//  for the wrong reason. The loader therefore takes its read step as a seam.
//  These tests write a real WAV, run the real converter over it, and inject a
//  reader that performs the real `AVAudioFile` read for the first chunks and
//  then throws — the exact shape of a disk fault half way through a recording.
//
//  Issue #1516: a WAV that opens with no audio frames (an empty `data` chunk,
//  or a `fmt ` chunk and no `data` chunk) must be refused with
//  `TranscriptionError.invalidAudioFormat`, not loaded as an empty array that
//  Nemotron then reports as an empty, successful transcript. Those fixtures
//  come from `EmptyWAVFixture`, shared with AppleSpeechAudioInputTests.
//

import AVFoundation
import FluidAudio
import Foundation
import Testing
import os
@testable import HyperWhisper

struct LocalAudioSampleLoaderTests {

    private struct InjectedReadFault: Error {}

    private let logger = Logger(subsystem: "com.hyperwhisper.app", category: "LocalAudioSampleLoaderTests")

    /// Writes a mono 16-bit PCM WAV holding a 440 Hz tone, and closes it.
    private func makeWAV(sampleRate: Double, frames: AVAudioFrameCount) throws -> URL {
        try ToneWAVFixture.write(prefix: "LocalAudioSampleLoaderTests", sampleRate: sampleRate, frames: frames)
    }

    /// Runs the loader with a reader that throws on read call number `failingCall`.
    /// Returns how many times the reader was called, and records an issue unless
    /// the loader threw the #771 error.
    private func expectReadFaultThrows(sampleRate: Double, frames: AVAudioFrameCount, failingCall: Int) throws -> Int {
        let url = try makeWAV(sampleRate: sampleRate, frames: frames)
        defer { try? FileManager.default.removeItem(at: url) }

        var calls = 0
        let failingReader: LocalAudioSampleLoader.ChunkReader = { file, buffer in
            calls += 1
            if calls >= failingCall {
                throw InjectedReadFault()
            }
            try file.read(into: buffer)
        }

        do {
            let samples = try LocalAudioSampleLoader.loadMono16kSamples(
                from: url,
                providerName: "Nemotron",
                logger: logger,
                readChunk: failingReader
            )
            Issue.record("A read fault returned \(samples.count) samples instead of throwing — the truncation is silent again (#771).")
        } catch let error as TranscriptionError {
            guard case .providerNotAvailable(let provider, let reason) = error else {
                Issue.record("Expected providerNotAvailable, got \(error)")
                return calls
            }
            #expect(provider == "Nemotron")
            #expect(reason?.hasPrefix("Audio read failed:") == true, "reason was \(reason ?? "nil")")
        } catch {
            Issue.record("Expected TranscriptionError.providerNotAvailable, got \(error)")
        }
        return calls
    }

    @Test func aReadFaultMidRecordingThrowsInsteadOfReturningAShortArray() throws {
        // 1 s at 48 kHz is 12 input chunks of 4096 frames; the 4th read fails,
        // after 3 real chunks have already been resampled into the output.
        let calls = try expectReadFaultThrows(sampleRate: 48000, frames: 48000, failingCall: 4)
        #expect(calls == 4, "the converter stopped pulling input after \(calls) reads")
    }

    @Test func aReadFaultOnTheFirstChunkThrows() throws {
        let calls = try expectReadFaultThrows(sampleRate: 16000, frames: 16000, failingCall: 1)
        #expect(calls == 1)
    }

    @Test func aValidWAVAtTheTargetRateLoadsEveryFrame() throws {
        let url = try makeWAV(sampleRate: 16000, frames: 16000)
        defer { try? FileManager.default.removeItem(at: url) }

        let samples = try LocalAudioSampleLoader.loadMono16kSamples(from: url, providerName: "Nemotron", logger: logger)

        #expect(samples.count == 16000, "got \(samples.count) samples")
        #expect(samples.contains { abs($0) > 0.1 }, "the decoded tone is silent")
    }

    @Test func aWAVThatEndsExactlyOnAChunkBoundaryLoadsWithoutAReadAtTheEnd() throws {
        // 8192 frames is exactly 2 input chunks of 4096, so the 2nd real read
        // leaves the file position at its end. AVAudioFile throws on a read
        // from there, so the loader must end the stream without a 3rd read.
        let url = try makeWAV(sampleRate: 16000, frames: 8192)
        defer { try? FileManager.default.removeItem(at: url) }

        var calls = 0
        let countingReader: LocalAudioSampleLoader.ChunkReader = { file, buffer in
            calls += 1
            try file.read(into: buffer)
        }

        let samples = try LocalAudioSampleLoader.loadMono16kSamples(
            from: url,
            providerName: "Nemotron",
            logger: logger,
            readChunk: countingReader
        )

        #expect(samples.count == 8192, "got \(samples.count) samples")
        #expect(calls == 2, "the reader was called \(calls) times for 2 chunks")
    }

    @Test func aValidWAVIsResampledInFull() throws {
        let url = try makeWAV(sampleRate: 48000, frames: 48000)
        defer { try? FileManager.default.removeItem(at: url) }

        let samples = try LocalAudioSampleLoader.loadMono16kSamples(from: url, providerName: "Qwen3 ASR", logger: logger)

        // 1 s of audio at 16 kHz. The resampler may differ by a few frames at
        // the edges; a truncated decode would be thousands of frames short.
        #expect(samples.count >= 15900 && samples.count <= 16100, "got \(samples.count) samples")
    }

    // MARK: - Files with no audio frames (#1516)

    private func expectRefusedAsInvalidAudioFormat(_ url: URL, providerName: String, _ label: String) {
        do {
            let samples = try LocalAudioSampleLoader.loadMono16kSamples(from: url, providerName: providerName, logger: logger)
            Issue.record("\(label): loaded \(samples.count) samples instead of being refused — \(providerName) would report an empty transcript as a success (#1516).")
        } catch let error as TranscriptionError {
            guard case .invalidAudioFormat = error else {
                Issue.record("\(label): expected invalidAudioFormat, got \(error)")
                return
            }
        } catch {
            Issue.record("\(label): expected TranscriptionError.invalidAudioFormat, got \(error)")
        }
    }

    @Test(arguments: ["Nemotron", "Qwen3 ASR"])
    func aWAVWithNoDataChunkIsRefused(providerName: String) throws {
        // The issue's file: `fmt `, a large `LIST` chunk, and no `data` chunk.
        // It must be past Nemotron's 5,000-byte pre-flight guard, or that guard
        // and not the loader would be what refuses it.
        let url = try EmptyWAVFixture.writeFormatOnly(prefix: "LocalAudioSampleLoaderTests")
        defer { try? FileManager.default.removeItem(at: url) }
        #expect(try Data(contentsOf: url).count > 5000)

        expectRefusedAsInvalidAudioFormat(url, providerName: providerName, "fmt-only WAV")
    }

    @Test func aWAVWithAnEmptyDataChunkIsRefused() throws {
        let url = try EmptyWAVFixture.writeHeaderOnly(prefix: "LocalAudioSampleLoaderTests")
        defer { try? FileManager.default.removeItem(at: url) }

        expectRefusedAsInvalidAudioFormat(url, providerName: "Nemotron", "header-only WAV")
    }

    @Test func aOneChunkWAVStillLoads() throws {
        // The smallest real input the guard must let through: one 4096-frame chunk.
        let url = try makeWAV(sampleRate: 16000, frames: 4096)
        defer { try? FileManager.default.removeItem(at: url) }

        let samples = try LocalAudioSampleLoader.loadMono16kSamples(from: url, providerName: "Nemotron", logger: logger)

        #expect(samples.count == 4096, "got \(samples.count) samples")
    }

    // MARK: - Engines that read the file themselves (#1855)

    private static func writeEmptyWAV(formatOnly: Bool) throws -> URL {
        formatOnly
            ? try EmptyWAVFixture.writeFormatOnly(prefix: "LocalAudioSampleLoaderTests")
            : try EmptyWAVFixture.writeHeaderOnly(prefix: "LocalAudioSampleLoaderTests")
    }

    private func isInvalidAudioFormat(_ error: Error?) -> Bool {
        guard let error = error as? TranscriptionError, case .invalidAudioFormat = error else { return false }
        return LocalAPIResponder.mapTranscriptionError(error).0 == .audioDecodeFailed
    }

    @MainActor
    @Test(arguments: [true, false])
    func whisperRefusesAFileWithNoAudioFrames(formatOnly: Bool) async throws {
        let url = try Self.writeEmptyWAV(formatOnly: formatOnly)
        defer { try? FileManager.default.removeItem(at: url) }
        let whisper = LibWhisperProvider(modelManager: WhisperModelManager())

        let error = await #expect(throws: TranscriptionError.self) {
            _ = try await LibWhisperProvider.loadAndConvertAudio(from: url, logger: Logger())
        }
        #expect(isInvalidAudioFormat(error), "got \(String(describing: error))")
    }

    @Test(arguments: [true, false])
    func parakeetsCheckRefusesAFileWithNoAudioFrames(formatOnly: Bool) throws {
        let url = try Self.writeEmptyWAV(formatOnly: formatOnly)
        defer { try? FileManager.default.removeItem(at: url) }

        let error = #expect(throws: TranscriptionError.self) {
            try LocalAudioSampleLoader.refuseIfNoFrames(at: url, providerName: "Parakeet", logger: logger)
        }
        #expect(isInvalidAudioFormat(error), "got \(String(describing: error))")
    }

    @Test func parakeetsCheckLetsAudioAndUnopenableFilesThrough() throws {
        let tone = try makeWAV(sampleRate: 16000, frames: 4096)
        let garbage = FileManager.default.temporaryDirectory.appendingPathComponent("1855-\(UUID().uuidString).wav")
        try Data(repeating: 7, count: 6000).write(to: garbage)
        defer {
            try? FileManager.default.removeItem(at: tone)
            try? FileManager.default.removeItem(at: garbage)
        }
        for url in [tone, garbage] {
            try LocalAudioSampleLoader.refuseIfNoFrames(at: url, providerName: "Parakeet", logger: logger)
        }
    }

    /// Parakeet's pass needs its model on disk, which CI does not have, so the
    /// order is read from source: refuse before the runtime loads.
    @Test func parakeetChecksForFramesBeforeItLoadsItsRuntime() throws {
        let body = try ProductionSource.slice(
            of: "app/macos/hyperwhisper/Managers/Transcription/Providers/Local/ParakeetProvider.swift",
            from: "func transcribe(audioURL: URL, language: String?",
            to: "ModelResidencyRegistry.shared.markBusy("
        )
        let check = try #require(body.range(of: "LocalAudioSampleLoader.refuseIfNoFrames(at: audioURL"))
        let size = try #require(body.range(of: "throw TranscriptionError.audioTooShort("))
        let load = try #require(body.range(of: "runtime.currentManager(for:"))
        #expect(check.lowerBound < size.lowerBound)
        #expect(check.lowerBound < load.lowerBound)
    }

    /// The real engine, where a Parakeet model is installed.
    @MainActor
    @Test(.enabled(if: AsrModels.modelsExist(at: AsrModels.defaultCacheDirectory(for: .v3))), arguments: [true, false])
    func parakeetWithItsModelRefusesAFileWithNoAudioFrames(formatOnly: Bool) async throws {
        let parakeet = ParakeetProvider()
        let url = try Self.writeEmptyWAV(formatOnly: formatOnly)
        defer { try? FileManager.default.removeItem(at: url) }

        let error = await #expect(throws: TranscriptionError.self) {
            _ = try await parakeet.transcribe(audioURL: url, language: "en", mode: nil, vocabulary: [])
        }
        #expect(isInvalidAudioFormat(error), "got \(String(describing: error))")
    }
}
