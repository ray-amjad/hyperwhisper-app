//
//  Qwen3AsrCacheFolderTests.swift
//  hyperwhisperTests
//
//  The vendored Qwen3 ASR engine must read the folder FluidAudio 0.15.2
//  (HyperWhisper 2.52.0 and earlier) installed into. 0.15.2's
//  `Repo.folderName` falls through to `name` minus "-coreml", so the install
//  lives in `FluidAudio/Models/qwen3-asr-0.6b/f32`. Reading
//  `qwen3-asr-0.6b-coreml/f32` made an existing install read as not
//  downloaded after the update to 2.53.0.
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

    @Test func aModelInstalledByFluidAudio0152IsFound() throws {
        guard #available(macOS 15, *) else { return }
        let root = FileManager.default.temporaryDirectory
            .appendingPathComponent("qwen3-cache-\(UUID().uuidString)", isDirectory: true)
        defer { try? FileManager.default.removeItem(at: root) }
        // The 2.52.0 layout: Models/qwen3-asr-0.6b/f32/<required files>.
        let f32 = root.appendingPathComponent(Qwen3AsrVariant.f32.folderName, isDirectory: true)
        try FileManager.default.createDirectory(at: f32, withIntermediateDirectories: true)
        for name in [
            Qwen3AsrFileNames.audioEncoderFile,
            Qwen3AsrFileNames.decoderStatefulFile,
        ] {
            try FileManager.default.createDirectory(
                at: f32.appendingPathComponent(name, isDirectory: true),
                withIntermediateDirectories: true
            )
        }
        for name in [Qwen3AsrFileNames.embeddingsFile, Qwen3AsrFileNames.vocabularyFile] {
            try Data([0]).write(to: f32.appendingPathComponent(name))
        }
        #expect(Qwen3AsrModels.modelsExist(at: f32))
        // The folder the pre-fix build read stays empty in that layout.
        let wrong = root.appendingPathComponent("qwen3-asr-0.6b-coreml/f32", isDirectory: true)
        #expect(!Qwen3AsrModels.modelsExist(at: wrong))
    }
}
