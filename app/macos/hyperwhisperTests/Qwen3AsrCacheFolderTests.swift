//
//  Qwen3AsrCacheFolderTests.swift
//  hyperwhisperTests
//
//  The vendored Qwen3 ASR engine must read the folder FluidAudio 0.15.2
//  (HyperWhisper 2.52.0 and earlier) installed into. 0.15.2's
//  `Repo.folderName` falls through to `name` minus "-coreml", so the install
//  lives in `FluidAudio/Models/qwen3-asr-0.6b/f32`. Reading
//  `qwen3-asr-0.6b-coreml/f32` made an existing install read as not
//  downloaded after the update to 2.53.0. Builds of main between #3188 and
//  #3190 did download into `-coreml`, so that folder is still read (second)
//  and deleted.
//

import Foundation
import Testing
@testable import HyperWhisper

struct Qwen3AsrCacheFolderTests {

    @Test func theVariantFoldersAreTheOnesFluidAudio0152Used() {
        #expect(Qwen3AsrVariant.f32.folderName == "qwen3-asr-0.6b/f32")
        #expect(Qwen3AsrVariant.int8.folderName == "qwen3-asr-0.6b/int8")
    }

    @Test func theCacheDirectoryIsUnderFluidAudioModels() throws {
        guard #available(macOS 15, *) else { return }
        let f32 = Qwen3AsrModels.defaultCacheDirectory(variant: .f32)
        #expect(f32.path.hasSuffix("/FluidAudio/Models/qwen3-asr-0.6b/f32"))
        // The downloader writes into the parent of the f32 folder.
        #expect(f32.deletingLastPathComponent().lastPathComponent == "qwen3-asr-0.6b")
    }

    /// A temporary `FluidAudio/Models` stand-in, removed by the caller.
    private static func makeModelsRoot() -> URL {
        FileManager.default.temporaryDirectory
            .appendingPathComponent("qwen3-cache-\(UUID().uuidString)", isDirectory: true)
    }

    /// Writes the four files `modelsExist` requires into `root/<relative>`.
    @discardableResult
    private static func install(_ relative: String, in root: URL) throws -> URL {
        let directory = root.appendingPathComponent(relative, isDirectory: true)
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
        for name in [Qwen3AsrFileNames.audioEncoderFile, Qwen3AsrFileNames.decoderStatefulFile] {
            try FileManager.default.createDirectory(
                at: directory.appendingPathComponent(name, isDirectory: true),
                withIntermediateDirectories: true
            )
        }
        for name in [Qwen3AsrFileNames.embeddingsFile, Qwen3AsrFileNames.vocabularyFile] {
            try Data([0]).write(to: directory.appendingPathComponent(name))
        }
        return directory
    }

    @Test func aModelInstalledByFluidAudio0152IsFound() throws {
        guard #available(macOS 15, *) else { return }
        let root = Self.makeModelsRoot()
        defer { try? FileManager.default.removeItem(at: root) }
        // The 2.52.0 layout: Models/qwen3-asr-0.6b/f32/<required files>.
        let f32 = try Self.install("qwen3-asr-0.6b/f32", in: root)
        #expect(Qwen3AsrModels.modelsExist(at: f32))
        #expect(Qwen3AsrModels.installedDirectory(variant: .f32, modelsRoot: root)?.path == f32.path)
        #expect(Qwen3AsrModels.installedDirectory(variant: .int8, modelsRoot: root) == nil)
    }

    @Test func aModelInstalledByMainAfter3188IsFound() throws {
        guard #available(macOS 15, *) else { return }
        let root = Self.makeModelsRoot()
        defer { try? FileManager.default.removeItem(at: root) }
        // Builds of main between #3188 and #3190 downloaded into the -coreml folder.
        let coreml = try Self.install("qwen3-asr-0.6b-coreml/f32", in: root)
        #expect(Qwen3AsrModels.installedDirectory(variant: .f32, modelsRoot: root)?.path == coreml.path)
    }

    @Test func withBothFoldersThe252FolderWins() throws {
        guard #available(macOS 15, *) else { return }
        let root = Self.makeModelsRoot()
        defer { try? FileManager.default.removeItem(at: root) }
        let current = try Self.install("qwen3-asr-0.6b/f32", in: root)
        try Self.install("qwen3-asr-0.6b-coreml/f32", in: root)
        #expect(Qwen3AsrModels.installedDirectory(variant: .f32, modelsRoot: root)?.path == current.path)
    }

    @Test func anIncompleteFolderIsSkipped() throws {
        guard #available(macOS 15, *) else { return }
        let root = Self.makeModelsRoot()
        defer { try? FileManager.default.removeItem(at: root) }
        // A half-written qwen3-asr-0.6b/f32 does not hide a complete -coreml one.
        let partial = try Self.install("qwen3-asr-0.6b/f32", in: root)
        try FileManager.default.removeItem(at: partial.appendingPathComponent(Qwen3AsrFileNames.vocabularyFile))
        let coreml = try Self.install("qwen3-asr-0.6b-coreml/f32", in: root)
        #expect(Qwen3AsrModels.installedDirectory(variant: .f32, modelsRoot: root)?.path == coreml.path)
    }

    @Test func deletingRemovesBothFoldersAndBothVariants() throws {
        guard #available(macOS 15, *) else { return }
        let root = Self.makeModelsRoot()
        defer { try? FileManager.default.removeItem(at: root) }
        let installs = [
            try Self.install("qwen3-asr-0.6b/f32", in: root),
            try Self.install("qwen3-asr-0.6b/int8", in: root),
            try Self.install("qwen3-asr-0.6b-coreml/f32", in: root),
        ]
        // An unrelated model beside them is left alone.
        let other = try Self.install("parakeet-tdt-0.6b-v3", in: root)

        let removed = try Qwen3AsrModels.removeCachedModels(modelsRoot: root)

        #expect(Set(removed.map(\.path)) == Set(installs.map(\.path)))
        for directory in installs {
            #expect(!FileManager.default.fileExists(atPath: directory.path))
        }
        #expect(Qwen3AsrModels.installedDirectory(variant: .f32, modelsRoot: root) == nil)
        #expect(Qwen3AsrModels.installedDirectory(variant: .int8, modelsRoot: root) == nil)
        #expect(FileManager.default.fileExists(atPath: other.path))
        // Nothing left to remove: a second delete is a no-op, not an error.
        #expect(try Qwen3AsrModels.removeCachedModels(modelsRoot: root).isEmpty)
    }

    @Test func theCandidateFoldersArePreferredFirstThenCoreml() {
        guard #available(macOS 15, *) else { return }
        let root = URL(fileURLWithPath: "/tmp/models", isDirectory: true)
        let paths = Qwen3AsrModels.cacheDirectories(variant: .f32, modelsRoot: root).map(\.path)
        #expect(paths == ["/tmp/models/qwen3-asr-0.6b/f32", "/tmp/models/qwen3-asr-0.6b-coreml/f32"])
        // New downloads go to the first one.
        #expect(Qwen3AsrModels.defaultCacheDirectory(variant: .f32).path.hasSuffix("/qwen3-asr-0.6b/f32"))
    }
}
