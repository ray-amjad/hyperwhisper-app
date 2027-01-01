//
//  CrashRecoveryWAVScanTests.swift
//  hyperwhisperTests
//

import AVFoundation
import CoreData
import Foundation
import Testing
@testable import HyperWhisper

/// Regression guard for the orphan-WAV sweep's directory scan (HYPERWHISPER-VM).
///
/// The scan moved off the main actor onto a detached task; it must keep matching
/// exactly the same files it did before — in particular the dot-prefixed
/// `.incomplete_*.wav` ones, which `.skipsHiddenFiles` would silently drop.
struct CrashRecoveryWAVScanTests {

    private func makeTemporaryDirectory() throws -> URL {
        let directory = FileManager.default.temporaryDirectory
            .appendingPathComponent("CrashRecoveryWAVScanTests-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
        return directory
    }

    /// A quit while recording leaves the sizes at 0 with all the sound behind them.
    @MainActor
    @Test func wavThatWasNeverClosedKeepsItsSound() async throws {
        let directory = try makeTemporaryDirectory()
        defer { try? FileManager.default.removeItem(at: directory) }
        let openURL = directory.appendingPathComponent("open.wav")
        let copyURL = directory.appendingPathComponent("copy.wav")

        // The recorder's own file, copied while it is still open.
        let file = try DeviceAudioRecorder.makeOutputFile(url: openURL)
        let frames: AVAudioFrameCount = 32_000
        let buffer = try #require(AVAudioPCMBuffer(pcmFormat: file.processingFormat, frameCapacity: frames))
        buffer.frameLength = frames
        try file.write(from: buffer)
        try FileManager.default.copyItem(at: openURL, to: copyURL)
        #expect(try AVAudioFile(forReading: copyURL).length == 0)

        // Through the real recovery: the History row and the saved file have the sound.
        let persistence = PersistenceController(inMemory: true)
        let session = RecordingSession(context: persistence.container.viewContext)
        session.id = UUID()
        session.deviceId = "unknown"
        session.deviceName = "unknown"
        session.startTime = Date()
        session.audioFilePath = copyURL.path
        let recovery = CrashRecoveryManager(audioFileConverter: AudioFileConverter())
        let finalURL = try #require(
            await recovery.recoverAndConvertRecording(session: session, rawURL: copyURL, in: directory)
        )
        let recovered = try AVAudioFile(forReading: finalURL).length
        #expect(recovered > 0 && recovered <= AVAudioFramePosition(frames))
        #expect(session.transcript?.duration == Double(recovered) / 16_000)

        // A finished file is not touched.
        let before = try Data(contentsOf: finalURL)
        #expect(await CrashRecoveryManager.repairUnfinishedWAVHeader(at: finalURL) == false)
        #expect(try Data(contentsOf: finalURL) == before)
        withExtendedLifetime(file) {}
    }

    @Test func finishedEmptyWAVIsLeftAlone() async throws {
        let directory = try makeTemporaryDirectory()
        defer { try? FileManager.default.removeItem(at: directory) }
        let url = directory.appendingPathComponent("empty.wav")
        func uint32(_ value: UInt32) -> Data { withUnsafeBytes(of: value.littleEndian) { Data($0) } }
        // 16 kHz, 16-bit mono; no sound, then a 64-byte LIST chunk.
        let format = Data([1, 0, 1, 0]) + uint32(16_000) + uint32(32_000) + Data([2, 0, 16, 0])
        let chunks = Data("WAVEfmt ".utf8) + uint32(16) + format + Data("data".utf8) + uint32(0)
            + Data("LIST".utf8) + uint32(64) + Data(repeating: 0x58, count: 64)
        let wav = Data("RIFF".utf8) + uint32(UInt32(chunks.count)) + chunks
        try wav.write(to: url)
        #expect(await CrashRecoveryManager.repairUnfinishedWAVHeader(at: url) == false)
        #expect(try Data(contentsOf: url) == wav)
    }

    @MainActor
    @Test func recoveredWAVAppearsInHistoryOnce() async throws {
        let directory = try makeTemporaryDirectory()
        defer { try? FileManager.default.removeItem(at: directory) }
        let id = UUID()
        let rawURL = directory.appendingPathComponent(".incomplete_\(id).wav")
        let finalURL = directory.appendingPathComponent("\(id).wav")
        try ToneWAVFixture.write(to: rawURL, frames: 16_000)

        let persistence = PersistenceController(inMemory: true)
        let context = persistence.container.viewContext
        let session = RecordingSession(context: context)
        session.id = id
        session.deviceId = "unknown"
        session.deviceName = "unknown"
        session.startTime = Date().addingTimeInterval(-120)
        session.audioFilePath = rawURL.path
        try context.save()

        let recovery = CrashRecoveryManager(audioFileConverter: AudioFileConverter())
        for _ in 0..<2 {
            let orphans = await recovery.fetchIncompleteSessions(context: context)
            for orphan in try #require(orphans) {
                _ = await recovery.recoverAndConvertRecording(session: orphan, rawURL: rawURL, in: directory)
            }
            try context.save()
        }

        let request: NSFetchRequest<Transcript> = Transcript.fetchRequest()
        let rows = try context.fetch(request)
        #expect(rows.count == 1)
        let row = try #require(rows.first)
        #expect(row.recordingSession == session)
        #expect(session.endTime != nil)
        #expect(row.status == "failed")
        #expect(row.failedReason == "interrupted")
        #expect(row.duration == 1)
        #expect(row.audioFilePath == finalURL.path)
        let retry = TranscriptionRetryController(transcriptionPipeline: nil, persistence: persistence)
        #expect(row.mode == nil)
        #expect(HistoryRetryAction(for: row) == .chooseMode)
        #expect(!retry.canRetryTranscript(row))
        await #expect(throws: TranscriptionRetryError.originalModeDeleted) {
            _ = try await retry.retryTranscription(for: row)
        }

        // Exercise the picker's action on the recovered recording with a local test engine.
        let mode = Mode(context: context)
        mode.id = UUID()
        mode.name = "On device"
        mode.model = "base"
        mode.postProcessingMode = PostProcessingMode.off.rawValue
        mode.createdDate = Date()
        mode.modifiedDate = Date()
        try context.save()
        let picked = try #require(RetryModeChoices.available(from: [mode], isOnline: false).first)
        let provider = HeldTranscriptionProvider(supportsConcurrentPasses: true)
        let pipeline = TranscriptionPipeline()
        pipeline.providerCoordinator.engineOverrideForTesting = provider
        pipeline.providerCoordinator.selectionOverrideForTesting = { selected in
            #expect(selected === picked)
            return provider
        }
        let handler = TranscriptActionHandler(transcriptionPipeline: pipeline, persistenceController: persistence)
        #expect(!handler.canRetry(row))
        #expect(await handler.retryTranscription(row, with: picked))
        let deadline = Date().addingTimeInterval(20)
        while pipeline.fileJobs.running != nil && Date() < deadline {
            provider.releaseAll()
            try await Task.sleep(for: .milliseconds(10))
        }
        #expect(provider.finished.count == 1)
        let copy = try #require(context.fetch(request).first { $0 != row })
        #expect(copy.status == "completed")
        #expect(copy.mode == picked.name)
        #expect(HistoryRetryAction(for: copy) == .originalMode)
        #expect(row.status == "failed")
        #expect(row.mode == nil)
    }

    @Test func findsOnlyDotPrefixedIncompleteWAVs() async throws {
        let directory = try makeTemporaryDirectory()
        defer { try? FileManager.default.removeItem(at: directory) }

        let sessionId = UUID().uuidString
        let incompleteName = ".incomplete_\(sessionId).wav"
        let incompleteWAV = directory.appendingPathComponent(incompleteName)

        // The one file the sweep must find, plus three it must ignore.
        try Data([0x00]).write(to: incompleteWAV)
        try Data([0x00]).write(to: directory.appendingPathComponent("finished.wav"))
        try Data([0x00]).write(to: directory.appendingPathComponent(".incomplete_\(UUID().uuidString).caf"))
        try Data([0x00]).write(to: directory.appendingPathComponent("notes.txt"))

        let candidates = await CrashRecoveryManager.scanForUnclaimedWAVCandidates(in: directory)

        #expect(candidates.count == 1)
        let candidate = try #require(candidates.first)
        #expect(candidate.url.lastPathComponent == incompleteName)
        #expect(FileManager.default.fileExists(atPath: candidate.url.path))
        // Creation date drives the staleness guard, so it must survive the hop.
        #expect(candidate.creationDate != nil)
    }

    @Test func returnsEmptyForDirectoryWithNoIncompleteWAVs() async throws {
        let directory = try makeTemporaryDirectory()
        defer { try? FileManager.default.removeItem(at: directory) }

        try Data([0x00]).write(to: directory.appendingPathComponent("finished.wav"))

        let candidates = await CrashRecoveryManager.scanForUnclaimedWAVCandidates(in: directory)

        #expect(candidates.isEmpty)
    }

    @Test func returnsEmptyForMissingDirectory() async {
        let missing = FileManager.default.temporaryDirectory
            .appendingPathComponent("CrashRecoveryWAVScanTests-missing-\(UUID().uuidString)", isDirectory: true)

        let candidates = await CrashRecoveryManager.scanForUnclaimedWAVCandidates(in: missing)

        #expect(candidates.isEmpty)
    }
}
