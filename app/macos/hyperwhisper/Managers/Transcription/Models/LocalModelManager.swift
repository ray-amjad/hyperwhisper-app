//
//  LocalModelManager.swift
//  hyperwhisper
//
//  Manages on-device language model downloads stored in Application Support.
//  Handles progress tracking, checksum verification, and deletion for local post-processing models.
//

import Foundation
import AppKit
import Combine
import CoreData
import Darwin
import os

/// Represents a downloadable local model definition combined with runtime state.
struct LocalModel: Identifiable, Equatable {
    let id: String
    let displayName: String
    let filename: String
    let sizeDescription: String
    let sizeInBytes: Int64
    let sha256: String
    let notes: String
    let downloadURL: URL
    let isRecommended: Bool
    var localURL: URL?

    var isDownloaded: Bool {
        localURL != nil
    }
}

/// Tracks checksum verification status for a downloaded model.
enum LocalModelChecksumState: Equatable {
    case pending
    case verifying
    case valid
    case invalid(expected: String, actual: String)

    var isInvalid: Bool {
        if case .invalid = self { return true }
        return false
    }
}

/// Bind a digest to one installation, including replacements with the same size and date.
private struct ModelFileStamp: Codable, Equatable {
    let size: Int64
    let modified: Date
    let inode: UInt64

    init?(_ url: URL) {
        guard let attributes = try? FileManager.default.attributesOfItem(atPath: url.path),
              attributes[.type] as? FileAttributeType == .typeRegular,
              let size = attributes[.size] as? NSNumber,
              let modified = attributes[.modificationDate] as? Date,
              let inode = attributes[.systemFileNumber] as? NSNumber else { return nil }
        self.size = size.int64Value
        self.modified = modified
        self.inode = inode.uint64Value
    }
}

private struct InstalledChecksum: Codable {
    let stamp: ModelFileStamp
    let digest: String
}

/// Central manager for local LLM downloads. Handles progress, checksum verification, and deletion.
@MainActor
class LocalModelManager: NSObject, ObservableObject {
    // MARK: Published State
    @Published private(set) var availableModels: [LocalModel] = []
    @Published private(set) var downloadedModels: [LocalModel] = []
    @Published private(set) var downloadProgress: [String: Double] = [:]
    @Published private(set) var downloadingModels: Set<String> = []
    @Published private(set) var checksumStates: [String: LocalModelChecksumState] = [:]
    private var lastLoggedProgress: [String: Int] = [:]
    @Published private(set) var errorMessage: String?

    // MARK: Internal
    private let logger = Logger(subsystem: "com.hyperwhisper.app", category: "LocalModelManager")

    private lazy var session: URLSession = {
        let configuration = URLSessionConfiguration.default
        configuration.waitsForConnectivity = true
        configuration.timeoutIntervalForRequest = 60 * 60
        configuration.timeoutIntervalForResource = 60 * 60 * 12
        return URLSession(configuration: configuration, delegate: self, delegateQueue: nil)
    }()

    private var downloadTasks: [String: URLSessionDataTask] = [:]
    private var taskModelIds: [Int: String] = [:]

    /// Suffix of an in-flight download's file in `modelsDirectory` (issue #1723, the
    /// GGUF side of #1445).
    ///
    /// Downloads stream into `<filename>.<uuid>.llmpartial` in our own models directory
    /// instead of URLSession's `CFNetworkDownload_*.tmp` in the shared `$TMPDIR`, which
    /// a plain cancel and a quit both left behind with nothing naming it (measured on
    /// macOS 26.6, 2026-10-13). A file in our own directory with our own suffix is
    /// provably ours: cancel and failure delete it, a quit deletes it, and the launch
    /// sweep deletes what a kill left. Not `.partial`: Whisper's launch sweep removes
    /// that suffix in this same directory, and may run while a GGUF download is live.
    nonisolated static let partialFileSuffix = ".llmpartial"

    /// In-flight download files by task identifier.
    private let partialFiles = ModelDownloadPartialFiles()

    /// Sweep once per process, before any download can start, so a second manager
    /// instance can never delete a file the first is writing.
    private static let sweepLeftoverPartialsOnce: Void = {
        _ = PartialDownloadCleanup.removeFiles(withSuffix: partialFileSuffix, in: modelsDirectory)
    }()

    private var terminateObservation: NSObjectProtocol?

    // MARK: Paths
    // `nonisolated` so the non-MainActor mode-repair pass can resolve model file
    // paths to check which weights are present on disk.
    nonisolated static let modelsDirectory: URL = {
        let support = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask).first!
        return support
            .appendingPathComponent("hyperwhisper", isDirectory: true)
            .appendingPathComponent("models", isDirectory: true)
    }()

    // MARK: Catalog
    private struct CatalogItem {
        let id: String
        let displayName: String
        let filename: String
        let sizeDescription: String
        let sizeInBytes: Int64
        let sha256: String
        let notes: String
        let downloadURL: URL
        let isRecommended: Bool
    }

    /// The file name, download size, pinned download URL and SHA-256 of each row come
    /// from the shared local model registry (`shared-models/local-models.json`, via
    /// `localModelDownload`). macOS downloads each GGUF from the commit its hash was
    /// taken at (mutable `main` would break verification); that pin is the registry's
    /// macOS override. The name, size label and notes are this head's.
    private static let catalog: [CatalogItem] = [
        registryItem(
            id: "gemma-4-E2B-it-Q4_K_M.gguf",
            displayName: "Gemma 4 E2B (Recommended)",
            sizeDescription: "3.1 GB",
            notes: "April 2026. Google. Fast and accurate, great all-rounder.",
            isRecommended: true
        ),
        registryItem(
            id: "gemma-4-E4B-it-Q4_K_M.gguf",
            displayName: "Gemma 4 E4B",
            sizeDescription: "5 GB",
            notes: "April 2026. Google. Higher quality with more detail.",
            isRecommended: false
        ),
        registryItem(
            id: "gemma-4-12b-it-Q4_K_M.gguf",
            displayName: "Gemma 4 12B",
            sizeDescription: "7.1 GB",
            notes: "June 2026. Google. Mid-size dense model, balances quality and speed on 16 GB Macs.",
            isRecommended: false
        ),
        registryItem(
            id: "gemma-4-26B-A4B-it-UD-Q4_K_M.gguf",
            displayName: "Gemma 4 26B MoE",
            sizeDescription: "16.9 GB",
            notes: "April 2026. Google. 26B Mixture-of-Experts with 4B active parameters.",
            isRecommended: false
        ),
        registryItem(
            id: "gemma-4-31B-it-Q4_K_M.gguf",
            displayName: "Gemma 4 31B Dense",
            sizeDescription: "18.3 GB",
            notes: "April 2026. Google. Highest quality, requires 18+ GB RAM.",
            isRecommended: false
        )
    ].compactMap { $0 }

    /// A catalog row with its download data from the shared registry. Nil only if the
    /// registry lost the model or its macOS hash, which `LocalModelRegistryVectorTests`
    /// fails on first.
    nonisolated private static func registryItem(
        id: String,
        displayName: String,
        sizeDescription: String,
        notes: String,
        isRecommended: Bool
    ) -> CatalogItem? {
        guard let download = localModelDownload(platform: .macos, id: id),
              let file = download.files.first,
              let sha256 = file.sha256,
              let downloadURL = URL(string: file.url) else { return nil }
        return CatalogItem(
            id: id,
            displayName: displayName,
            filename: file.path,
            sizeDescription: sizeDescription,
            sizeInBytes: Int64(download.totalBytes),
            sha256: sha256,
            notes: notes,
            downloadURL: downloadURL,
            isRecommended: isRecommended
        )
    }

    /// Ids of every model the app knows how to download. `nonisolated` so the
    /// non-MainActor mode-repair pass in `PersistenceController` can tell a
    /// genuinely dangling model reference (turn post-processing off) apart from a
    /// known model that simply isn't downloaded yet (offer to download it).
    nonisolated static let catalogModelIds: Set<String> = Set(catalog.map { $0.id })

    // MARK: Initialization
    private let directory: URL
    private let defaults: UserDefaults
    private let modes: () throws -> [Mode]
    weak var llamaServerController: LlamaServerController?
    private var checkedFiles: [String: InstalledChecksum]
    private let checksum: @Sendable (URL) throws -> String
    private(set) var installedChecks: [String: Task<Void, Never>] = [:]

    override convenience init() {
        self.init(directory: LocalModelManager.modelsDirectory, modes: {
            try PersistenceController.shared.container.viewContext.fetch(Mode.fetchRequest())
                + LocalAPITransientMode.inFlightModes
        })
    }

    init(
        directory: URL,
        defaults: UserDefaults = .standard,
        modes: @escaping () throws -> [Mode] = { [] },
        checksum: @escaping @Sendable (URL) throws -> String = { try ChecksumVerifier.sha256(of: $0) }
    ) {
        self.directory = directory
        self.defaults = defaults
        self.modes = modes
        self.checkedFiles = defaults.data(forKey: "localModel.checksums." + directory.path).flatMap {
            try? PropertyListDecoder().decode([String: InstalledChecksum].self, from: $0)
        } ?? [:]
        self.checksum = checksum
        super.init()
        createModelsDirectoryIfNeeded()
        // A kill mid-download leaves a partial file; nothing resumes it (Ray,
        // 2026-10-09: clean up, no resume), so remove it now.
        if directory == Self.modelsDirectory { _ = Self.sweepLeftoverPartialsOnce }
        refreshCatalog()

        // A quit mid-download: the transfer dies with the process, so drop its file now
        // rather than leave gigabytes on disk until the next launch.
        let partialFiles = partialFiles
        terminateObservation = NotificationCenter.default.addObserver(
            forName: NSApplication.willTerminateNotification,
            object: nil,
            queue: .main
        ) { _ in
            partialFiles.removeAllFromDisk()
        }
    }

    deinit {
        if let terminateObservation {
            NotificationCenter.default.removeObserver(terminateObservation)
        }
    }

    // MARK: Public API

    /// Refresh available and downloaded model lists by checking the models directory.
    func refreshCatalog() {
        logger.info("Refreshing local model catalog")

        var updated: [LocalModel] = []
        for item in Self.catalog {
            let url = directory.appendingPathComponent(item.filename)
            var model = LocalModel(
                id: item.id,
                displayName: item.displayName,
                filename: item.filename,
                sizeDescription: item.sizeDescription,
                sizeInBytes: item.sizeInBytes,
                sha256: item.sha256,
                notes: item.notes,
                downloadURL: item.downloadURL,
                isRecommended: item.isRecommended,
                localURL: nil
            )
            if downloadingModels.contains(item.id) {
                // A refresh must not promote the old file or overwrite the transfer's state.
                model.localURL = availableModels.first { $0.id == item.id }?.localURL
            } else if let stamp = ModelFileStamp(url) {
                let state = installedChecksum(for: model, at: url, stamp: stamp)
                checksumStates[item.id] = state
                if state == .valid {
                    model.localURL = url
                } else if state.isInvalid, canRemoveDamagedModel(model, at: url), unlink(url.path) == 0 {
                    checksumStates[item.id] = nil
                }
            } else {
                checksumStates.removeValue(forKey: item.id)
            }
            updated.append(model)
        }

        availableModels = updated
        let installed = updated.filter { $0.isDownloaded }
        if installed != downloadedModels { downloadedModels = installed }
        logger.info("Local model catalog: \(self.availableModels.count) available, \(self.downloadedModels.count) downloaded")
    }

    private func installedChecksum(for model: LocalModel, at url: URL, stamp: ModelFileStamp) -> LocalModelChecksumState {
        // Cache the actual digest so a catalog update can change the expected hash.
        if let cached = checkedFiles[url.lastPathComponent], cached.stamp == stamp, Self.isSHA256(cached.digest) {
            let expected = model.sha256.trimmingCharacters(in: .whitespacesAndNewlines)
            return !expected.isEmpty && cached.digest.lowercased() == expected.lowercased()
                ? .valid : .invalid(expected: expected, actual: cached.digest)
        }

        let id = model.id
        if installedChecks[id] == nil {
            installedChecks[id] = Task { [weak self, checksum] in
                let digest = await Task.detached(priority: .utility) {
                    try? checksum(url)
                }.value
                guard let self else { return }
                self.installedChecks[id] = nil
                // A download, deletion or external replacement may have won the race.
                guard !self.downloadingModels.contains(id) else { return }
                if ModelFileStamp(url) == stamp {
                    guard let digest, Self.isSHA256(digest) else {
                        // Retry on the next refresh, without caching a failure or spinning here.
                        self.checksumStates[id] = .invalid(expected: model.sha256, actual: "error")
                        return
                    }
                    self.remember(digest, for: url, stamp: stamp)
                }
                self.refreshCatalog()
            }
        }
        return .verifying
    }

    private func remember(_ digest: String, for url: URL, stamp: ModelFileStamp) {
        checkedFiles[url.lastPathComponent] = InstalledChecksum(stamp: stamp, digest: digest)
        defaults.set(try? PropertyListEncoder().encode(checkedFiles), forKey: "localModel.checksums." + directory.path)
    }

    #if DEBUG
    /// TEST SEAM, Debug builds only (tests run against Debug). Production never
    /// calls it. Replaces `downloadedModels` so a test can hand
    /// `AIPostProcessor` an installed model whose file is a temp file, without
    /// writing into the real models directory (#908). Release has no such method.
    func replaceDownloadedModelsForTesting(_ models: [LocalModel]) {
        downloadedModels = models
    }
    #endif

    /// A first launch can still be hashing an existing installation. Wait for
    /// the selected model first, then for a fallback only if one is needed.
    func verifiedModels(preferred id: String) async -> [LocalModel] {
        while let check = installedChecks[id] { await check.value }
        while downloadedModels.isEmpty, let check = installedChecks.values.first {
            await check.value
        }
        return downloadedModels
    }

    func canSkipDownload(_ model: LocalModel) -> Bool {
        guard checksumStates[model.id] == .valid, let checked = checkedFiles[model.filename] else { return false }
        return ModelFileStamp(directory.appendingPathComponent(model.filename)) == checked.stamp
    }

    /// Kick off a download for the given model.
    func downloadModel(_ modelId: String, forceRedownload: Bool = false) {
        guard let model = availableModels.first(where: { $0.id == modelId }) else {
            logger.error("Cannot download - model not found in catalog: \(modelId, privacy: .public)")
            return
        }

        if downloadingModels.contains(modelId) {
            logger.debug("Ignoring duplicate download for \(modelId, privacy: .public)")
            return
        }

        if !forceRedownload, canSkipDownload(model) {
            logger.info("Model already exists on disk: \(model.filename, privacy: .public)")
            return
        }

        do {
            try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
        } catch {
            logger.error("Failed to create models directory before download: \(AppLogger.errorSummary(error), privacy: .public)")
            errorMessage = "Could not create models directory"
            return
        }

        // Pre-flight free-space check: the file streams into the models directory and
        // is then renamed into place, so require its size plus a margin before starting
        // a multi-GB download that would otherwise fill the boot volume and only
        // surface as a write error after disk exhaustion.
        let requiredBytes = Int64(Double(model.sizeInBytes) * 1.15)
        if let values = try? directory.resourceValues(forKeys: [.volumeAvailableCapacityForImportantUsageKey]),
           let freeBytes = values.volumeAvailableCapacityForImportantUsage,
           freeBytes < requiredBytes {
            let neededString = ByteCountFormatter.string(fromByteCount: requiredBytes - freeBytes, countStyle: .file)
            logger.error("Insufficient disk space for \(model.filename, privacy: .public): need \(requiredBytes) bytes, \(freeBytes) free")
            errorMessage = "Not enough disk space to download \(model.displayName) (\(model.sizeDescription)). Free up about \(neededString) and try again."
            return
        }

        // Open the app-owned file the bytes stream into (see `partialFileSuffix`). The
        // UUID keeps a cancelled task's late cleanup off a re-download's file.
        let partialURL = directory.appendingPathComponent(
            "\(model.filename).\(UUID().uuidString)\(Self.partialFileSuffix)"
        )
        let partial: ModelDownloadPartialFiles.Entry
        do {
            partial = try ModelDownloadPartialFiles.open(at: partialURL)
        } catch {
            logger.error("Could not create the partial download file for \(model.filename, privacy: .public)")
            errorMessage = "Could not start the download of \(model.displayName)."
            return
        }

        let task = session.dataTask(with: model.downloadURL)
        partialFiles.insert(partial, for: task.taskIdentifier)
        downloadTasks[modelId] = task
        taskModelIds[task.taskIdentifier] = modelId
        downloadingModels.insert(modelId)
        downloadProgress[modelId] = 0
        checksumStates[modelId] = .pending
        errorMessage = nil
        logger.info("Starting download: \(model.filename, privacy: .public)")
        task.resume()
    }

    /// Cancel an in-progress download. `didCompleteWithError` always follows the
    /// cancel and deletes the partial file.
    func cancelDownload(_ modelId: String) {
        guard let task = downloadTasks[modelId] else { return }
        task.cancel()
        downloadTasks[modelId] = nil
        downloadingModels.remove(modelId)
        downloadProgress[modelId] = nil
        taskModelIds[task.taskIdentifier] = nil
        refreshCatalog()
        logger.info("Cancelled download: \(modelId, privacy: .public)")
    }

    private static func isSHA256(_ digest: String) -> Bool {
        digest.count == 64 && digest.allSatisfy(\.isHexDigit)
    }

    /// A failed read is not proof of a checksum mismatch.
    func hasDamagedInstallation(_ modelId: String) -> Bool {
        guard case .invalid(let expected, let actual)? = checksumStates[modelId] else { return false }
        return Self.isSHA256(expected) && Self.isSHA256(actual) && expected.lowercased() != actual.lowercased()
    }

    private func canRemoveDamagedModel(_ model: LocalModel, at url: URL) -> Bool {
        let expected = model.sha256.trimmingCharacters(in: .whitespacesAndNewlines)
        guard hasDamagedInstallation(model.id), !downloadingModels.contains(model.id),
              let checked = checkedFiles[model.filename],
              checksumStates[model.id] == .invalid(expected: expected, actual: checked.digest),
              llamaServerController?.state != .starting(modelId: model.id),
              llamaServerController?.state != .ready(modelId: model.id),
              let modes = try? self.modes(),
              !modes.contains(where: {
                  $0.postProcessingMode == PostProcessingMode.local.rawValue
                      && $0.languageModel?.caseInsensitiveCompare(model.id) == .orderedSame
              }) else { return false }

        // Include open readers and memory mappings, even in a server still shutting down.
        // Fail closed on inspection errors and re-stat the destination immediately before removal.
        var pid: pid_t = 0
        return proc_listpidspath(UInt32(PROC_ALL_PIDS), 0, url.path, 0, &pid, Int32(MemoryLayout<pid_t>.size)) == 0
            && ModelFileStamp(url) == checked.stamp
    }

    /// Remove a downloaded model from disk.
    func deleteModel(_ modelId: String) {
        guard let model = availableModels.first(where: { $0.id == modelId }) else { return }
        let url = model.localURL ?? directory.appendingPathComponent(model.filename)
        if model.localURL == nil {
            // Only remove the installation that failed verification, never a replacement.
            guard canRemoveDamagedModel(model, at: url) else { return }
        }
        do {
            try FileManager.default.removeItem(at: url)
            logger.info("Removed local model: \(model.filename, privacy: .public)")
            checksumStates.removeValue(forKey: modelId)
            refreshCatalog()
        } catch {
            logger.error("Failed to delete local model: \(AppLogger.errorSummary(error), privacy: .public)")
            errorMessage = "Failed to delete model \(model.displayName)."
        }
    }

    // MARK: Helpers
    private func createModelsDirectoryIfNeeded() {
        do {
            if !FileManager.default.fileExists(atPath: directory.path) {
                try FileManager.default.createDirectory(
                    at: directory,
                    withIntermediateDirectories: true,
                    attributes: nil
                )
                logger.info("Created local models directory")
            }
        } catch {
            logger.error("Failed to create local models directory: \(AppLogger.errorSummary(error), privacy: .public)")
        }
    }

    func finishDownload(for modelId: String, tempURL: URL) async {
        guard let model = availableModels.first(where: { $0.id == modelId }) else {
            logger.error("Model not found in catalog for ID: \(modelId, privacy: .public)")
            try? FileManager.default.removeItem(at: tempURL)
            cleanupAfterDownload(modelId: modelId)
            return
        }

        // Only the final filename counts as installed, including on the next launch.
        let task = downloadTasks[modelId]
        checksumStates[modelId] = .verifying
        let result = await Task.detached { [checksum] in
            Result { try checksum(tempURL) }
        }.value
        // A cancel or a new download during verification owns the catalog state now.
        guard downloadTasks[modelId] === task else {
            try? FileManager.default.removeItem(at: tempURL)
            return
        }
        defer { cleanupAfterDownload(modelId: modelId) }

        switch result {
        case .success(let digest):
            updateChecksumState(for: modelId, expected: model.sha256, actual: digest)
        case .failure(let error):
            logger.error("Checksum computation failed: \(AppLogger.errorSummary(error), privacy: .public)")
            errorMessage = "Checksum failed for \(model.displayName)."
            checksumStates[modelId] = .invalid(expected: model.sha256, actual: "error")
        }
        guard checksumStates[modelId] == .valid else {
            try? FileManager.default.removeItem(at: tempURL)
            return
        }

        let destinationURL = directory.appendingPathComponent(model.filename)
        do {
            // The partial is in the same directory. Replace the directory entry atomically
            // so an open or memory-mapped model keeps its original bytes.
            if FileManager.default.fileExists(atPath: destinationURL.path) {
                _ = try FileManager.default.replaceItemAt(destinationURL, withItemAt: tempURL, options: .usingNewMetadataOnly)
            } else {
                try FileManager.default.moveItem(at: tempURL, to: destinationURL)
            }
            if case .success(let digest) = result, let stamp = ModelFileStamp(destinationURL) {
                remember(digest, for: destinationURL, stamp: stamp)
            }
            logger.info("Successfully saved local model")
        } catch {
            logger.error("Failed to move model file: \(AppLogger.errorSummary(error), privacy: .public)")
            errorMessage = "Could not save model \(model.displayName): \(error.localizedDescription)"
            try? FileManager.default.removeItem(at: tempURL)
        }
    }

    private func cleanupAfterDownload(modelId: String) {
        downloadTasks[modelId] = nil
        downloadingModels.remove(modelId)
        downloadProgress[modelId] = nil
        lastLoggedProgress[modelId] = nil
        if let taskId = taskModelIds.first(where: { $0.value == modelId })?.key {
            taskModelIds[taskId] = nil
        }
        refreshCatalog()
    }

    private func updateChecksumState(for modelId: String, expected: String, actual: String) {
        let trimmedExpected = expected.trimmingCharacters(in: .whitespacesAndNewlines)

        guard !trimmedExpected.isEmpty else {
            // No expected checksum is a catalog configuration bug — never report it as a
            // verified download.
            errorMessage = "Checksum not configured for \(modelId)."
            checksumStates[modelId] = .invalid(expected: "<not configured>", actual: actual)
            logger.warning("No expected checksum configured for \(modelId, privacy: .public); cannot verify download. actual=\(actual, privacy: .public)")
            return
        }

        if trimmedExpected.lowercased() == actual.lowercased() {
            checksumStates[modelId] = .valid
            logger.info("Checksum valid for \(modelId, privacy: .public)")
        } else {
            checksumStates[modelId] = .invalid(expected: trimmedExpected, actual: actual)
            errorMessage = "Checksum mismatch for \(modelId)."
            logger.error("Checksum mismatch for \(modelId, privacy: .public) expected=\(trimmedExpected, privacy: .public) actual=\(actual, privacy: .public)")
        }
    }
}

// MARK: URLSessionDataDelegate
extension LocalModelManager: URLSessionDataDelegate {
    /// Called once the server answers. A non-2xx answer (an HTML error page, a 404)
    /// aborts the transfer here instead of writing the page into the model file.
    nonisolated func urlSession(_ session: URLSession, dataTask: URLSessionDataTask,
                                didReceive response: URLResponse,
                                completionHandler: @escaping (URLSession.ResponseDisposition) -> Void) {
        completionHandler(partialFiles.disposition(for: dataTask.taskIdentifier, response: response,
                                                   errorDomain: "LocalModelManager"))
    }

    /// Called for each chunk: append it to the partial file and report progress.
    nonisolated func urlSession(_ session: URLSession, dataTask: URLSessionDataTask, didReceive data: Data) {
        let taskIdentifier = dataTask.taskIdentifier
        guard let partial = partialFiles.append(data, for: dataTask) else { return }

        // Hop to the main actor only when the whole percentage changes.
        let totalBytesWritten = partial.bytesWritten
        let totalBytesExpectedToWrite = partial.expectedBytes
        let percent = totalBytesExpectedToWrite > 0
            ? Int(Double(totalBytesWritten) / Double(totalBytesExpectedToWrite) * 100)
            : Int(totalBytesWritten / 10_000_000)
        guard percent != partial.lastReportedPercent else { return }
        partial.lastReportedPercent = percent

        Task { @MainActor in
            guard let modelId = self.taskModelIds[taskIdentifier] else { return }
            let denominator: Double
            if totalBytesExpectedToWrite > 0 {
                denominator = Double(totalBytesExpectedToWrite)
            } else if let size = self.availableModels.first(where: { $0.id == modelId })?.sizeInBytes, size > 0 {
                denominator = Double(size)
            } else {
                denominator = Double(totalBytesWritten)
            }
            let progress = denominator > 0 ? Double(totalBytesWritten) / denominator : 0
            let currentPercentage = Int(progress * 100)
            let previousProgress = self.lastLoggedProgress[modelId] ?? -1

            // Throttle UI updates: only update when integer percentage changes
            guard currentPercentage != previousProgress else { return }
            self.downloadProgress[modelId] = min(max(progress, 0), 1)
            self.lastLoggedProgress[modelId] = currentPercentage

            // Log progress at 25%, 50%, 75%, and 100%
            if currentPercentage >= 25 && previousProgress < 25 {
                self.logger.info("Download progress 25% for \(modelId, privacy: .public)")
            } else if currentPercentage >= 50 && previousProgress < 50 {
                self.logger.info("Download progress 50% for \(modelId, privacy: .public)")
            } else if currentPercentage >= 75 && previousProgress < 75 {
                self.logger.info("Download progress 75% for \(modelId, privacy: .public)")
            } else if currentPercentage >= 100 && previousProgress < 100 {
                self.logger.info("Download complete 100% for \(modelId, privacy: .public)")
            }
        }
    }

    /// Called when the task ends, whatever the outcome. Always closes the partial file;
    /// a finished download is verified and moved into place, anything else (cancel,
    /// network error, bad status, short body) deletes it — even after `cancelDownload`
    /// has already dropped the model-id tracking.
    nonisolated func urlSession(_ session: URLSession, task: URLSessionTask, didCompleteWithError error: Error?) {
        let taskIdentifier = task.taskIdentifier
        guard let partial = partialFiles.remove(for: taskIdentifier) else { return }
        let failure = partial.finish(transportError: error)
        let partialURL = partial.url

        Task { @MainActor in
            guard let modelId = self.taskModelIds[taskIdentifier] else {
                // Cancelled: a failed file is already gone, but a cancel that lands after
                // the last byte leaves a complete one that nothing will move into place.
                partial.discard()
                return
            }
            guard let error = failure as NSError? else {
                await self.finishDownload(for: modelId, tempURL: partialURL)
                return
            }
            if !(error.domain == NSURLErrorDomain && error.code == NSURLErrorCancelled) {
                self.logger.error("Download failed: \(modelId, privacy: .public) - \(AppLogger.errorSummary(error), privacy: .public)")

                if error.domain == NSURLErrorDomain {
                    switch error.code {
                    case NSURLErrorNotConnectedToInternet:
                        self.errorMessage = "No internet connection"
                    case NSURLErrorTimedOut:
                        self.errorMessage = "Download timed out for \(modelId)"
                    case NSURLErrorCannotFindHost, NSURLErrorCannotConnectToHost:
                        self.errorMessage = "Cannot connect to download server"
                    case NSURLErrorNetworkConnectionLost:
                        self.errorMessage = "Network connection lost during download"
                    default:
                        self.errorMessage = "Download failed for \(modelId): \(error.localizedDescription)"
                    }
                } else {
                    self.errorMessage = "Download failed for \(modelId): \(error.localizedDescription)"
                }

                SentryService.capture(
                    error: error,
                    message: "Local model download failed",
                    extras: [
                        "model_id": modelId,
                        "error_domain": error.domain,
                        "error_code": error.code,
                        "user_message": self.errorMessage ?? ""
                    ],
                    tags: [
                        "component": "LocalModelManager",
                        "operation": "download"
                    ],
                    fingerprint: ["local-model-download-failed", error.domain, String(error.code)]
                )
            }
            self.cleanupAfterDownload(modelId: modelId)
        }
    }
}
