import Foundation
import Combine
import AppKit
import os
import FluidAudio

// COHERE TRANSCRIBE 2 ON macOS:
// Both checkpoints run through FluidAudio's `CoherePipeline` on the CoreML
// exports FluidInference publishes: the Nano from
// `FluidInference/cohere-transcribe-2.0-nano-coreml/q8` (INT8 encoder, FP16
// decoder) and the 2B from `FluidInference/cohere-transcribe-2.0-coreml/f16`
// (FP16 only; INT8 destroys its output). Windows and Linux run the sherpa-onnx
// export of the same models through the daemon; the shared local model
// registry (`shared-models/local-models.json`) keeps the macOS repo and size in
// each row's macOS override.

/// The two Cohere Transcribe 2 checkpoints macOS offers, and where their files
/// live. Not actor-isolated: the router, the Local API and the provider read it
/// from any context.
enum CohereTranscribeModels {

    static let nanoModelId = "cohere-transcribe-2.0-nano"
    static let largeModelId = "cohere-transcribe-2.0"

    /// Library order: the Nano first.
    static let allModelIds: [String] = [nanoModelId, largeModelId]

    /// The company, shown in the Model Library's provider column and prefixed
    /// on mode cards ("Cohere Transcribe 2 Nano"). The model names below follow
    /// the shared catalog style rule: no company prefix, no ".0".
    static let providerName = "Cohere"
    static let nanoDisplayName = "Transcribe 2 Nano"
    static let largeDisplayName = "Transcribe 2"

    // Each label matches its registry `totalBytes` (`ModelSizeLabelTests`):
    // the Nano's q8 encoder + decoder + vocab.json is 529,766,194 bytes, the
    // 2B's f16 set 4,255,118,489 bytes (Hugging Face API, 2026-12-11).
    static let nanoSizeDescription = "530 MB"
    static let largeSizeDescription = "4.3 GB"

    /// The 14 languages both checkpoints transcribe
    /// (`CohereAsrConfig.Language`), code -> English name.
    static let supportedLanguages: [String: String] = [
        "en": "English", "fr": "French", "de": "German", "es": "Spanish",
        "it": "Italian", "pt": "Portuguese", "nl": "Dutch", "pl": "Polish",
        "el": "Greek", "ar": "Arabic", "ja": "Japanese", "zh": "Chinese",
        "vi": "Vietnamese", "ko": "Korean"
    ]

    /// The exact id for `modelId` (trimmed, case-insensitive), or nil for
    /// anything else. Exact on purpose: the Nano id starts with the 2B id, so
    /// a prefix test would route one to the other.
    static func canonicalModelId(for modelId: String) -> String? {
        let normalized = modelId.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        return allModelIds.first { $0 == normalized }
    }

    static func isCohereModel(_ modelId: String) -> Bool {
        canonicalModelId(for: modelId) != nil
    }

    /// FluidAudio's checkpoint for `modelId`: it picks the decoder prompt and
    /// checks the loaded decoder's layer and KV-head counts.
    static func checkpoint(for modelId: String) -> CohereAsrConfig.Model? {
        switch canonicalModelId(for: modelId) {
        case nanoModelId?: return .transcribe2Nano
        case largeModelId?: return .transcribe2
        default: return nil
        }
    }

    static func displayName(for modelId: String) -> String? {
        switch canonicalModelId(for: modelId) {
        case nanoModelId?: return nanoDisplayName
        case largeModelId?: return largeDisplayName
        default: return nil
        }
    }

    static func sizeDescription(for modelId: String) -> String? {
        switch canonicalModelId(for: modelId) {
        case nanoModelId?: return nanoSizeDescription
        case largeModelId?: return largeSizeDescription
        default: return nil
        }
    }

    /// Bytes the trimmed download fetches: the registry's macOS override for
    /// this id. 0 when the registry does not list it on macOS.
    static func downloadBytes(for modelId: String) -> Int64 {
        guard let id = canonicalModelId(for: modelId) else { return 0 }
        return localModelDownload(platform: .macos, id: id).map { Int64($0.totalBytes) } ?? 0
    }

    // MARK: - Files

    // WHICH FILES, AND UNDER WHICH NAMES (FluidAudio 0.18.6):
    // `CoherePipeline.loadModels` in 0.18.6 opens `cohere_encoder.mlmodelc` and
    // `cohere_decoder_cache_external_v3.mlmodelc`. In the 2.0 repos those two
    // square the RMSNorm input with Core ML's fp16 `pow`, which returns 1.0 for
    // small inputs on some Neural Engines (M2 Pro, macOS 15.6): there the model
    // decodes "I'm sorry. I'm sorry..." or runs of punctuation (FluidAudio
    // #1242). Both repos also ship `cohere_encoder_v3` and
    // `cohere_decoder_cache_external_v4`, the same graphs and weights with
    // `x * x` instead of `pow`, and the same inputs and outputs (the encoder
    // adds two alignment outputs the pipeline ignores; it reads
    // `hidden_states` by name). FluidAudio after 0.18.6 loads those by default
    // (#1243, not in a tag yet). So the app downloads the `x * x` pair and
    // stores it under the names 0.18.6 opens. Once a FluidAudio release loads
    // the v3/v4 files itself, download them under their own names instead.
    static let remoteEncoderBundle = "cohere_encoder_v3.mlmodelc"
    static let remoteDecoderBundle = "cohere_decoder_cache_external_v4.mlmodelc"
    static let localEncoderBundle = ModelNames.CohereTranscribe.encoderCompiledFile
    static let localDecoderBundle = ModelNames.CohereTranscribe.decoderCacheExternalV3CompiledFile
    static let vocabularyFile = ModelNames.CohereTranscribe.vocab

    /// The entries directly under the precision folder the app fetches. The
    /// folder also holds the `pow` exports, the alignment heads and an
    /// `.mlpackage` source beside every `.mlmodelc` (2.9 GB for the Nano, 25 GB
    /// for the 2B in all); the pipeline reads none of them.
    static let requiredRemoteEntries: Set<String> = [
        remoteEncoderBundle,
        remoteDecoderBundle,
        vocabularyFile,
    ]

    /// Skip predicate for `ModelHub.download(_:subdirectory:to:...)`, which
    /// asks it about every remote path, directories included (`true` on a
    /// directory skips its whole subtree).
    static func shouldSkipRemotePath(_ path: String, subdirectory: String, repoDirectory: URL) -> Bool {
        guard ModelDownloadPath.destination(for: path, under: repoDirectory, subdirectory: subdirectory) != nil else {
            return true
        }
        let components = path.split(separator: "/")
        guard components.count >= 2 else { return false }
        return !requiredRemoteEntries.contains(String(components[1]))
    }

    /// `~/Library/Application Support/FluidAudio/Models/<repo folder>/<q8|f16>`,
    /// where FluidAudio keeps every repo it downloads.
    static func modelDirectory(for modelId: String) -> URL? {
        guard let checkpoint = checkpoint(for: modelId) else { return nil }
        return MLModelConfigurationUtils.defaultModelsDirectory(for: checkpoint.repo)
    }

    /// The files of one compiled bundle the loader needs.
    private static let bundleFiles = ["coremldata.bin", "model.mil", "weights/weight.bin"]

    /// True when `directory` holds both bundles under the names the loader
    /// opens, each with its program and weights, and the vocabulary. A bundle
    /// is renamed into place only after every file of the download landed, so
    /// a cancelled or failed download never reads as installed.
    static func modelsExist(at directory: URL) -> Bool {
        let fm = FileManager.default
        for bundle in [localEncoderBundle, localDecoderBundle] {
            let bundleURL = directory.appendingPathComponent(bundle, isDirectory: true)
            for file in bundleFiles where !fm.fileExists(atPath: bundleURL.appendingPathComponent(file).path) {
                return false
            }
        }
        return fm.fileExists(atPath: directory.appendingPathComponent(vocabularyFile).path)
    }

    static func isModelInstalled(_ modelId: String) -> Bool {
        guard let directory = modelDirectory(for: modelId) else { return false }
        return modelsExist(at: directory)
    }

    /// Move the freshly downloaded `x * x` bundles to the names the loader
    /// opens, replacing an older copy. A no-op when a bundle is already in
    /// place and no new download sits beside it.
    static func installDownloadedBundles(in directory: URL) throws {
        let fm = FileManager.default
        for (remote, local) in [(remoteEncoderBundle, localEncoderBundle), (remoteDecoderBundle, localDecoderBundle)] {
            let source = directory.appendingPathComponent(remote, isDirectory: true)
            guard fm.fileExists(atPath: source.path) else { continue }
            let destination = directory.appendingPathComponent(local, isDirectory: true)
            if fm.fileExists(atPath: destination.path) {
                try fm.removeItem(at: destination)
            }
            try fm.moveItem(at: source, to: destination)
        }
    }
}

// COHERE TRANSCRIBE MODEL MANAGER:
// Download, cancel, delete and installed state for the two checkpoints. Each
// downloads independently, keyed by model id, like Parakeet V2 and V3.
@MainActor
final class CohereTranscribeModelManager: ObservableObject {

    /// The model ids that are installed, refreshed from disk.
    @Published private(set) var downloadedModelIds: Set<String> = []
    @Published var errorMessage: String?

    /// Retained download `Task`s, progress and cancel, keyed by model id.
    let downloads = DownloadController<String>()

    /// Called when a model is deleted, so `CohereTranscribeProvider` drops the
    /// models it loaded from that directory. Set from
    /// `TranscriptionPipeline.setCohereModelManager(_:)`.
    var onModelInvalidated: ((String) async -> Void)?

    private var observation: NSObjectProtocol?
    private let logger = Logger(subsystem: "com.hyperwhisper.app", category: "CohereTranscribeModelManager")

    init() {
        refreshState()

        observation = NotificationCenter.default.addObserver(
            forName: NSApplication.didBecomeActiveNotification,
            object: nil,
            queue: .main
        ) { [weak self] _ in
            Task { @MainActor in
                self?.refreshState()
            }
        }
    }

    deinit {
        if let observation {
            NotificationCenter.default.removeObserver(observation)
        }
    }

    func isDownloaded(_ modelId: String) -> Bool {
        guard let id = CohereTranscribeModels.canonicalModelId(for: modelId) else { return false }
        return downloadedModelIds.contains(id)
    }

    func isDownloading(_ modelId: String) -> Bool {
        guard let id = CohereTranscribeModels.canonicalModelId(for: modelId) else { return false }
        return downloads.isDownloading(id)
    }

    func downloadProgress(_ modelId: String) -> Double? {
        guard let id = CohereTranscribeModels.canonicalModelId(for: modelId) else { return nil }
        return downloads.progress[id]
    }

    func refreshState() {
        let installed = Set(CohereTranscribeModels.allModelIds.filter(CohereTranscribeModels.isModelInstalled))
        // Publish only on a change, so a per-transcription refresh does not
        // re-render every observer.
        if installed != downloadedModelIds {
            downloadedModelIds = installed
        }
    }

    func startDownload(_ modelId: String) {
        guard let id = CohereTranscribeModels.canonicalModelId(for: modelId) else { return }
        downloads.start(id) { [weak self] controller in
            await self?.runDownload(id, controller: controller)
        }
    }

    func cancelDownload(_ modelId: String) {
        guard let id = CohereTranscribeModels.canonicalModelId(for: modelId) else { return }
        logger.info("Cancelling Cohere Transcribe download \(id, privacy: .public)")
        downloads.cancel(id)
    }

    private func runDownload(_ modelId: String, controller: DownloadController<String>) async {
        guard let checkpoint = CohereTranscribeModels.checkpoint(for: modelId),
              let modelDirectory = CohereTranscribeModels.modelDirectory(for: modelId) else { return }
        errorMessage = nil
        // `<repo folder>/<q8|f16>`: FluidAudio writes each remote path under
        // the repo folder, so the precision folder is the subdirectory.
        let subdirectory = modelDirectory.lastPathComponent
        let repoDirectory = modelDirectory.deletingLastPathComponent()
        logger.info("Starting Cohere Transcribe download \(modelId, privacy: .public) (\(subdirectory, privacy: .public))")

        do {
            try await ModelHub.download(
                checkpoint.repo,
                subdirectory: subdirectory,
                to: repoDirectory,
                progressHandler: { progress in
                    Task { @MainActor in
                        // A subdirectory download has no compile phase: 0 to 1
                        // by bytes over the kept files.
                        controller.report(modelId, fraction: progress.fractionCompleted)
                    }
                },
                shouldSkip: { path in
                    CohereTranscribeModels.shouldSkipRemotePath(path, subdirectory: subdirectory, repoDirectory: repoDirectory)
                }
            )
            try Task.checkCancellation()
            try CohereTranscribeModels.installDownloadedBundles(in: modelDirectory)
            guard CohereTranscribeModels.modelsExist(at: modelDirectory) else {
                throw CohereAsrError.modelNotFound(subdirectory)
            }
            logger.info("Cohere Transcribe \(modelId, privacy: .public) downloaded")
            // A re-download replaces the files under a model already loaded.
            if let hook = onModelInvalidated {
                await hook(modelId)
            }
        } catch is CancellationError {
            logger.info("Cohere Transcribe download cancelled")
        } catch let urlError as URLError where urlError.code == .cancelled {
            logger.info("Cohere Transcribe download cancelled")
        } catch {
            let nsError = error as NSError
            logger.error("Failed to download Cohere Transcribe \(modelId, privacy: .public); errorDomain=\(nsError.domain, privacy: .public) errorCode=\(nsError.code, privacy: .public)")
            errorMessage = error.localizedDescription
        }

        refreshState()
    }

    func deleteModel(_ modelId: String) {
        guard let id = CohereTranscribeModels.canonicalModelId(for: modelId),
              let directory = CohereTranscribeModels.modelDirectory(for: id) else { return }
        do {
            if FileManager.default.fileExists(atPath: directory.path) {
                try FileManager.default.removeItem(at: directory)
                logger.info("Removed Cohere Transcribe \(id, privacy: .public)")
            }
        } catch {
            let nsError = error as NSError
            logger.error("Failed to delete Cohere Transcribe \(id, privacy: .public); errorDomain=\(nsError.domain, privacy: .public) errorCode=\(nsError.code, privacy: .public)")
            errorMessage = error.localizedDescription
        }
        refreshState()
        // Drop the loaded models so the next transcription re-reads from disk.
        if let hook = onModelInvalidated {
            Task { await hook(id) }
        }
    }
}
