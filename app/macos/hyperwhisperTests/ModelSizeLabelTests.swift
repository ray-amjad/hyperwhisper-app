//
//  ModelSizeLabelTests.swift
//  hyperwhisperTests
//
//  Pins each Model Library size label to what the app really downloads. The
//  Qwen3 label read "~1.3 GB" (a copy of the Nemotron string) while the app
//  pulled 4.19 GB, and the Nemotron and Whisper labels had drifted the same way.
//
//  The byte counts below were measured from the Hugging Face API on 2026-10-07
//  (`/api/models/<repo>/tree/main/<path>?recursive=1`, LFS size), over the files
//  the pinned code fetches. If a repo republishes its files, measure again and
//  change the label and the figure here together.
//

import Foundation
import Testing
@testable import HyperWhisper

@MainActor
struct ModelSizeLabelTests {

    /// A label may round, but it must stay within 5% of the real download.
    private static let tolerance = 0.05

    /// The label in bytes, decimal units ("1.9 GB" = 1.9e9), as the sizes are measured.
    private static func labelBytes(_ label: String) -> Double? {
        let parts = label.replacingOccurrences(of: "~", with: "").split(separator: " ")
        guard parts.count == 2, let value = Double(parts[0]) else { return nil }
        switch parts[1] {
        case "GB": return value * 1_000_000_000
        case "MB": return value * 1_000_000
        default: return nil
        }
    }

    private static func expectLabel(_ label: String, matches bytes: Int64, _ name: String) {
        // The Local API reports `size_mb` from the same label, so it must parse it too.
        #expect(ModelsEndpoint.parseSizeMB(label) != nil, "\(name): the Local API cannot parse \"\(label)\"")
        guard let parsed = Self.labelBytes(label) else {
            Issue.record("\(name): cannot read the label \"\(label)\"")
            return
        }
        let error = abs(parsed - Double(bytes)) / Double(bytes)
        #expect(
            error <= tolerance,
            "\(name): label \"\(label)\" is \(Int(error * 100))% from the measured \(bytes) bytes"
        )
    }

    // MARK: - Qwen3

    /// Every file under `f32/` in `FluidInference/qwen3-asr-0.6b-coreml` on
    /// 2026-10-07. Each `.mlpackage` and the old encoder hold a `weight.bin`,
    /// which `downloadRepo`'s keep-every-`.bin` rule let through.
    private static let qwen3F32Files: [(path: String, bytes: Int64)] = [
        ("f32/metadata.json", 1_802),
        ("f32/qwen3_asr_audio_encoder.mlmodelc/analytics/coremldata.bin", 243),
        ("f32/qwen3_asr_audio_encoder.mlmodelc/coremldata.bin", 443),
        ("f32/qwen3_asr_audio_encoder.mlmodelc/metadata.json", 2_059),
        ("f32/qwen3_asr_audio_encoder.mlmodelc/model.mil", 241_578),
        ("f32/qwen3_asr_audio_encoder.mlmodelc/weights/weight.bin", 372_796_928),
        ("f32/qwen3_asr_audio_encoder.mlpackage/Data/com.apple.CoreML/model.mlmodel", 200_798),
        ("f32/qwen3_asr_audio_encoder.mlpackage/Data/com.apple.CoreML/weights/weight.bin", 372_796_928),
        ("f32/qwen3_asr_audio_encoder.mlpackage/Manifest.json", 617),
        ("f32/qwen3_asr_audio_encoder_v2.mlmodelc/analytics/coremldata.bin", 243),
        ("f32/qwen3_asr_audio_encoder_v2.mlmodelc/coremldata.bin", 385),
        ("f32/qwen3_asr_audio_encoder_v2.mlmodelc/metadata.json", 2_088),
        ("f32/qwen3_asr_audio_encoder_v2.mlmodelc/model.mil", 726_626),
        ("f32/qwen3_asr_audio_encoder_v2.mlmodelc/weights/weight.bin", 372_798_784),
        ("f32/qwen3_asr_audio_encoder_v2.mlpackage/Data/com.apple.CoreML/model.mlmodel", 633_397),
        ("f32/qwen3_asr_audio_encoder_v2.mlpackage/Data/com.apple.CoreML/weights/weight.bin", 372_798_784),
        ("f32/qwen3_asr_audio_encoder_v2.mlpackage/Manifest.json", 617),
        ("f32/qwen3_asr_decoder_stateful.mlmodelc/analytics/coremldata.bin", 243),
        ("f32/qwen3_asr_decoder_stateful.mlmodelc/coremldata.bin", 2_347),
        ("f32/qwen3_asr_decoder_stateful.mlmodelc/metadata.json", 18_785),
        ("f32/qwen3_asr_decoder_stateful.mlmodelc/model.mil", 905_438),
        ("f32/qwen3_asr_decoder_stateful.mlmodelc/weights/weight.bin", 1_192_436_160),
        ("f32/qwen3_asr_decoder_stateful.mlpackage/Data/com.apple.CoreML/model.mlmodel", 894_694),
        ("f32/qwen3_asr_decoder_stateful.mlpackage/Data/com.apple.CoreML/weights/weight.bin", 1_192_436_160),
        ("f32/qwen3_asr_decoder_stateful.mlpackage/Manifest.json", 617),
        ("f32/qwen3_asr_embeddings.bin", 311_164_936),
        ("f32/vocab.json", 2_776_833),
    ]

    /// `downloadSubdirectory` asks the predicate about every path, and for a
    /// directory a `true` skips the whole subtree.
    private static func isKept(_ path: String) -> Bool {
        var prefix = ""
        for component in path.split(separator: "/") {
            prefix = prefix.isEmpty ? String(component) : prefix + "/" + component
            if Qwen3AsrModelManager.Constants.shouldSkipRemotePath(prefix) { return false }
        }
        return true
    }

    @Test func qwen3LabelMatchesTheTrimmedDownload() {
        Self.expectLabel(
            Qwen3AsrModelManager.Constants.sizeDescription,
            matches: Qwen3AsrModelManager.Constants.downloadBytes,
            "Qwen3 ASR"
        )
    }

    @Test func qwen3FilterKeepsExactlyTheBytesTheLabelClaims() {
        let kept = Self.qwen3F32Files.filter { Self.isKept($0.path) }
        let total = Self.qwen3F32Files.reduce(Int64(0)) { $0 + $1.bytes }
        #expect(kept.reduce(Int64(0)) { $0 + $1.bytes } == Qwen3AsrModelManager.Constants.downloadBytes)
        #expect(total == 4_193_638_533)
        #expect(kept.count == 13)
    }

    @Test func qwen3FilterKeepsEveryFileTheLoaderReads() {
        let keptPaths = Set(Self.qwen3F32Files.map(\.path).filter(Self.isKept))
        // `Qwen3AsrModels.modelsExist` and `load` in FluidAudio 0.15.2.
        for required in [
            "f32/qwen3_asr_audio_encoder_v2.mlmodelc/weights/weight.bin",
            "f32/qwen3_asr_audio_encoder_v2.mlmodelc/model.mil",
            "f32/qwen3_asr_audio_encoder_v2.mlmodelc/coremldata.bin",
            "f32/qwen3_asr_decoder_stateful.mlmodelc/weights/weight.bin",
            "f32/qwen3_asr_decoder_stateful.mlmodelc/model.mil",
            "f32/qwen3_asr_decoder_stateful.mlmodelc/coremldata.bin",
            "f32/qwen3_asr_embeddings.bin",
            "f32/vocab.json",
        ] {
            #expect(keptPaths.contains(required), "dropped \(required)")
        }
    }

    @Test func qwen3FilterSkipsSourcePackagesAndTheOldEncoder() {
        let skip = Qwen3AsrModelManager.Constants.shouldSkipRemotePath
        #expect(!skip("f32"))
        #expect(skip("f32/qwen3_asr_audio_encoder.mlmodelc"))
        #expect(skip("f32/qwen3_asr_audio_encoder.mlpackage"))
        #expect(skip("f32/qwen3_asr_audio_encoder_v2.mlpackage"))
        #expect(skip("f32/qwen3_asr_decoder_stateful.mlpackage"))
        #expect(skip("int8"))
        #expect(skip("README.md"))
    }

    // MARK: - Cohere Transcribe 2

    /// The files the app keeps under `q8/` (Nano) and `f16/` (2B), plus the
    /// `pow` exports beside them, from the Hugging Face API on 2026-12-11. Each
    /// folder also holds `.mlpackage` sources, `cohere_encoder_v2` and the
    /// alignment heads; the folder predicate skips those as whole subtrees.
    private static let cohereNanoFiles: [(path: String, bytes: Int64)] = [
        ("q8/cohere_decoder_cache_external_v3.mlmodelc/analytics/coremldata.bin", 243),
        ("q8/cohere_decoder_cache_external_v3.mlmodelc/coremldata.bin", 1_127),
        ("q8/cohere_decoder_cache_external_v3.mlmodelc/metadata.json", 8_727),
        ("q8/cohere_decoder_cache_external_v3.mlmodelc/model.mil", 198_499),
        ("q8/cohere_decoder_cache_external_v3.mlmodelc/weights/weight.bin", 167_981_120),
        ("q8/cohere_decoder_cache_external_v4.mlmodelc/analytics/coremldata.bin", 243),
        ("q8/cohere_decoder_cache_external_v4.mlmodelc/coremldata.bin", 1_127),
        ("q8/cohere_decoder_cache_external_v4.mlmodelc/metadata.json", 8_703),
        ("q8/cohere_decoder_cache_external_v4.mlmodelc/model.mil", 193_766),
        ("q8/cohere_decoder_cache_external_v4.mlmodelc/weights/weight.bin", 167_981_120),
        ("q8/cohere_encoder.mlmodelc/analytics/coremldata.bin", 243),
        ("q8/cohere_encoder.mlmodelc/coremldata.bin", 540),
        ("q8/cohere_encoder.mlmodelc/metadata.json", 2_869),
        ("q8/cohere_encoder.mlmodelc/model.mil", 1_301_280),
        ("q8/cohere_encoder.mlmodelc/weights/weight.bin", 359_977_728),
        ("q8/cohere_encoder_v3.mlmodelc/analytics/coremldata.bin", 243),
        ("q8/cohere_encoder_v3.mlmodelc/coremldata.bin", 758),
        ("q8/cohere_encoder_v3.mlmodelc/metadata.json", 3_600),
        ("q8/cohere_encoder_v3.mlmodelc/model.mil", 1_276_775),
        ("q8/cohere_encoder_v3.mlmodelc/weights/weight.bin", 359_977_728),
        ("q8/vocab.json", 322_131),
    ]

    private static let cohereLargeFiles: [(path: String, bytes: Int64)] = [
        ("f16/cohere_decoder_cache_external_v3.mlmodelc/analytics/coremldata.bin", 243),
        ("f16/cohere_decoder_cache_external_v3.mlmodelc/coremldata.bin", 1_623),
        ("f16/cohere_decoder_cache_external_v3.mlmodelc/metadata.json", 13_820),
        ("f16/cohere_decoder_cache_external_v3.mlmodelc/model.mil", 384_935),
        ("f16/cohere_decoder_cache_external_v3.mlmodelc/weights/weight.bin", 302_232_128),
        ("f16/cohere_decoder_cache_external_v4.mlmodelc/analytics/coremldata.bin", 243),
        ("f16/cohere_decoder_cache_external_v4.mlmodelc/coremldata.bin", 1_623),
        ("f16/cohere_decoder_cache_external_v4.mlmodelc/metadata.json", 13_796),
        ("f16/cohere_decoder_cache_external_v4.mlmodelc/model.mil", 375_594),
        ("f16/cohere_decoder_cache_external_v4.mlmodelc/weights/weight.bin", 302_232_128),
        ("f16/cohere_encoder.mlmodelc/analytics/coremldata.bin", 243),
        ("f16/cohere_encoder.mlmodelc/coremldata.bin", 540),
        ("f16/cohere_encoder.mlmodelc/metadata.json", 2_813),
        ("f16/cohere_encoder.mlmodelc/model.mil", 2_321_010),
        ("f16/cohere_encoder.mlmodelc/weights/weight.bin", 3_949_896_320),
        ("f16/cohere_encoder_v3.mlmodelc/analytics/coremldata.bin", 243),
        ("f16/cohere_encoder_v3.mlmodelc/coremldata.bin", 758),
        ("f16/cohere_encoder_v3.mlmodelc/metadata.json", 3_548),
        ("f16/cohere_encoder_v3.mlmodelc/model.mil", 2_272_105),
        ("f16/cohere_encoder_v3.mlmodelc/weights/weight.bin", 3_949_896_320),
        ("f16/vocab.json", 322_131),
    ]

    private static func isKeptByCohere(_ path: String, subdirectory: String) -> Bool {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        var prefix = ""
        for component in path.split(separator: "/") {
            prefix = prefix.isEmpty ? String(component) : prefix + "/" + component
            if CohereTranscribeModels.shouldSkipRemotePath(prefix, subdirectory: subdirectory, repoDirectory: root) { return false }
        }
        return true
    }

    @Test func cohereLabelsMatchTheirTrimmedDownloads() {
        let nano = CohereTranscribeModels.nanoModelId
        let large = CohereTranscribeModels.largeModelId
        Self.expectLabel(CohereTranscribeModels.nanoSizeDescription, matches: CohereTranscribeModels.downloadBytes(for: nano), "Cohere Transcribe 2 Nano")
        Self.expectLabel(CohereTranscribeModels.largeSizeDescription, matches: CohereTranscribeModels.downloadBytes(for: large), "Cohere Transcribe 2")
        #expect(CohereTranscribeModels.sizeDescription(for: nano) == CohereTranscribeModels.nanoSizeDescription)
        #expect(CohereTranscribeModels.sizeDescription(for: large) == CohereTranscribeModels.largeSizeDescription)
    }

    @Test func cohereFilterKeepsExactlyTheBytesTheRegistryClaims() {
        for (files, subdirectory, id) in [
            (Self.cohereNanoFiles, "q8", CohereTranscribeModels.nanoModelId),
            (Self.cohereLargeFiles, "f16", CohereTranscribeModels.largeModelId),
        ] {
            let kept = files.filter { Self.isKeptByCohere($0.path, subdirectory: subdirectory) }
            #expect(kept.count == 11, "\(id): kept \(kept.count) files")
            #expect(kept.reduce(Int64(0)) { $0 + $1.bytes } == CohereTranscribeModels.downloadBytes(for: id), "\(id)")
            // Only the `x * x` exports and the vocabulary (FluidAudio #1242).
            #expect(!kept.contains { $0.path.contains("/cohere_encoder.mlmodelc/") }, "\(id): kept the pow encoder")
            #expect(!kept.contains { $0.path.contains("/cohere_decoder_cache_external_v3.mlmodelc/") }, "\(id): kept the pow decoder")
        }
        #expect(CohereTranscribeModels.downloadBytes(for: CohereTranscribeModels.nanoModelId) == 529_766_194)
        #expect(CohereTranscribeModels.downloadBytes(for: CohereTranscribeModels.largeModelId) == 4_255_118_489)
    }

    // MARK: - Nemotron

    @Test func nemotronLabelsMatchTheirDownloads() {
        // `downloadSubdirectory` of FluidInference/Nemotron-3.5-ASR-Streaming-
        // Multilingual-0.6b-CoreML at `<variant>/2240ms`, the only chunk size the app uses.
        Self.expectLabel(NemotronModelManager.Constants.latinSize, matches: 612_042_646, "Nemotron Latin")
        Self.expectLabel(NemotronModelManager.Constants.multilingualSize, matches: 664_846_846, "Nemotron Multilingual")
    }

    // MARK: - Parakeet

    @Test func parakeetLabelsMatchTheirDownloads() {
        Self.expectLabel(ParakeetModelManager.Constants.v2SizeDescription, matches: 464_413_250, "Parakeet v2")
        Self.expectLabel(ParakeetModelManager.Constants.v3SizeDescription, matches: 483_257_242, "Parakeet v3")
    }

    // MARK: - Whisper

    /// The ggml file each model downloads from ggerganov/whisper.cpp.
    private static let whisperFileBytes: [String: Int64] = [
        "ggml-tiny.bin": 77_691_713,
        "ggml-tiny.en.bin": 77_704_715,
        "ggml-base.bin": 147_951_465,
        "ggml-base.en.bin": 147_964_211,
        "ggml-small.bin": 487_601_967,
        "ggml-small.en.bin": 487_614_201,
        "ggml-medium.bin": 1_533_763_059,
        "ggml-medium.en.bin": 1_533_774_781,
        "ggml-large-v2.bin": 3_094_623_691,
        "ggml-large-v3.bin": 3_095_033_483,
        "ggml-large-v3-turbo.bin": 1_624_555_275,
    ]

    @Test func whisperLabelsAndByteCountsMatchTheirFiles() {
        #expect(!WhisperModelManager.allModels.isEmpty)
        for model in WhisperModelManager.allModels {
            guard let bytes = Self.whisperFileBytes[model.filename] else {
                Issue.record("no measured size for \(model.filename)")
                continue
            }
            Self.expectLabel(model.size, matches: bytes, model.filename)
            // `sizeInBytes` feeds the disk-usage total, so it gets the same bound.
            let error = abs(Double(model.sizeInBytes - bytes)) / Double(bytes)
            #expect(error <= Self.tolerance, "\(model.filename): sizeInBytes \(model.sizeInBytes) vs \(bytes)")
        }
    }

    // MARK: - Local API parser

    @Test func localAPIParserReadsATildeLabel() {
        #expect(ModelsEndpoint.parseSizeMB("~665 MB") == 665)
        #expect(ModelsEndpoint.parseSizeMB("474 MB") == 474)
        #expect(ModelsEndpoint.parseSizeMB("Built-in") == nil)
    }
}

/// Runs `shared-conformance/local-model-vectors.json` against the shared Rust core's
/// local model registry (`hw_catalog::local_models`, through the binding) and against
/// the tables this head downloads from. Each vector row is what that platform
/// downloaded before the registry moved into the core, so a wrong URL, size or hash
/// fails here. Rust, Linux (`HyperWhisper.ModelManagement.Tests`) and the Windows
/// SmokeTests replay the same file.
struct LocalModelRegistryVectorTests {

    struct Document: Decodable {
        let platforms: [String: [ModelVector]]
        let lookups: [LookupVector]
    }

    struct ModelVector: Decodable {
        let id: String
        let engine: String
        let layout: String
        let repo: String
        let revision: String
        let totalBytes: UInt64
        let totalBytesExact: Bool
        let files: [FileVector]
        let decision: String
    }

    struct FileVector: Decodable {
        let path: String
        let url: String
        let bytes: UInt64?
        let sha256: String?
    }

    struct LookupVector: Decodable {
        let platform: String
        let query: String
        let expectedId: String?
    }

    private static func load() throws -> Document {
        let url = URL(fileURLWithPath: #filePath)
            .deletingLastPathComponent()
            .deletingLastPathComponent()
            .deletingLastPathComponent()
            .deletingLastPathComponent()
            .appendingPathComponent("shared-conformance/local-model-vectors.json")
        return try JSONDecoder().decode(Document.self, from: Data(contentsOf: url))
    }

    private static func platform(_ name: String) -> HwLocalPlatform? {
        switch name {
        case "macos": return .macos
        case "windows": return .windows
        case "linux": return .linux
        default: return nil
        }
    }

    private static func engineName(_ engine: HwLocalEngine) -> String {
        switch engine {
        case .whisperCpp: return "whisperCpp"
        case .sherpaTransducer: return "sherpaTransducer"
        case .sherpaQwen3: return "sherpaQwen3"
        case .sherpaNemotron: return "sherpaNemotron"
        case .fluidAudio: return "fluidAudio"
        case .llamaGguf: return "llamaGguf"
        }
    }

    private static func layoutName(_ layout: HwLocalLayout) -> String {
        switch layout {
        case .singleFile: return "singleFile"
        case .fixedFiles: return "fixedFiles"
        case .huggingFaceTree: return "huggingFaceTree"
        }
    }

    @Test func everyPlatformDownloadsWhatItDidBefore() throws {
        let document = try Self.load()
        var checked = 0
        for name in ["macos", "windows", "linux"] {
            let expected = try #require(document.platforms[name], "no \(name) list")
            let platform = try #require(Self.platform(name))
            let actual = localModelDownloads(platform: platform)
            #expect(actual.map(\.id) == expected.map(\.id), "\(name): model list")
            for (model, row) in zip(actual, expected) {
                let at = "\(name) \(row.id)"
                #expect(!row.decision.isEmpty, "\(at): no decision note")
                #expect(Self.engineName(model.engine) == row.engine, "\(at): engine")
                #expect(Self.layoutName(model.layout) == row.layout, "\(at): layout")
                #expect(model.repo == row.repo, "\(at): repo")
                #expect(model.revision == row.revision, "\(at): revision")
                #expect(model.totalBytes == row.totalBytes, "\(at): total bytes")
                #expect(model.totalBytesExact == row.totalBytesExact, "\(at): exact")
                #expect(model.files.count == row.files.count, "\(at): file count")
                for (file, vector) in zip(model.files, row.files) {
                    #expect(file.path == vector.path, "\(at): path")
                    #expect(file.url == vector.url, "\(at): url \(vector.path)")
                    #expect(file.exactBytes == vector.bytes, "\(at): bytes \(vector.path)")
                    #expect(file.sha256 == vector.sha256, "\(at): sha256 \(vector.path)")
                }
                checked += 1
            }
        }
        #expect(checked >= 57, "only \(checked) registry rows were checked")
    }

    @Test func lookupsResolveAsExpected() throws {
        let document = try Self.load()
        #expect(document.lookups.count >= 8)
        for lookup in document.lookups {
            let platform = try #require(Self.platform(lookup.platform))
            #expect(
                localModelDownload(platform: platform, id: lookup.query)?.id == lookup.expectedId,
                "\(lookup.platform) \(lookup.query)"
            )
        }
    }

    /// The tables this head downloads from carry exactly the macOS rows.
    @Test @MainActor func macTablesMatchTheMacVectors() throws {
        let rows = try #require(try Self.load().platforms["macos"])
        let byFile: [String: (row: ModelVector, file: FileVector)] = Dictionary(
            uniqueKeysWithValues: rows.compactMap { row -> (String, (row: ModelVector, file: FileVector))? in
                guard let file = row.files.first else { return nil }
                return (file.path, (row: row, file: file))
            }
        )

        let whisperRows = rows.filter { $0.engine == "whisperCpp" }
        #expect(WhisperModelManager.allModels.count == whisperRows.count)
        for model in WhisperModelManager.allModels {
            guard let entry = byFile[model.filename] else {
                Issue.record("\(model.name): \(model.filename) is not a macOS registry file")
                continue
            }
            let row = entry.row
            let file = entry.file
            #expect(row.engine == "whisperCpp", "\(model.name)")
            #expect(model.sizeInBytes == Int64(file.bytes ?? 0), "\(model.name): exact size")
            #expect(model.downloadURL == file.url, "\(model.name): URL")
            #expect(model.sha256 == file.sha256 && model.sha256 != nil, "\(model.name): sha256")
        }

        let gguf = Set(rows.filter { $0.engine == "llamaGguf" }.map(\.id))
        #expect(LocalModelManager.catalogModelIds == gguf, "the GGUF catalog is not the registry's")
        for row in rows where row.engine == "llamaGguf" {
            // macOS pins each GGUF to the commit its hash was taken at.
            #expect(row.revision.count == 40 && row.files.first?.sha256 != nil, "\(row.id): pin and hash")
        }

        let qwen = try #require(rows.first { $0.id == Qwen3AsrModelManager.Constants.modelId })
        #expect(qwen.engine == "fluidAudio")
        #expect(Qwen3AsrModelManager.Constants.downloadBytes == Int64(qwen.totalBytes))

        // Cohere Transcribe 2: FluidAudio's CoreML exports, sized by the trimmed download.
        for (id, repo) in [
            (CohereTranscribeModels.nanoModelId, "FluidInference/cohere-transcribe-2.0-nano-coreml"),
            (CohereTranscribeModels.largeModelId, "FluidInference/cohere-transcribe-2.0-coreml"),
        ] {
            let row = try #require(rows.first { $0.id == id }, "\(id) is not a macOS registry row")
            #expect(row.engine == "fluidAudio", "\(id)")
            #expect(row.layout == "huggingFaceTree", "\(id)")
            #expect(row.repo == repo, "\(id)")
            #expect(row.files.isEmpty, "\(id)")
            #expect(CohereTranscribeModels.downloadBytes(for: id) == Int64(row.totalBytes), "\(id)")
        }
    }
}
