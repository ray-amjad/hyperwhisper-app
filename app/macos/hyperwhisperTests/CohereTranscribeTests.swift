//
//  CohereTranscribeTests.swift
//  hyperwhisperTests
//
//  Cohere Transcribe 2 (Nano and 2B) on macOS, through FluidAudio's CoreML
//  exports. Pins the ids, the language rule, the trimmed download, the
//  routing helpers and the Local API mapping (Cohere is a model of the
//  `parakeet` engine there, as on Windows and Linux).
//

import Foundation
import Testing
import FluidAudio
@testable import HyperWhisper

@MainActor
struct CohereTranscribeTests {

    private static let nano = CohereTranscribeModels.nanoModelId
    private static let large = CohereTranscribeModels.largeModelId

    // MARK: - Ids

    @Test func theIdsAreTheSharedRegistryIds() {
        // The literals, so a rename cannot quietly rewrite what `Mode.model`
        // already holds on disk; Windows and Linux store the same ids.
        #expect(Self.nano == "cohere-transcribe-2.0-nano")
        #expect(Self.large == "cohere-transcribe-2.0")
        #expect(CohereTranscribeModels.allModelIds == [Self.nano, Self.large])
    }

    @Test func lookupsAreExactNeverByPrefix() {
        #expect(CohereTranscribeModels.canonicalModelId(for: Self.nano) == Self.nano)
        #expect(CohereTranscribeModels.canonicalModelId(for: Self.large) == Self.large)
        #expect(CohereTranscribeModels.canonicalModelId(for: "  COHERE-TRANSCRIBE-2.0-NANO ") == Self.nano)
        #expect(CohereTranscribeModels.canonicalModelId(for: "cohere-transcribe-2.0-nan") == nil)
        #expect(CohereTranscribeModels.canonicalModelId(for: "cohere-transcribe-2") == nil)
        #expect(CohereTranscribeModels.canonicalModelId(for: "parakeet-tdt-0.6b-v3") == nil)
        #expect(CohereTranscribeModels.checkpoint(for: Self.nano) == .transcribe2Nano)
        #expect(CohereTranscribeModels.checkpoint(for: Self.large) == .transcribe2)
    }

    @Test func eachIdDownloadsItsOwnFluidAudioRepo() {
        #expect(CohereAsrConfig.Model.transcribe2Nano.repo == .cohereTranscribe2NanoCoreml)
        #expect(CohereAsrConfig.Model.transcribe2.repo == .cohereTranscribe2Coreml)
        let nanoDir = CohereTranscribeModels.modelDirectory(for: Self.nano)
        let largeDir = CohereTranscribeModels.modelDirectory(for: Self.large)
        #expect(nanoDir?.lastPathComponent == "q8")
        #expect(largeDir?.lastPathComponent == "f16")
        #expect(nanoDir != largeDir)
    }

    @Test func noOtherEngineClaimsACohereId() {
        for id in CohereTranscribeModels.allModelIds {
            #expect(mapModelIdToWhisperModel(id) == nil, "\(id) maps to Whisper")
            #expect(ParakeetModelManager.Constants.canonicalModelId(for: id) == nil)
            #expect(NemotronModelManager.Constants.canonicalModelId(for: id) == nil)
            #expect(FileTranscriptionFlow.localEngineName(forModelId: id) == CohereTranscribeProvider.engineName)
        }
    }

    // MARK: - Language

    @Test func automaticAndUnsupportedLanguagesLetTheModelDetect() {
        // The 2.0 checkpoints detect the language (`<|unklang|>`), so nil is
        // passed rather than an English fallback.
        #expect(CohereAsrConfig.Model.transcribe2Nano.detectsLanguage)
        #expect(CohereAsrConfig.Model.transcribe2.detectsLanguage)
        for value in [nil, "", "  ", "auto", "AUTO", "ru", "uk", "cantonese", "yue", "klingon"] as [String?] {
            #expect(CohereTranscribeLanguage.language(for: value) == nil, "\(value ?? "nil")")
        }
    }

    @Test func supportedLanguagesMapToTheirCohereLanguage() {
        for (code, _) in CohereTranscribeModels.supportedLanguages {
            #expect(CohereTranscribeLanguage.language(for: code)?.rawValue == code, "\(code)")
        }
        #expect(CohereTranscribeLanguage.language(for: "pt-BR") == .portuguese)
        #expect(CohereTranscribeLanguage.language(for: "zh-Hant") == .chinese)
        #expect(CohereTranscribeLanguage.language(for: "zh_TW") == .chinese)
        #expect(CohereTranscribeLanguage.language(for: "EN-us") == .english)
        #expect(CohereTranscribeLanguage.language(for: "Japanese") == .japanese)
        #expect(CohereTranscribeLanguage.language(for: "portuguese (brazil)") == .portuguese)
    }

    @Test func theLanguageListIsFluidAudios() {
        let fluid = Set(CohereAsrConfig.Language.allCases.map(\.rawValue))
        #expect(Set(CohereTranscribeModels.supportedLanguages.keys) == fluid)
        #expect(fluid.count == 14)
    }

    @Test func thePickerOffersAutomaticAndTheFourteenLanguages() {
        for id in CohereTranscribeModels.allModelIds {
            let codes = LanguageSelectionView.allowedLanguageInfos(
                provider: .local, model: id, cloudProviderId: nil, cloudModelId: nil
            ).map(\.code)
            #expect(codes.first == LanguageData.automaticCode)
            #expect(Set(codes.dropFirst()) == Set(CohereTranscribeModels.supportedLanguages.keys))
            #expect(!isEnglishOnlyModel(provider: .local, model: id))
        }
    }

    // MARK: - Files

    @Test func theFilterKeepsOnlyTheFilesThePipelineLoads() {
        let skip = { (path: String) in CohereTranscribeModels.shouldSkipRemotePath(path, subdirectory: "q8") }
        #expect(!skip("q8/cohere_encoder_v3.mlmodelc"))
        #expect(!skip("q8/cohere_encoder_v3.mlmodelc/weights/weight.bin"))
        #expect(!skip("q8/cohere_decoder_cache_external_v4.mlmodelc"))
        #expect(!skip("q8/vocab.json"))
        // The `pow` exports (FluidAudio #1242), the timestamp heads and sources.
        #expect(skip("q8/cohere_encoder.mlmodelc"))
        #expect(skip("q8/cohere_encoder_v2.mlmodelc"))
        #expect(skip("q8/cohere_decoder_cache_external_v3.mlmodelc"))
        #expect(skip("q8/cohere_encoder_v3.mlpackage"))
        #expect(skip("q8/cohere_alignment_head.mlmodelc"))
        #expect(skip("q8/alignment_tokenizer.json"))
        #expect(skip("f16"))
        #expect(skip("f16/vocab.json"))
        #expect(skip("README.md"))
    }

    @Test func installedFilesCarryTheNamesFluidAudio0186Opens() {
        #expect(CohereTranscribeModels.localEncoderBundle == "cohere_encoder.mlmodelc")
        #expect(CohereTranscribeModels.localDecoderBundle == "cohere_decoder_cache_external_v3.mlmodelc")
        #expect(CohereTranscribeModels.localDecoderBundle == CoherePipeline.DecoderVariant.v3.compiledFileName)
        #expect(ModelNames.CohereTranscribe.requiredModels == [
            CohereTranscribeModels.localEncoderBundle,
            CohereTranscribeModels.localDecoderBundle,
            CohereTranscribeModels.vocabularyFile,
        ])
    }

    @Test func aDownloadIsInstalledOnlyOnceBothBundlesAreRenamed() throws {
        let fm = FileManager.default
        let dir = fm.temporaryDirectory.appendingPathComponent("cohere-\(UUID().uuidString)", isDirectory: true)
        defer { try? fm.removeItem(at: dir) }
        func makeBundle(_ name: String) throws {
            let bundle = dir.appendingPathComponent(name, isDirectory: true)
            try fm.createDirectory(at: bundle.appendingPathComponent("weights"), withIntermediateDirectories: true)
            for file in ["coremldata.bin", "model.mil", "weights/weight.bin"] {
                try Data([1]).write(to: bundle.appendingPathComponent(file))
            }
        }
        try makeBundle(CohereTranscribeModels.remoteEncoderBundle)
        try makeBundle(CohereTranscribeModels.remoteDecoderBundle)
        try Data("{}".utf8).write(to: dir.appendingPathComponent(CohereTranscribeModels.vocabularyFile))
        #expect(!CohereTranscribeModels.modelsExist(at: dir), "not installed before the rename")

        try CohereTranscribeModels.installDownloadedBundles(in: dir)
        #expect(CohereTranscribeModels.modelsExist(at: dir))
        #expect(!fm.fileExists(atPath: dir.appendingPathComponent(CohereTranscribeModels.remoteEncoderBundle).path))

        // A re-download replaces the installed copy.
        try makeBundle(CohereTranscribeModels.remoteEncoderBundle)
        try CohereTranscribeModels.installDownloadedBundles(in: dir)
        #expect(CohereTranscribeModels.modelsExist(at: dir))

        // A missing weight file is not an install.
        try fm.removeItem(at: dir.appendingPathComponent(CohereTranscribeModels.localDecoderBundle)
            .appendingPathComponent("weights/weight.bin"))
        #expect(!CohereTranscribeModels.modelsExist(at: dir))
    }

    // MARK: - Pipeline and catalog

    @Test func aFinishedDownloadPreparesACohereModeThatIsNotReady() {
        for id in CohereTranscribeModels.allModelIds {
            #expect(TranscriptionPipeline.installChangeNeedsPrepare(modelId: id, readyState: .unavailable(name: "x")))
            #expect(TranscriptionPipeline.installChangeNeedsPrepare(modelId: id.uppercased(), readyState: .none))
            #expect(!TranscriptionPipeline.installChangeNeedsPrepare(modelId: id, readyState: .ready(name: "x")))
        }
    }

    @Test func theLibraryRowsDrawCoheresLogo() {
        #expect(LibraryProviderKey.cohere.displayName == "Cohere")
        #expect(LibraryProviderKey.cohere.brandAssetName == "providerCohere")
        #expect(LibraryProviderKey.cohere.brandAssetIsMulticolor)
        #expect(CohereTranscribeModels.displayName(for: Self.nano) == "Transcribe 2 Nano")
        #expect(CohereTranscribeModels.displayName(for: Self.large) == "Transcribe 2")
        #expect(CohereTranscribeModels.providerName == "Cohere")
    }

    // MARK: - Local API

    @Test func theLocalAPIServesCohereAsAParakeetModel() throws {
        let persistence = PersistenceController(inMemory: true)
        for id in CohereTranscribeModels.allModelIds {
            let mode = Mode(context: persistence.container.viewContext)
            TranscribeEndpoint.applyEngineModel(to: mode, engine: "parakeet", model: id.uppercased())
            #expect(mode.model == id)
            #expect(TranscribeEndpoint.engineLabel(forMode: mode) == "parakeet")
            try TranscribeEndpoint.validateMixedPathEngineModel(engine: "parakeet", model: id)
        }
        // The Parakeet defaults are unchanged.
        let mode = Mode(context: persistence.container.viewContext)
        TranscribeEndpoint.applyEngineModel(to: mode, engine: "parakeet", model: nil)
        #expect(mode.model == ParakeetModelManager.Constants.v3ModelId)
        #expect(throws: (any Error).self) {
            try TranscribeEndpoint.validateMixedPathEngineModel(engine: "parakeet", model: "cohere-transcribe-2.0-nan")
        }
    }
}
