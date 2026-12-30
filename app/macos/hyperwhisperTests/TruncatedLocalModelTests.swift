//
//  TruncatedLocalModelTests.swift
//  hyperwhisperTests
//
//  Issue #1632 (the macOS side of #1598): a damaged local model must not count
//  as installed. A Whisper ggml file has to be its exact catalog size, and a
//  FluidAudio Parakeet version whose load failed is flagged broken so its
//  Library row offers Re-download.
//

import CoreData
import Foundation
import Testing
@testable import HyperWhisper

@MainActor
struct TruncatedLocalModelTests {

    @Test func firstDownloadWithWrongChecksumNeverBecomesInstalled() async throws {
        let directory = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: directory) }
        let manager = LocalModelManager(directory: directory)
        let model = try #require(manager.availableModels.first)
        let tempURL = directory.appendingPathComponent(model.filename + LocalModelManager.partialFileSuffix)
        try Data("damaged model".utf8).write(to: tempURL)

        await manager.finishDownload(for: model.id, tempURL: tempURL)

        #expect(manager.errorMessage?.contains("Checksum mismatch") == true)
        #expect(!FileManager.default.fileExists(atPath: tempURL.path))
        #expect(!FileManager.default.fileExists(atPath: directory.appendingPathComponent(model.filename).path))
        #expect(manager.downloadedModels.isEmpty)
        #expect(LocalModelManager(directory: directory).downloadedModels.isEmpty)
    }

    @Test func preflightWaitsForAnUncachedInstalledModel() async throws {
        let directory = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: directory) }
        let catalog = LocalModelManager(directory: directory)
        let model = try #require(catalog.availableModels.first)
        try Data([1]).write(to: directory.appendingPathComponent(model.filename))
        let digest = model.sha256
        let suite = UUID().uuidString
        let defaults = try #require(UserDefaults(suiteName: suite))
        defer { defaults.removePersistentDomain(forName: suite) }
        let manager = LocalModelManager(directory: directory, defaults: defaults) { _ in digest }
        let router = TranscriptionProviderRouter()
        router.localModelManager = manager
        let persistence = PersistenceController(inMemory: true)
        let mode = Mode(context: persistence.container.viewContext)
        mode.postProcessingMode = PostProcessingMode.local.rawValue
        mode.languageModel = model.id
        #expect(manager.checksumStates[model.id] == .verifying)
        do {
            try await router.checkPostProcessingProviderHealth(for: mode)
            Issue.record("No runtime controller is installed")
        } catch TranscriptionError.localRuntimeUnavailable(let reason) {
            #expect(reason == "controller unavailable")
        }
        #expect(manager.canSkipDownload(model))
        try Data([1, 2]).write(to: directory.appendingPathComponent(model.filename))
        #expect(!manager.canSkipDownload(model))
    }

    @Test func installedGGUFIsCheckedOffMainOncePerFileVersion() async throws {
        let suite = UUID().uuidString
        let defaults = try #require(UserDefaults(suiteName: suite))
        let directory = FileManager.default.temporaryDirectory.appendingPathComponent(suite)
        defer {
            defaults.removePersistentDomain(forName: suite)
            try? FileManager.default.removeItem(at: directory)
        }
        let catalog = LocalModelManager(directory: directory, defaults: defaults)
        let model = try #require(catalog.availableModels.first)
        let url = directory.appendingPathComponent(model.filename)
        let damaged = Data("damaged".utf8)
        try damaged.write(to: url)
        let date = Date(timeIntervalSince1970: 1_700_000_000)
        try FileManager.default.setAttributes([.modificationDate: date], ofItemAtPath: url.path)
        // An open reader defers cleanup, so this version's cached mismatch survives a relaunch.
        let reader = try FileHandle(forReadingFrom: url)

        let manager = LocalModelManager(directory: directory, defaults: defaults) { file in
            #expect(!Thread.isMainThread)
            return try ChecksumVerifier.sha256(of: file)
        }
        let check = try #require(manager.installedChecks[model.id])
        #expect(manager.checksumStates[model.id] == .verifying)
        #expect(!manager.canSkipDownload(model))
        #expect(manager.availableModels.first?.localURL == nil)
        #expect(manager.downloadedModels.isEmpty)
        if SystemCapability.current.isAppleSiliconHardware {
            #expect(!LocalPostProcessingCheck.isBroken(mode: .local, languageModel: model.id, localModelManager: manager))
        }
        manager.refreshCatalog()
        #expect(manager.installedChecks[model.id] == check)
        #expect(manager.downloadedModels.isEmpty)
        await check.value
        #expect(manager.checksumStates[model.id]?.isInvalid == true)
        #expect(manager.downloadedModels.isEmpty)
        #expect(manager.availableModels.first?.isDownloaded == false)
        #expect(try Data(contentsOf: url) == damaged)

        let expected = model.sha256
        let relaunched = LocalModelManager(directory: directory, defaults: defaults) { _ in
            #expect(!Thread.isMainThread)
            return expected
        }
        #expect(relaunched.installedChecks.isEmpty)
        #expect(relaunched.downloadedModels.isEmpty)
        #expect(relaunched.hasDamagedInstallation(model.id))
        try reader.close()

        // A date change alone invalidates the cached failure.
        let later = date.addingTimeInterval(60)
        try FileManager.default.setAttributes([.modificationDate: later], ofItemAtPath: url.path)
        relaunched.refreshCatalog()
        let recheck = try #require(relaunched.installedChecks[model.id])
        await recheck.value
        #expect(relaunched.checksumStates[model.id] == .valid)
        #expect(relaunched.downloadedModels.first?.localURL == url)

        // A size change alone invalidates the cached success.
        let writer = try FileHandle(forWritingTo: url)
        try writer.truncate(atOffset: 3)
        try writer.close()
        try FileManager.default.setAttributes([.modificationDate: later], ofItemAtPath: url.path)
        let changed = LocalModelManager(directory: directory, defaults: defaults)
        let sizeCheck = try #require(changed.installedChecks[model.id])
        await sizeCheck.value
        #expect(changed.downloadedModels.isEmpty)
        #expect(!FileManager.default.fileExists(atPath: url.path))
    }

    @Test func unreadableGGUFRetriesOnRefreshAndRelaunchWithoutAFileChange() async throws {
        let suite = UUID().uuidString
        let defaults = try #require(UserDefaults(suiteName: suite))
        let directory = FileManager.default.temporaryDirectory.appendingPathComponent(suite)
        defer {
            defaults.removePersistentDomain(forName: suite)
            try? FileManager.default.removeItem(at: directory)
        }
        let manager = LocalModelManager(directory: directory, defaults: defaults) { _ in
            throw CocoaError(.fileReadNoPermission)
        }
        let model = try #require(manager.availableModels.first)
        let url = directory.appendingPathComponent(model.filename)
        let bytes = Data("model".utf8)
        try bytes.write(to: url)
        let cacheKey = "localModel.checksums." + directory.path
        manager.refreshCatalog()
        let check = try #require(manager.installedChecks[model.id])
        await check.value
        #expect(manager.installedChecks.isEmpty)
        #expect(manager.downloadedModels.isEmpty)
        #expect(!manager.hasDamagedInstallation(model.id))
        #expect(defaults.data(forKey: cacheKey) == nil)
        manager.refreshCatalog()
        let retry = try #require(manager.installedChecks[model.id])
        await retry.value
        #expect(try Data(contentsOf: url) == bytes)

        let expected = model.sha256
        let relaunched = LocalModelManager(directory: directory, defaults: defaults) { _ in expected }
        let recheck = try #require(relaunched.installedChecks[model.id])
        await recheck.value
        #expect(relaunched.downloadedModels.first?.localURL == url)

        // Earlier versions stored a read failure against this same file stamp.
        let data = try #require(defaults.data(forKey: cacheKey))
        var cache = try #require(try PropertyListSerialization.propertyList(from: data, format: nil) as? [String: [String: Any]])
        cache[model.filename]?["digest"] = "error"
        defaults.set(try PropertyListSerialization.data(fromPropertyList: cache, format: .binary, options: 0), forKey: cacheKey)
        let upgraded = LocalModelManager(directory: directory, defaults: defaults) { _ in expected }
        let upgradeCheck = try #require(upgraded.installedChecks[model.id])
        await upgradeCheck.value
        #expect(upgraded.downloadedModels.first?.localURL == url)
    }

    @Test func damagedGGUFIsRemovedOnlyWhenUnusedAndUnchanged() async throws {
        let suite = UUID().uuidString
        let defaults = try #require(UserDefaults(suiteName: suite))
        let directory = FileManager.default.temporaryDirectory.appendingPathComponent(suite)
        defer {
            defaults.removePersistentDomain(forName: suite)
            try? FileManager.default.removeItem(at: directory)
        }
        let persistence = PersistenceController(inMemory: true)
        let mode = Mode(context: persistence.container.viewContext)
        let manager = LocalModelManager(directory: directory, defaults: defaults, modes: { [mode] })
        let model = try #require(manager.availableModels.first)
        mode.postProcessingMode = PostProcessingMode.local.rawValue
        mode.languageModel = model.id
        let url = directory.appendingPathComponent(model.filename)
        try Data("damaged".utf8).write(to: url)
        manager.refreshCatalog()
        let check = try #require(manager.installedChecks[model.id])
        await check.value
        #expect(manager.hasDamagedInstallation(model.id))
        #expect(manager.downloadedModels.isEmpty)
        manager.deleteModel(model.id)
        #expect(FileManager.default.fileExists(atPath: url.path))

        mode.postProcessingMode = PostProcessingMode.off.rawValue
        let relaunched = LocalModelManager(directory: directory, defaults: defaults, modes: { [mode] })
        #expect(relaunched.downloadedModels.isEmpty)
        #expect(!FileManager.default.fileExists(atPath: url.path))
        #expect(relaunched.checksumStates[model.id] == nil)

        // The first manager still has the old result, but the file has changed.
        let replacement = Data("replacement".utf8)
        try replacement.write(to: url)
        manager.deleteModel(model.id)
        #expect(try Data(contentsOf: url) == replacement)
    }

    @Test func staleChecksumCannotDeleteAReplacementWithTheSameSizeAndDate() async throws {
        let suite = UUID().uuidString
        let defaults = try #require(UserDefaults(suiteName: suite))
        let directory = FileManager.default.temporaryDirectory.appendingPathComponent(suite)
        defer {
            defaults.removePersistentDomain(forName: suite)
            try? FileManager.default.removeItem(at: directory)
        }
        let catalog = LocalModelManager(directory: directory, defaults: defaults)
        let model = try #require(catalog.availableModels.first)
        let url = directory.appendingPathComponent(model.filename)
        let date = Date(timeIntervalSince1970: 1_700_000_000)
        let replacement = Data("new".utf8)
        try Data("old".utf8).write(to: url)
        try FileManager.default.setAttributes([.modificationDate: date], ofItemAtPath: url.path)

        let expected = model.sha256
        let manager = LocalModelManager(directory: directory, defaults: defaults) { file in
            if try Data(contentsOf: file) == replacement { return expected }
            let digest = try ChecksumVerifier.sha256(of: file)
            try replacement.write(to: file, options: .atomic)
            try FileManager.default.setAttributes([.modificationDate: date], ofItemAtPath: file.path)
            return digest
        }
        let check = try #require(manager.installedChecks[model.id])
        await check.value
        await manager.installedChecks[model.id]?.value
        #expect(try Data(contentsOf: url) == replacement)
        #expect(manager.downloadedModels.first?.localURL == url)
    }

    @Test func onlyAVerifiedDownloadReplacesDamagedWeightsAndLeavesOpenReadersAlone() async throws {
        let suite = UUID().uuidString
        let defaults = try #require(UserDefaults(suiteName: suite))
        let directory = FileManager.default.temporaryDirectory.appendingPathComponent(suite)
        defer {
            defaults.removePersistentDomain(forName: suite)
            try? FileManager.default.removeItem(at: directory)
        }
        let catalog = LocalModelManager(directory: directory, defaults: defaults)
        let model = try #require(catalog.availableModels.first)
        let url = directory.appendingPathComponent(model.filename)
        let damaged = Data("old".utf8)
        let replacement = Data("new".utf8)
        try damaged.write(to: url)
        let reader = try FileHandle(forReadingFrom: url)
        defer { try? reader.close() }

        let expected = model.sha256
        let manager = LocalModelManager(directory: directory, defaults: defaults) { file in
            #expect(!Thread.isMainThread)
            return try Data(contentsOf: file) == replacement ? expected : ChecksumVerifier.sha256(of: file)
        }
        let check = try #require(manager.installedChecks[model.id])
        await check.value
        let partial = url.appendingPathExtension("llmpartial")
        try damaged.write(to: partial)
        await manager.finishDownload(for: model.id, tempURL: partial)
        #expect(try Data(contentsOf: url) == damaged)
        #expect(manager.downloadedModels.isEmpty)

        try replacement.write(to: partial)
        await manager.finishDownload(for: model.id, tempURL: partial)
        #expect(try reader.readToEnd() == damaged)
        #expect(try Data(contentsOf: url) == replacement)
        #expect(manager.downloadedModels.first?.localURL == url)
        #expect(manager.installedChecks.isEmpty)
        let relaunched = LocalModelManager(directory: directory, defaults: defaults)
        #expect(relaunched.installedChecks.isEmpty)
        #expect(relaunched.checksumStates[model.id] == .valid)
    }

    private static var base: WhisperCppModel {
        WhisperModelManager.allModels.first { $0.name == "base" }!
    }

    @Test func whisperBaseAtItsExactSizeIsComplete() {
        #expect(Self.base.sizeInBytes == 147_951_465)
        #expect(WhisperModelManager.isCompleteModelFile(byteCount: 147_951_465, for: Self.base))
    }

    @Test func whisperBaseCutTo96PercentIsNotComplete() {
        // The #1598 repro: Base cut to 96%, 142,033,406 of 147,951,465 bytes.
        #expect(!WhisperModelManager.isCompleteModelFile(byteCount: 142_033_406, for: Self.base))
        #expect(!WhisperModelManager.isCompleteModelFile(byteCount: 147_951_464, for: Self.base))
        #expect(!WhisperModelManager.isCompleteModelFile(byteCount: 147_951_466, for: Self.base))
        #expect(!WhisperModelManager.isCompleteModelFile(byteCount: 0, for: Self.base))
        #expect(!WhisperModelManager.isCompleteModelFile(byteCount: nil, for: Self.base))
    }

    @Test func everyWhisperModelHasAnExactSize() {
        for model in WhisperModelManager.allModels {
            #expect(model.sizeInBytes > 0, "\(model.name) has no catalog byte size")
            #expect(WhisperModelManager.isCompleteModelFile(byteCount: model.sizeInBytes, for: model))
        }
    }

    @Test func rosettaModePreparationExplainsHowToRelaunch() async throws {
        let persistence = PersistenceController(inMemory: true)
        let mode = Mode(context: persistence.container.viewContext)
        let parakeetModels = ParakeetModelManager()
        let nemotronModels = NemotronModelManager()
        let parakeet = ParakeetProvider(capability: .needsNativeRelaunch)
        let nemotron = NemotronProvider(capability: .needsNativeRelaunch)
        let coordinator = TranscriptionModelManager(parakeetIsInstalled: { _, _ in true })
        coordinator.setDependencies(
            localProvider: nil, parakeetModelManager: parakeetModels, parakeetProvider: parakeet,
            qwen3AsrModelManager: nil, qwen3AsrProvider: nil,
            nemotronModelManager: nemotronModels, nemotronProvider: nemotron,
            speechAnalyzerProvider: nil, appState: nil
        )
        defer { withExtendedLifetime((parakeet, parakeetModels, nemotronModels)) {} }

        for id in [ParakeetModelManager.Constants.v3ModelId, NemotronModelManager.Constants.latinModelId] {
            mode.model = id
            var message: String?
            coordinator.onStateChange = { if case .error(let text) = $0 { message = text } }
            await coordinator.prepareModel(for: mode, currentState: .idle, cancelTranscription: {})
            let guidance = try #require(message)
            #expect(guidance.contains("Rosetta"))
            #expect(guidance.contains("Apple Silicon"))
            #expect(coordinator.modelReadyState == .needsNativeRelaunch)
        }
    }

    @Test func rosettaRefusesSpeechLoadsWithoutMarkingModelsBroken() async throws {
        let parakeetModels = ParakeetModelManager()
        let nemotronModels = NemotronModelManager()
        let parakeet = ParakeetProvider(capability: .needsNativeRelaunch)
        let nemotron = NemotronProvider(capability: .needsNativeRelaunch)
        parakeet.modelManager = parakeetModels
        nemotron.modelManager = nemotronModels
        func expectRelaunch(_ load: () async throws -> Void) async {
            do {
                try await load()
                Issue.record("A speech model loaded under Rosetta")
            } catch {
                #expect(error.localizedDescription.contains("Rosetta"))
                #expect(error.localizedDescription.contains("Apple Silicon"))
            }
        }
        await expectRelaunch {
            try await parakeet.prepareIfNeeded(language: nil, modelId: ParakeetModelManager.Constants.v3ModelId)
        }
        await expectRelaunch {
            try await nemotron.prepareIfNeeded(language: nil, modelId: NemotronModelManager.Constants.latinModelId)
        }
        let engines: [any TranscriptionProvider] = [parakeet, nemotron]
        for engine in engines {
            await expectRelaunch {
                _ = try await engine.transcribe(audioURL: FileManager.default.temporaryDirectory, language: nil, mode: nil, vocabulary: [])
            }
        }
        #expect(parakeetModels.brokenModels.isEmpty)
        #expect(nemotronModels.brokenVariants.isEmpty)
        try SystemCapability.supported.requireNativeSpeechRuntime(provider: parakeet.name)
    }

    @Test func parakeetBrokenFlagIsSetAndClearedByCanonicalId() {
        let manager = ParakeetModelManager()
        let v2 = ParakeetModelManager.Constants.v2ModelId
        let v3 = ParakeetModelManager.Constants.v3ModelId
        #expect(!manager.isModelBroken(v2))

        manager.markModelBroken(v2)
        #expect(manager.isModelBroken(v2))
        #expect(!manager.isModelBroken(v3))

        // The persisted V3 alias resolves to the same flag.
        manager.markModelBroken("parakeet-tdt-v3-multilingual")
        #expect(manager.isModelBroken(v3))

        manager.clearModelBroken(v2)
        manager.clearModelBroken(v3)
        #expect(manager.brokenModels.isEmpty)

        // An unknown id never becomes a flag.
        manager.markModelBroken("parakeet-tdt-0.6b-v9")
        #expect(manager.brokenModels.isEmpty)
    }

    /// The #1632 verify: a broken install whose folders were read-only survived
    /// Re-download, which then fetched nothing and showed Installed.
    @Test func aReadOnlyBrokenInstallIsStillRemoved() throws {
        let fileManager = FileManager.default
        let root: URL = fileManager.temporaryDirectory
            .appendingPathComponent("parakeet-broken-\(UUID().uuidString)", isDirectory: true)
        let encoder: URL = root.appendingPathComponent("Encoder.mlmodelc", isDirectory: true)
        let weights: URL = encoder.appendingPathComponent("weights", isDirectory: true)
        try fileManager.createDirectory(at: weights, withIntermediateDirectories: true)
        let weight: URL = weights.appendingPathComponent("weight.bin")
        try Data(repeating: 1, count: 64).write(to: weight)
        let folders: [URL] = [weights, encoder, root]
        try fileManager.setAttributes([.posixPermissions: 0o400], ofItemAtPath: weight.path)
        for folder in folders {
            try fileManager.setAttributes([.posixPermissions: 0o555], ofItemAtPath: folder.path)
        }
        defer {
            for folder in folders.reversed() {
                try? fileManager.setAttributes([.posixPermissions: 0o755], ofItemAtPath: folder.path)
            }
            try? fileManager.removeItem(at: root)
        }
        let plainRemoveFailed: Bool = (try? fileManager.removeItem(at: root)) == nil
        #expect(plainRemoveFailed)

        try ParakeetModelManager.removeDamagedInstall(at: root)
        let stillThere: Bool = fileManager.fileExists(atPath: root.path)
        #expect(!stillThere)
        // A folder that is already gone is not an error.
        try ParakeetModelManager.removeDamagedInstall(at: root)
    }

    private static func row(installed: Bool, status: LibraryModelStatus) -> LibraryModel {
        LibraryModel(
            id: "parakeet-parakeet-tdt-0.6b-v2",
            displayName: "Parakeet V2",
            providerKey: .parakeet,
            kind: .voice,
            location: .offline(sizeDescription: nil, installed: installed, downloadProgress: nil),
            speed: 5,
            accuracy: 3,
            tag: nil,
            status: status,
            supportsCustomVocabulary: false,
            availableViaHyperWhisperCloud: false
        )
    }

    /// The Library row of a broken install offers Re-download, not Remove (#1632 verify).
    @Test func onlyAnInstalledBrokenRowNeedsRedownload() {
        #expect(Self.row(installed: true, status: .downloadable(progress: nil)).needsRedownload)
        #expect(!Self.row(installed: true, status: .enabled).needsRedownload)
        #expect(!Self.row(installed: false, status: .downloadable(progress: nil)).needsRedownload)
    }
}
