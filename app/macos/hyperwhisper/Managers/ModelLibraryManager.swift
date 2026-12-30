//
//  ModelLibraryManager.swift
//  hyperwhisper
//

import Foundation
import Combine
import SwiftUI
#if canImport(Speech)
import Speech
#endif

@MainActor
final class ModelLibraryManager: ObservableObject {

    @Published private(set) var models: [LibraryModel] = []

    private weak var cloudHealth: CloudProviderHealthManager?
    private weak var apiKeys: APIKeySettingsManager?
    private weak var whisperManager: WhisperModelManager?
    private weak var parakeetManager: ParakeetModelManager?
    private weak var qwen3AsrManager: Qwen3AsrModelManager?
    private weak var nemotronManager: NemotronModelManager?
    private weak var cohereManager: CohereTranscribeModelManager?
    private weak var localLLMManager: LocalModelManager?

    private var cancellables: Set<AnyCancellable> = []

    private let capability: SystemCapability

    /// - Parameter capability: this Mac's, except in a test.
    init(capability: SystemCapability = .current) {
        self.capability = capability
    }

    func configure(
        cloudHealth: CloudProviderHealthManager,
        apiKeys: APIKeySettingsManager,
        whisperManager: WhisperModelManager,
        parakeetManager: ParakeetModelManager,
        qwen3AsrManager: Qwen3AsrModelManager,
        nemotronManager: NemotronModelManager?,
        localLLMManager: LocalModelManager,
        cohereManager: CohereTranscribeModelManager? = nil
    ) {
        self.cloudHealth = cloudHealth
        self.apiKeys = apiKeys
        self.whisperManager = whisperManager
        self.parakeetManager = parakeetManager
        self.qwen3AsrManager = qwen3AsrManager
        self.nemotronManager = nemotronManager
        self.cohereManager = cohereManager
        self.localLLMManager = localLLMManager

        cancellables.removeAll()

        // One coalesced rebuild stream: every source publishes Void; progress
        // streams are pre-throttled so a single download tick triggers at
        // most one rebuild per 200ms instead of three.
        var immediate: [AnyPublisher<Void, Never>] = [
            cloudHealth.$statuses.removeDuplicates().map { _ in () }.eraseToAnyPublisher(),
            cloudHealth.$postProcessingStatuses.removeDuplicates().map { _ in () }.eraseToAnyPublisher(),
            // rebuild() reads key presence (hasAPIKey / hasPostProcessingAPIKey).
            // Every key write goes through an @Published property here, and
            // apiKeys publishes only on a save, never on a page visit. The
            // debounce below runs rebuild() after the willSet write lands.
            apiKeys.objectWillChange.map { _ in () }.eraseToAnyPublisher(),
            whisperManager.$downloadedModels.map { _ in () }.eraseToAnyPublisher(),
            whisperManager.$downloadingModels.map { _ in () }.eraseToAnyPublisher(),
            parakeetManager.$availableModels.map { _ in () }.eraseToAnyPublisher(),
            parakeetManager.$brokenModels.map { _ in () }.eraseToAnyPublisher(),
            qwen3AsrManager.$isDownloaded.map { _ in () }.eraseToAnyPublisher(),
            qwen3AsrManager.downloads.$downloading.map { _ in () }.eraseToAnyPublisher(),
            localLLMManager.$availableModels.map { _ in () }.eraseToAnyPublisher(),
            localLLMManager.$downloadingModels.map { _ in () }.eraseToAnyPublisher(),
        ]
        if #available(macOS 14.0, *), let nemotronManager {
            immediate.append(nemotronManager.$availableModels.map { _ in () }.eraseToAnyPublisher())
            immediate.append(nemotronManager.$downloadingModels.map { _ in () }.eraseToAnyPublisher())
            immediate.append(nemotronManager.$brokenVariants.map { _ in () }.eraseToAnyPublisher())
        }
        if let cohereManager {
            immediate.append(cohereManager.$downloadedModelIds.map { _ in () }.eraseToAnyPublisher())
            immediate.append(cohereManager.downloads.$downloading.map { _ in () }.eraseToAnyPublisher())
        }
        var throttledSources: [AnyPublisher<Void, Never>] = [
            whisperManager.$downloadProgress.map { _ in () }.eraseToAnyPublisher(),
            parakeetManager.downloads.$downloading.map { _ in () }.eraseToAnyPublisher(),
            parakeetManager.downloads.$progress.map { _ in () }.eraseToAnyPublisher(),
            qwen3AsrManager.downloads.$progress.map { _ in () }.eraseToAnyPublisher(),
            localLLMManager.$downloadProgress.map { _ in () }.eraseToAnyPublisher(),
        ]
        if #available(macOS 14.0, *), let nemotronManager {
            throttledSources.append(
                nemotronManager.$downloadProgress.map { _ in () }.eraseToAnyPublisher()
            )
        }
        if let cohereManager {
            throttledSources.append(
                cohereManager.downloads.$progress.map { _ in () }.eraseToAnyPublisher()
            )
        }
        let throttled: [AnyPublisher<Void, Never>] = throttledSources.map {
            $0.throttle(for: .milliseconds(200), scheduler: DispatchQueue.main, latest: true)
                .eraseToAnyPublisher()
        }

        // Issue #1042: coalesce a burst (Model Library onAppear refreshes two
        // health dictionaries at once) into ONE rebuild. The debounce also runs
        // rebuild() after the write lands: @Published emits in willSet, so a
        // synchronous rebuild() would read the OLD statuses. DispatchQueue.main
        // (not RunLoop.main) keeps it firing during scroll and menu tracking.
        Publishers.MergeMany(immediate + throttled)
            .debounce(for: .milliseconds(16), scheduler: DispatchQueue.main)
            .sink { [weak self] in self?.rebuild() }
            .store(in: &cancellables)

        rebuild()
    }

    private func rebuild() {
        var voiceRows: [LibraryModel] = []
        if let speechRow = appleSpeechRow() { voiceRows.append(speechRow) }
        voiceRows.append(contentsOf: cloudTranscriptionRows())
        voiceRows.append(contentsOf: whisperRows())
        if let parakeetManager { voiceRows.append(contentsOf: parakeetRows(from: parakeetManager)) }
        voiceRows.append(contentsOf: qwen3AsrRows())
        if #available(macOS 14.0, *), let nemotronManager {
            voiceRows.append(contentsOf: nemotronRows(from: nemotronManager))
        }
        voiceRows.append(contentsOf: cohereRows())

        // Recommended ordering: rank by (accuracy + speed), tie-break on
        // accuracy then speed. Source numbers come from the empirical
        // benchmark in benchmarks/results/ (avg WER + p50 latency), so this
        // surfaces models that are actually balanced — not the historical
        // catalog order or substring guesses.
        let recommendedSort: (LibraryModel, LibraryModel) -> Bool = { a, b in
            let sa = a.speed + a.accuracy
            let sb = b.speed + b.accuracy
            if sa != sb { return sa > sb }
            if a.accuracy != b.accuracy { return a.accuracy > b.accuracy }
            return a.speed > b.speed
        }
        voiceRows.sort(by: recommendedSort)

        var postRows = postProcessingRows()
        postRows.sort(by: recommendedSort)

        var rows: [LibraryModel] = voiceRows
        rows.append(contentsOf: postRows)
        rows.append(contentsOf: localLLMRows())

        if rows != models {
            models = rows
        }
    }

    // MARK: - Apple Speech

    private func appleSpeechRow() -> LibraryModel? {
        #if canImport(Speech)
        if #available(macOS 26.0, *) {
            let isAvailable = SpeechTranscriber.isAvailable
            let id = "apple-speech-analyzer"
            let lang = localLanguageSupport(modelId: id)
            return LibraryModel(
                id: id,
                displayName: "Apple Speech",
                providerKey: .appleSpeech,
                kind: .voice,
                location: .offline(sizeDescription: "Built-in", installed: true, downloadProgress: nil),
                speed: 5,
                accuracy: 3,
                tag: "Built-in",
                status: isAvailable ? .enabled : .error("Not available on this device"),
                supportsCustomVocabulary: SharedModelsCatalog.supportsCustomVocabulary(provider: "appleSpeech", kind: .voice, id: id),
                availableViaHyperWhisperCloud: SharedModelsCatalog.availableViaHyperWhisperCloud(provider: "appleSpeech", kind: .voice, id: id),
                supportedLanguages: lang.codes,
                supportsAllLanguages: lang.all
            )
        }
        #endif
        return nil
    }

    // MARK: - Language support resolution
    //
    // Cloud rows read base language sets from the shared catalog
    // (models-catalog.json). Local rows reuse the exact Mode Editor resolver
    // (`LanguageSelectionView.allowedLanguageInfos`) so the library filter and
    // the per-mode picker can never disagree; English-only models (Whisper `.en`,
    // Parakeet v2) are pinned to {en} since the resolver hides — rather than
    // restricts — their picker.

    private func cloudLanguageSupport(catalogProvider: String, modelId: String) -> (codes: Set<String>, all: Bool) {
        let support = SharedModelsCatalog.languageSupport(provider: catalogProvider, kind: .voice, id: modelId)
        return (support.codes, support.supportsAll)
    }

    private func localLanguageSupport(modelId: String) -> (codes: Set<String>, all: Bool) {
        if isEnglishOnlyModel(provider: .local, model: modelId) {
            return (["en"], false)
        }
        let infos = LanguageSelectionView.allowedLanguageInfos(
            provider: .local,
            model: modelId,
            cloudProviderId: nil,
            cloudModelId: nil
        )
        return LibraryLanguageFilter.reduce(infos)
    }

    // MARK: - Cloud Transcription

    private func cloudTranscriptionRows() -> [LibraryModel] {
        let healthByProvider: [CloudProvider: ProviderHealth] = cloudHealth?.statuses ?? [:]
        return CloudTranscriptionModels.availableModels.map { model -> LibraryModel in
            let providerKey = SharedModelsCatalog.providerKey(model.provider)
            let status = libraryStatus(forCloud: model.provider, health: healthByProvider[model.provider] ?? .unknown)
            let speed = cloudSpeed(for: model)
            let accuracy = cloudAccuracy(for: model)
            let lang = cloudLanguageSupport(catalogProvider: providerKey, modelId: model.id)
            return LibraryModel(
                id: "cloud-tx-\(model.provider.rawValue)-\(model.id)",
                displayName: model.displayName,
                providerKey: .cloud(model.provider),
                kind: .voice,
                location: .cloud,
                speed: speed,
                accuracy: accuracy,
                tag: nil,
                status: status,
                supportsCustomVocabulary: SharedModelsCatalog.supportsCustomVocabulary(provider: providerKey, kind: .voice, id: model.id),
                availableViaHyperWhisperCloud: SharedModelsCatalog.availableViaHyperWhisperCloud(provider: providerKey, kind: .voice, id: model.id),
                supportedLanguages: lang.codes,
                supportsAllLanguages: lang.all
            )
        }
    }

    private func libraryStatus(forCloud provider: CloudProvider, health: ProviderHealth) -> LibraryModelStatus {
        guard provider.requiresAPIKey else { return .enabled }

        let hasKey = apiKeys?.hasAPIKey(for: provider) ?? false

        switch health {
        case .healthy, .configured:
            return .enabled
        case .unauthorized:
            return .error("Key invalid")
        case .unreachable:
            return .error("Provider unreachable")
        case .checking:
            return hasKey ? .enabled : .locked
        case .unknown:
            return hasKey ? .enabled : .locked
        case .notInstalled:
            return .locked
        }
    }

    // MARK: - Measured ratings (cloud transcription)
    //
    // Every Speed / Accuracy bar in the Model Library comes from one benchmark
    // run. Local speech models were measured on an 8 GB Apple-silicon MacBook
    // over public read-speech clips (FLEURS + LibriSpeech): speed is the
    // real-time factor, accuracy is the English word error rate. Each axis is
    // laid out on a log scale from the best model to the worst and cut into five
    // equal bands (5 = best). Cloud speech models are placed on the same scale
    // from an earlier internal sweep or from published Artificial Analysis /
    // Open ASR leaderboard figures. Windows (ModelLibraryManager.cs) and the
    // shared .NET table (ModelRatings.cs) carry the same values.
    //
    // Unknown IDs default to (3, 3) — "average, unmeasured".
    static let cloudRatings: [String: (speed: Int, accuracy: Int)] = [
        // OpenAI
        "gpt-4o-mini-transcribe-2025-12-15": (3, 3),
        "gpt-4o-transcribe":                 (3, 2),
        "gpt-4o-mini-transcribe":            (3, 3),
        "whisper-1":                         (3, 5),
        "gpt-transcribe":                    (3, 5),
        "gpt-live-transcribe":               (3, 5), // proxy: GPT Transcribe
        // Groq
        "whisper-large-v3-turbo":            (4, 3),
        "whisper-large-v3":                  (4, 3),
        // Deepgram
        "nova-3-general":                    (3, 4),
        "nova-3-medical":                    (3, 3),
        "nova-2-general":                    (3, 3),
        "nova-2-medical":                    (3, 3),
        // AssemblyAI
        "dictation":                         (3, 5), // proxy: Universal-3.5 Pro
        "universal-2":                       (3, 4),
        "universal-3-5-pro":                 (3, 5),
        "universal-2-medical":               (2, 4),
        "universal-3-5-pro-medical":         (3, 5), // proxy: Universal-3.5 Pro
        "assemblyai-stt-3-7":                (3, 5),
        "assemblyai-stt-3-7-medical":        (3, 5), // proxy: STT-3.7
        // ElevenLabs
        "scribe_v1":                         (3, 5),
        "scribe_v2":                         (3, 5),
        "scribe_v2_medical":                 (3, 5), // proxy: Scribe v2
        "scribe_v3":                         (3, 5),
        // Mistral
        "voxtral-mini-latest":               (4, 3),
        // Soniox
        "stt-async-v6":                      (3, 5), // proxy: Soniox v5 async
        // Gemini
        "gemini-3.8-flash":                  (2, 5), // proxy: Gemini 3 Flash
        "gemini-2.5-flash-lite":             (2, 4),
        // gemini-2.5-pro voice row removed (#3009); it resolves to gemini-3.8-flash.
        "gemini-3.1-flash-lite":             (3, 4),
        "gemini-3.1-pro-preview":            (1, 5),
        "gemini-3.5-transcribe":             (3, 5),
        // HyperWhisper Cloud routed tiers (Azure MAI / Google Chirp).
        "mai-transcribe-2":                  (3, 5),
        "mai-transcribe-1.5":                (3, 5),
        "chirp_3":                           (2, 4),
        // xAI
        "grok-voice-transcribe-2.0":         (3, 5),
        // Meta Muse: accuracy from the Open ASR leaderboard; no published speed,
        // so speed is NOT MEASURED and stays at the (3) default.
        "muse-voice-transcribe-1.0":         (3, 4),
    ]

    /// Rows whose Speed bar is not measured (only accuracy is). Kept at the default.
    static let cloudSpeedNotMeasured: Set<String> = ["muse-voice-transcribe-1.0"]

    /// New rows with no benchmark yet. They carry NO entry in `cloudRatings`
    /// (never a predecessor's numbers) and show the (3, 3) "unmeasured" default
    /// until the ratings thread measures them.
    static let cloudNotYetRated: Set<String> = [
        "voxtral-small-transcribe-3",
    ]

    private func cloudSpeed(for model: CloudTranscriptionModel) -> Int {
        Self.cloudRatings[model.id]?.speed ?? 3
    }

    private func cloudAccuracy(for model: CloudTranscriptionModel) -> Int {
        Self.cloudRatings[model.id]?.accuracy ?? 3
    }

    // MARK: - Whisper (local)

    private func whisperRows() -> [LibraryModel] {
        guard let manager = whisperManager else { return [] }
        let downloadedNames = Set(manager.downloadedModels.map { $0.name })
        let vocab = SharedModelsCatalog.supportsCustomVocabulary(provider: "localWhisper", kind: .voice, id: "*")
        let cloud = SharedModelsCatalog.availableViaHyperWhisperCloud(provider: "localWhisper", kind: .voice, id: "*")
        return manager.availableModels.map { item in
            let progress = manager.downloadProgress[item.name]
            let isDownloading = manager.downloadingModels.contains(item.name)
            let installed = downloadedNames.contains(item.name)
            let status: LibraryModelStatus = installed
                ? .enabled
                : .downloadable(progress: isDownloading ? (progress ?? 0.01) : nil)
            let lang = localLanguageSupport(modelId: item.name)
            return LibraryModel(
                id: "whisper-\(item.name)",
                displayName: item.displayName.replacingOccurrences(of: " (English)", with: ""),
                providerKey: .localWhisper,
                kind: .voice,
                location: .offline(sizeDescription: item.size, installed: installed, downloadProgress: progress),
                speed: whisperSpeed(forName: item.name),
                accuracy: whisperAccuracy(forName: item.name),
                tag: item.isEnglishOnly ? "EN" : nil,
                status: status,
                supportsCustomVocabulary: vocab,
                availableViaHyperWhisperCloud: cloud,
                supportedLanguages: lang.codes,
                supportsAllLanguages: lang.all
            )
        }
    }

    // MARK: - Measured ratings (local Whisper)
    // See `cloudRatings` header for methodology. Measured on an 8 GB
    // Apple-silicon MacBook.
    static let whisperRatings: [String: (speed: Int, accuracy: Int)] = [
        "tiny":           (5, 1),
        "tiny.en":        (5, 1),
        "base":           (4, 1),
        "base.en":        (4, 2),
        "small":          (3, 2),
        "small.en":       (3, 3),
        "medium":         (2, 3),
        "medium.en":      (2, 3),
        "large-v2":       (2, 4),
        "large-v3":       (2, 5),
        "large-v3_turbo": (2, 3),
    ]

    private func whisperSpeed(forName name: String) -> Int {
        Self.whisperRatings[name]?.speed ?? 3
    }

    private func whisperAccuracy(forName name: String) -> Int {
        Self.whisperRatings[name]?.accuracy ?? 3
    }

    // MARK: - Parakeet (local)

    // MARK: - Measured ratings (local Parakeet)
    // See `cloudRatings` header for methodology.
    static let parakeetRatings: [String: (speed: Int, accuracy: Int)] = [
        "parakeet-tdt-0.6b-v2": (5, 4),
        "parakeet-tdt-0.6b-v3": (5, 4),
    ]

    func parakeetRows(from manager: ParakeetModelManager) -> [LibraryModel] {
        let vocab = SharedModelsCatalog.supportsCustomVocabulary(provider: "parakeet", kind: .voice, id: "*")
        let cloud = SharedModelsCatalog.availableViaHyperWhisperCloud(provider: "parakeet", kind: .voice, id: "*")
        return manager.availableModels.map { item in
            let isDownloading = manager.downloads.isDownloading(item.id)
            let progress = manager.downloads.progress[item.id]
            let downloadProgress: Double? = isDownloading ? (progress ?? 0.01) : nil
            // A version whose load failed (#1632) offers Re-download, as Nemotron does.
            let isUsable = item.isDownloaded && !manager.isModelBroken(item.id)
            let status: LibraryModelStatus = isUsable
                ? .enabled
                : .downloadable(progress: downloadProgress)
            let rating = Self.parakeetRatings[item.id] ?? (5, 3)
            let lang = localLanguageSupport(modelId: item.id)
            return LibraryModel(
                id: "parakeet-\(item.id)",
                displayName: item.displayName
                    .replacingOccurrences(of: " (English)", with: "")
                    .replacingOccurrences(of: " (Multilingual)", with: ""),
                providerKey: .parakeet,
                kind: .voice,
                location: .offline(sizeDescription: item.size, installed: item.isDownloaded, downloadProgress: downloadProgress),
                speed: rating.speed,
                accuracy: rating.accuracy,
                tag: item.isMultilingual ? "Multilingual" : "EN",
                status: AppleSiliconSpeechEngine.rowStatus(status, capability: capability),
                supportsCustomVocabulary: vocab,
                availableViaHyperWhisperCloud: cloud,
                supportedLanguages: lang.codes,
                supportsAllLanguages: lang.all
            )
        }
    }

    // MARK: - Qwen3 ASR (local)

    /// Measured; see `cloudRatings` header for methodology.
    static let qwen3AsrRating: (speed: Int, accuracy: Int) = (2, 3)

    private func qwen3AsrRows() -> [LibraryModel] {
        guard let manager = qwen3AsrManager else { return [] }
        guard #available(macOS 15.0, *) else { return [] }

        let progress: Double? = manager.isDownloading ? (manager.downloadProgress ?? 0.01) : nil
        let status: LibraryModelStatus = manager.isDownloaded
            ? .enabled
            : .downloadable(progress: progress)

        let lang = localLanguageSupport(modelId: Qwen3AsrModelManager.Constants.modelId)
        return [
            LibraryModel(
                id: "qwen3-asr-\(Qwen3AsrModelManager.Constants.modelId)",
                displayName: Qwen3AsrModelManager.Constants.displayName,
                providerKey: .qwen3ASR,
                kind: .voice,
                location: .offline(
                    sizeDescription: Qwen3AsrModelManager.Constants.sizeDescription,
                    installed: manager.isDownloaded,
                    downloadProgress: progress
                ),
                speed: Self.qwen3AsrRating.speed,
                accuracy: Self.qwen3AsrRating.accuracy,
                tag: nil,
                status: status,
                supportsCustomVocabulary: SharedModelsCatalog.supportsCustomVocabulary(provider: "qwen3ASR", kind: .voice, id: "*"),
                availableViaHyperWhisperCloud: SharedModelsCatalog.availableViaHyperWhisperCloud(provider: "qwen3ASR", kind: .voice, id: "*"),
                supportedLanguages: lang.codes,
                supportsAllLanguages: lang.all
            )
        ]
    }

    // MARK: - Nemotron (local)

    // Measured; see `cloudRatings` header for methodology.
    static let nemotronRatings: [String: (speed: Int, accuracy: Int)] = [
        "nemotron-asr-3.5-latin":        (5, 2),
        "nemotron-asr-3.5-multilingual": (5, 2),
    ]

    @available(macOS 14.0, *)
    func nemotronRows(from manager: NemotronModelManager) -> [LibraryModel] {
        let vocab = SharedModelsCatalog.supportsCustomVocabulary(provider: "nemotron", kind: .voice, id: "*")
        let cloud = SharedModelsCatalog.availableViaHyperWhisperCloud(provider: "nemotron", kind: .voice, id: "*")
        return manager.availableModels.map { item in
            let isDownloading = manager.downloadingModels.contains(item.id)
            let progress = manager.downloadProgress[item.id]
            // Broken variants live in `brokenVariants` after a load failed on
            // an install the metadata-only probe accepted; surface a
            // "Re-download" affordance instead of green-checking an unusable model.
            let isBroken = manager.isVariantBroken(item.id)
            let isUsable = item.isDownloaded && !isBroken
            let status: LibraryModelStatus = isUsable
                ? .enabled
                : .downloadable(progress: isDownloading ? (progress ?? 0.01) : nil)
            let rating = Self.nemotronRatings[item.id] ?? (4, 4)
            // Tag carries the variant scope (Latin vs Multilingual) so users can see at
            // a glance what each card buys them.
            let tag = item.variant == .latin ? "Latin" : "Multilingual"
            let lang = localLanguageSupport(modelId: item.id)
            return LibraryModel(
                id: "nemotron-\(item.id)",
                displayName: item.displayName,
                providerKey: .nemotron,
                kind: .voice,
                location: .offline(sizeDescription: item.size, installed: item.isDownloaded, downloadProgress: isDownloading ? (progress ?? 0.01) : nil),
                speed: rating.speed,
                accuracy: rating.accuracy,
                tag: tag,
                status: AppleSiliconSpeechEngine.rowStatus(status, capability: capability),
                supportsCustomVocabulary: vocab,
                availableViaHyperWhisperCloud: cloud,
                supportedLanguages: lang.codes,
                supportsAllLanguages: lang.all
            )
        }
    }

    // MARK: - Cohere Transcribe 2 (local, FluidAudio)

    // Measured; see `cloudRatings` header for methodology. Cohere is Mac-only.
    // The 2B checkpoint ran slower than real time on the 8 GB test Mac, which is
    // what its "8 GB: slow" note on the row says.
    static let cohereRatings: [String: (speed: Int, accuracy: Int)] = [
        CohereTranscribeModels.nanoModelId:  (4, 5),
        CohereTranscribeModels.largeModelId: (1, 5),
    ]

    /// Short caption on the Cohere Transcribe 2 (2B) row: on Macs with 8 GB of
    /// memory it transcribes slower than real time.
    static let cohereLargeLowMemoryNote = "8 GB: slow"
    static let cohereLargeLowMemoryNoteHelp = "On Macs with 8 GB of memory this model transcribes slower than real time."

    private func cohereRows() -> [LibraryModel] {
        guard let manager = cohereManager else { return [] }
        // Cohere reads the `parakeet` wildcard row's flags, as on Windows: no
        // custom vocabulary at request time (the phonetic pass runs after), not
        // on HyperWhisper Cloud.
        let vocab = SharedModelsCatalog.supportsCustomVocabulary(provider: "parakeet", kind: .voice, id: "*")
        let cloud = SharedModelsCatalog.availableViaHyperWhisperCloud(provider: "parakeet", kind: .voice, id: "*")
        return CohereTranscribeModels.allModelIds.compactMap { modelId in
            guard let displayName = CohereTranscribeModels.displayName(for: modelId),
                  let size = CohereTranscribeModels.sizeDescription(for: modelId) else { return nil }
            let installed = manager.isDownloaded(modelId)
            let isDownloading = manager.isDownloading(modelId)
            let downloadProgress: Double? = isDownloading ? (manager.downloadProgress(modelId) ?? 0.01) : nil
            let status: LibraryModelStatus = installed
                ? .enabled
                : .downloadable(progress: downloadProgress)
            let rating = Self.cohereRatings[modelId] ?? (5, 3)
            let lang = localLanguageSupport(modelId: modelId)
            return LibraryModel(
                id: modelId,
                displayName: displayName,
                providerKey: .cohere,
                kind: .voice,
                location: .offline(sizeDescription: size, installed: installed, downloadProgress: downloadProgress),
                speed: rating.speed,
                accuracy: rating.accuracy,
                tag: "Multilingual",
                status: status,
                supportsCustomVocabulary: vocab,
                availableViaHyperWhisperCloud: cloud,
                supportedLanguages: lang.codes,
                supportsAllLanguages: lang.all,
                note: modelId == CohereTranscribeModels.largeModelId ? Self.cohereLargeLowMemoryNote : nil,
                noteHelp: modelId == CohereTranscribeModels.largeModelId ? Self.cohereLargeLowMemoryNoteHelp : nil
            )
        }
    }

    // MARK: - Post-processing models

    private func postProcessingRows() -> [LibraryModel] {
        let statusesByProvider: [PostProcessingProvider: ProviderHealth] = cloudHealth?.postProcessingStatuses ?? [:]
        return PostProcessingModels.availableModels.compactMap { model -> LibraryModel? in
            if model.provider == .localLLM { return nil }
            let providerKey = SharedModelsCatalog.providerKey(model.provider)
            let providerStatus = statusesByProvider[model.provider] ?? .unknown
            let status = libraryStatus(forPost: model.provider, health: providerStatus)
            return LibraryModel(
                id: "pp-\(model.provider.rawValue)-\(model.id)",
                displayName: model.displayName,
                providerKey: .postProcessing(model.provider),
                kind: .text,
                location: .cloud,
                speed: postSpeed(for: model.id),
                accuracy: postAccuracy(for: model.id),
                tag: nil,
                status: status,
                supportsCustomVocabulary: SharedModelsCatalog.supportsCustomVocabulary(provider: providerKey, kind: .text, id: model.id),
                availableViaHyperWhisperCloud: SharedModelsCatalog.availableViaHyperWhisperCloud(provider: providerKey, kind: .text, id: model.id)
            )
        }
    }

    private func libraryStatus(forPost provider: PostProcessingProvider, health: ProviderHealth) -> LibraryModelStatus {
        guard provider.requiresAPIKey else { return .enabled }
        let hasKey = apiKeys?.hasPostProcessingAPIKey(for: provider) ?? false

        switch health {
        case .healthy, .configured:
            return .enabled
        case .unauthorized:
            return .error("Key invalid")
        case .unreachable:
            return .error("Provider unreachable")
        case .checking, .unknown:
            return hasKey ? .enabled : .locked
        case .notInstalled:
            return .locked
        }
    }

    // MARK: - Measured ratings (post-processing)
    //
    // Text clean-up bars come from an internal clean-up test (speed: time to
    // clean a dictation; accuracy: how well the output matched the reference
    // clean-up), on the same log-scale five-band layout as `cloudRatings`.
    // Gemma GGUFs were run locally on the 8 GB test Mac (26B MoE on a Windows PC
    // with an 8 GB RTX 4060, converted to the Mac scale).
    //
    // Rows marked `// not measured` could not be scored (newer models, or
    // Gemma 12B / 31B, which do not fit the test hardware) and keep their
    // previous bars; they are listed in `postProcessingNotMeasured`. Ids with no
    // live picker row (retired models) are kept so old modes still rank sanely.
    // Unknown model IDs default to (3, 3) — "average, unmeasured".
    static let postProcessingRatings: [String: (speed: Int, accuracy: Int)] = [
        "hyperwhisper-cloud":                            (5, 1), // routes to Cerebras GPT OSS 120B
        "gpt-4.1":                                       (4, 5),
        "gpt-5.1":                                       (4, 5),
        "gpt-4.1-mini":                                  (4, 5),
        "gpt-5.2":                                       (5, 4),
        "gpt-5.4":                                       (4, 4),
        "gpt-5.4-nano":                                  (4, 4),
        "gpt-5.6-luna":                                  (4, 4), // not measured
        "gpt-6-luna":                                    (4, 4), // not measured
        "gpt-5.4-mini":                                  (5, 3),
        "claude-sonnet-4-6":                             (4, 5),
        "claude-sonnet-5":                               (4, 5), // not measured
        "claude-sonnet-5-5":                             (4, 5), // not measured
        "claude-haiku-5-5":                              (4, 4), // not measured
        "gemini-3.5-flash":                              (2, 5),
        "gemini-3.6-flash":                              (2, 5), // not measured
        "gemini-3.7-flash":                              (2, 5),
        "gemini-3.8-flash":                              (2, 5), // not measured
        "gemini-2.5-flash-lite":                         (5, 4),
        "gemini-3.5-flash-lite":                         (5, 4), // not measured
        "gemini-2.5-pro":                                (2, 4),
        "gemini-3.1-pro-preview":                        (2, 3), // not measured
        "gemini-3.1-flash-lite":                         (4, 3),
        "openai/gpt-oss-120b":                           (5, 1),
        "openai/gpt-oss-20b":                            (5, 1),
        "qwen/qwen3.8-27b":                              (4, 3), // not measured
        "grok-4.3":                                      (3, 4),
        "grok-4.5":                                      (2, 5), // not measured
        "grok-4.6":                                      (2, 5), // not measured
        "mistral-small-latest":                          (2, 3), // not measured
        "mistral-medium-3-5":                            (2, 4), // not measured
        "gpt-oss-120b":                                  (5, 1),
        "qwen-3.8-27b":                                  (4, 3), // not measured
        "gemma-4-E2B-it-Q4_K_M.gguf":                    (4, 1),
        "gemma-4-E4B-it-Q4_K_M.gguf":                    (3, 3),
        "gemma-4-12b-it-Q4_K_M.gguf":                    (3, 3), // not measured
        "gemma-4-26B-A4B-it-UD-Q4_K_M.gguf":             (1, 5),
        "gemma-4-31B-it-Q4_K_M.gguf":                    (1, 5), // not measured
    ]

    /// Text rows the clean-up test could not score. They keep their previous
    /// bars (the values above, or the flat local-model bars for Gemma).
    static let postProcessingNotMeasured: Set<String> = [
        "gpt-5.6-luna", "gpt-6-luna",
        "claude-haiku-5-5", "claude-sonnet-5-5", "claude-sonnet-5",
        "qwen/qwen3.8-27b", "qwen-3.8-27b",
        "grok-4.5", "grok-4.6",
        "gemini-3.8-flash", "gemini-3.6-flash", "gemini-3.5-flash-lite", "gemini-3.1-pro-preview",
        "mistral-small-latest", "mistral-medium-3-5",
        "gemma-4-12b-it-Q4_K_M.gguf", "gemma-4-31B-it-Q4_K_M.gguf",
    ]

    private func postSpeed(for id: String) -> Int {
        Self.postProcessingRatings[id]?.speed ?? 3
    }

    private func postAccuracy(for id: String) -> Int {
        Self.postProcessingRatings[id]?.accuracy ?? 3
    }

    // MARK: - Local LLM rows

    private func localLLMRows() -> [LibraryModel] {
        guard let manager = localLLMManager else { return [] }
        let vocab = SharedModelsCatalog.supportsCustomVocabulary(provider: "localLLM", kind: .text, id: "*")
        let cloud = SharedModelsCatalog.availableViaHyperWhisperCloud(provider: "localLLM", kind: .text, id: "*")
        // Capability gate: on Intel the local runtime can never run, and under
        // Rosetta the arm64 runtime can't load — so don't offer downloads of models
        // that can't run here. Surface the reason on the row instead.
        return manager.availableModels.map { item in
            let progress = manager.downloadProgress[item.id]
            let isDownloading = manager.downloadingModels.contains(item.id)
            let status: LibraryModelStatus
            switch capability {
            case .unsupported:
                // Already-downloaded weights still show a "remove to reclaim disk"
                // action (driven by location.installed); they just can't be enabled.
                status = .error("modelLibrary.local.requiresAppleSilicon".localized)
            case .needsNativeRelaunch:
                status = item.isDownloaded
                    ? .enabled
                    : .error("modelLibrary.local.needsNativeRelaunch".localized)
            case .supported:
                status = item.isDownloaded
                    ? .enabled
                    : .downloadable(progress: isDownloading ? (progress ?? 0.01) : nil)
            }
            // A measured Gemma shows its measured bars. One the clean-up test
            // could not run (12B, 31B) keeps the flat local-model bars it had.
            let measured = Self.postProcessingNotMeasured.contains(item.id)
                ? nil
                : Self.postProcessingRatings[item.id]
            let localRating = measured ?? (speed: 3, accuracy: item.isRecommended ? 4 : 3)
            return LibraryModel(
                id: "local-llm-\(item.id)",
                displayName: item.displayName.replacingOccurrences(of: " (Recommended)", with: ""),
                providerKey: .postProcessing(.localLLM),
                kind: .text,
                location: .offline(sizeDescription: item.sizeDescription, installed: item.isDownloaded, downloadProgress: progress),
                speed: localRating.speed,
                accuracy: localRating.accuracy,
                tag: item.isRecommended ? "Recommended" : nil,
                status: status,
                supportsCustomVocabulary: vocab,
                availableViaHyperWhisperCloud: cloud
            )
        }
    }
}
